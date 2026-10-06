module YouTubeMusicTests

open FsUnit.Xunit
open Xunit
open Ports
open Core.YouTubeMusic

[<Fact>]
let ``a browse link is normalised to the canonical browse url, query and fragment dropped`` () =
    normalise "https://music.youtube.com/browse/MPREb_la82gzBUhXv?si=abc#x"
    |> should equal (Browse "https://music.youtube.com/browse/MPREb_la82gzBUhXv")

[<Fact>]
let ``an album playlist link yields its OLAK5uy list id and ignores tracking parameters`` () =
    normalise "https://music.youtube.com/playlist?list=OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE&src=Linkfire&lId=1&cId=2"
    |> should equal (AlbumPlaylist "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE")

[<Fact>]
let ``playlists that are not album playlists are dropped`` () =
    let dropped = Dropped "unsupported_form"
    normalise "https://music.youtube.com/playlist?list=PLabc123" |> should equal dropped
    normalise "https://music.youtube.com/playlist" |> should equal dropped
    normalise "https://music.youtube.com/playlist?list=OLAK5uy_a&list=OLAK5uy_b" |> should equal dropped
    normalise "https://music.youtube.com/playlist?list=" |> should equal dropped

[<Fact>]
let ``other paths and malformed browse ids are dropped`` () =
    let dropped = Dropped "unsupported_form"
    normalise "https://music.youtube.com/watch?v=abc" |> should equal dropped
    normalise "https://music.youtube.com/channel/UC123" |> should equal dropped
    normalise "https://music.youtube.com/browse/UC123" |> should equal dropped
    normalise "https://music.youtube.com/browse/MPREb_" |> should equal dropped
    normalise "https://music.youtube.com/browse/MPREb_abc/extra" |> should equal dropped

[<Fact>]
let ``non https and other hosts are dropped`` () =
    let dropped = Dropped "unsupported_form"
    normalise "http://music.youtube.com/browse/MPREb_abc" |> should equal dropped
    normalise "https://www.youtube.com/browse/MPREb_abc" |> should equal dropped
    normalise "https://music.youtube.com.evil.net/browse/MPREb_abc" |> should equal dropped

[<Fact>]
let ``only the canonical browse form is accepted by isBrowseUrl`` () =
    isBrowseUrl "https://music.youtube.com/browse/MPREb_la82gzBUhXv" |> should equal true
    isBrowseUrl "https://music.youtube.com/browse/MPREb_la82gzBUhXv?si=1" |> should equal false
    isBrowseUrl "https://music.youtube.com/browse/MPREb_la82gzBUhXv#f" |> should equal false
    isBrowseUrl "https://music.youtube.com/playlist?list=OLAK5uy_abc" |> should equal false
    isBrowseUrl "http://music.youtube.com/browse/MPREb_abc" |> should equal false
    isBrowseUrl "https://music.youtube.com/browse/PLabc" |> should equal false
    isBrowseUrl "https://music.youtube.com/browse/MPREb_abc\n" |> should equal false

// Consecutive-404 counter (Pipelines.YouTubeStep.advanceNotFound). Each result gives (count, stop) after that lookup.

let private notFound : Result<string option, ResolveError> = Ok None
let private found : Result<string option, ResolveError> = Ok (Some "MPREb_abc")
let private blocked : Result<string option, ResolveError> = Error (Blocked 403)
let private timeout : Result<string option, ResolveError> = Error (Timeout "youtube fetch failed (System.Net.Http.HttpRequestException)")

let private countsAfter (lookups: Result<string option, ResolveError> list) : (int * bool) list =
    lookups |> List.scan (fun (count, _) lookup -> Pipelines.YouTubeStep.advanceNotFound count lookup) (0, false) |> List.tail

[<Fact>]
let ``one or two consecutive 404s continue`` () =
    countsAfter [ notFound ] |> should equal [ 1, false ]
    countsAfter [ notFound; notFound ] |> should equal [ 1, false; 2, false ]

[<Fact>]
let ``the third consecutive 404 stops the run`` () =
    countsAfter [ notFound; notFound; notFound ] |> List.last |> should equal (3, true)

[<Fact>]
let ``a page found between 404s resets the count so two more 404s do not stop`` () =
    countsAfter [ notFound; notFound; found; notFound; notFound ]
    |> should equal [ 1, false; 2, false; 0, false; 1, false; 2, false ]

[<Fact>]
let ``a non-404 error is not counted and does not reset the count`` () =
    countsAfter [ notFound; notFound; blocked; timeout ] |> should equal [ 1, false; 2, false; 2, false; 2, false ]
    countsAfter [ notFound; notFound; blocked; notFound ] |> List.last |> should equal (3, true)
