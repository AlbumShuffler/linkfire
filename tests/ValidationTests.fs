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
      DeezerUrl = None }

let private viaLinkfire (number: int) : CandidateRecord =
    { Number = number
      Title = "Titel"
      Description = "Text"
      LinkfireUrl = Some "https://linkfire.com/tkkg"
      SpotifyUrl = None
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None }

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
let ``urls must be absolute http or https`` () =
    candidates [ { direct 1 with SpotifyUrl = Some "not a url" } ] |> errorsOf |> should haveLength 1
    candidates [ { direct 1 with SpotifyUrl = Some "ftp://open.spotify.com/x" } ] |> errorsOf |> should haveLength 1
    candidates [ { viaLinkfire 1 with LinkfireUrl = Some "/relative" } ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``a candidate must have exactly one source`` () =
    candidates [ { viaLinkfire 1 with SpotifyUrl = Some "https://open.spotify.com/album/s" } ] |> errorsOf |> should haveLength 1
    candidates [ { direct 1 with SpotifyUrl = None } ] |> errorsOf |> should haveLength 1

[<Fact>]
let ``duplicate numbers are rejected`` () =
    candidates [ direct 5; viaLinkfire 5 ] |> errorsOf |> should equal [ "duplicate number 5" ]
