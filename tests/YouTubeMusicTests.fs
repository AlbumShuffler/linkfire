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
    let dropped = Dropped UnsupportedForm
    normalise "https://music.youtube.com/playlist?list=PLabc123" |> should equal dropped
    normalise "https://music.youtube.com/playlist" |> should equal dropped
    normalise "https://music.youtube.com/playlist?list=OLAK5uy_a&list=OLAK5uy_b" |> should equal dropped
    normalise "https://music.youtube.com/playlist?list=" |> should equal dropped

[<Fact>]
let ``other paths and malformed browse ids are dropped`` () =
    let dropped = Dropped UnsupportedForm
    normalise "https://music.youtube.com/watch?v=abc" |> should equal dropped
    normalise "https://music.youtube.com/channel/UC123" |> should equal dropped
    normalise "https://music.youtube.com/browse/UC123" |> should equal dropped
    normalise "https://music.youtube.com/browse/MPREb_" |> should equal dropped
    normalise "https://music.youtube.com/browse/MPREb_abc/extra" |> should equal dropped

[<Fact>]
let ``non https and other hosts are dropped`` () =
    let dropped = Dropped UnsupportedForm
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
