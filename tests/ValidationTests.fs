module ValidationTests

open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Core.Validation

let private direct (number: int) : CandidateRecord =
    { Number = number
      Title = "Titel"
      Description = "Text"
      LinkfireUrl = None
      SpotifyUrl = Some "https://open.spotify.com/album/s"
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None; YoutubeMusicUrl = None; YoutubeListId = None }

let private viaLinkfire (number: int) : CandidateRecord =
    { Number = number
      Title = "Titel"
      Description = "Text"
      LinkfireUrl = Some "https://linkfire.com/tkkg"
      SpotifyUrl = None
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None; YoutubeMusicUrl = None; YoutubeListId = None }

let private errorsOf (result: Result<CandidateRecord list, string list>) : string list =
    match result with
    | Error errors -> errors
    | Ok _ -> []

[<Fact>]
let ``an empty scrape is rejected`` () =
    candidates [] |> errorsOf |> should haveLength 1

[<Fact>]
let ``valid direct and linkfire candidates pass`` () =
    Expect.equal (Ok [ direct 1; viaLinkfire 2 ]) (candidates [ direct 1; viaLinkfire 2 ])

[<Fact>]
let ``a non-positive number is rejected`` () =
    candidates [ direct 0 ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``a blank title or description is rejected`` () =
    candidates [ { direct 1 with Title = "  " } ] |> errorsOf |> should haveLength 1
    candidates [ { direct 1 with Description = "" } ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``urls must be absolute https`` () =
    candidates [ { direct 1 with SpotifyUrl = Some "not a url" } ] |> errorsOf |> should haveLength 1
    candidates [ { direct 1 with SpotifyUrl = Some "ftp://open.spotify.com/x" } ] |> errorsOf |> should haveLength 1
    candidates [ { viaLinkfire 1 with LinkfireUrl = Some "/relative" } ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``an http url is rejected in every url field and the error names the field`` () =
    let httpCandidates : (string * CandidateRecord) list =
        [ "linkfire_url", { viaLinkfire 1 with LinkfireUrl = Some "http://linkfire.com/tkkg" }
          "spotify_url", { direct 1 with SpotifyUrl = Some "http://open.spotify.com/album/s" }
          "apple_music_url", { direct 1 with SpotifyUrl = None; AppleMusicUrl = Some "http://music.apple.com/de/album/a" }
          "amazon_music_url", { direct 1 with SpotifyUrl = None; AmazonMusicUrl = Some "http://music.amazon.com/albums/m" }
          "deezer_url", { direct 1 with SpotifyUrl = None; DeezerUrl = Some "http://www.deezer.com/album/d" } ]
    for (field, entry) in httpCandidates do
        let errors = candidates [ entry ] |> errorsOf
        errors |> should haveLength 1
        errors.Head.Contains field |> should equal true

[<Fact>]
let ``https urls are accepted in every url field`` () =
    let allProviders = { direct 1 with AppleMusicUrl = Some "https://music.apple.com/de/album/a"; AmazonMusicUrl = Some "https://music.amazon.com/albums/m"; DeezerUrl = Some "https://www.deezer.com/album/d" }
    Expect.equal (Ok [ allProviders ]) (candidates [ allProviders ])

[<Fact>]
let ``a candidate must have exactly one source`` () =
    candidates [ { viaLinkfire 1 with SpotifyUrl = Some "https://open.spotify.com/album/s" } ] |> errorsOf |> should haveLength 1
    candidates [ { direct 1 with SpotifyUrl = None } ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``duplicate numbers are rejected`` () =
    candidates [ direct 5; viaLinkfire 5 ] |> errorsOf |> should equal [ "duplicate number 5" ]

[<Fact>]
let ``a candidate with only a youtube browse url is valid`` () =
    candidates [ { direct 1 with SpotifyUrl = None; YoutubeMusicUrl = Some "https://music.youtube.com/browse/MPREb_abc" } ] |> Result.isOk |> should equal true

[<Fact>]
let ``a youtube url that is not the browse form is rejected`` () =
    candidates [ { direct 1 with YoutubeMusicUrl = Some "https://music.youtube.com/playlist?list=OLAK5uy_abc" } ] |> errorsOf |> should haveLength 1
    candidates [ { direct 1 with YoutubeMusicUrl = Some "http://music.youtube.com/browse/MPREb_abc" } ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``a candidate with a malformed youtube list id is rejected and the error names the record`` () =
    let bad = { direct 7 with YoutubeMusicUrl = Some "https://music.youtube.com/browse/MPREb_abc"; YoutubeListId = Some "PLbad" }
    let errors = candidates [ bad ] |> errorsOf
    errors |> should haveLength 1
    errors.Head.Contains "candidate 7" |> should equal true
    errors.Head.Contains "youtube_list_id must be an album list id" |> should equal true

[<Fact>]
let ``a candidate with a youtube list id and no youtube url is rejected`` () =
    let orphan = { direct 8 with YoutubeListId = Some "OLAK5uy_abc" }
    let errors = candidates [ orphan ] |> errorsOf
    errors |> should haveLength 1
    errors.Head.Contains "candidate 8" |> should equal true
    errors.Head.Contains "youtube_list_id is set without youtube_music_url" |> should equal true

[<Fact>]
let ``a candidate with a valid youtube list id and browse url is valid`` () =
    let valid = { direct 9 with YoutubeMusicUrl = Some "https://music.youtube.com/browse/MPREb_abc"; YoutubeListId = Some "OLAK5uy_abc" }
    candidates [ valid ] |> Result.isOk |> should equal true
