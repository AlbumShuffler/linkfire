module ResolutionTests

open System
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Core.Resolution

let private at (hour: int) = DateTimeOffset(2026, 8, 1, hour, 0, 0, TimeSpan.Zero)
let private now = DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero)

let private linkfire (number: int) (lastChecked: DateTimeOffset option) (spotify: string option) : Record =
    { Number = number
      Title = $"Titel {number}"
      Description = "Text"
      LinkfireUrl = Some $"https://linkfire.com/{number}"
      SpotifyUrl = spotify
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      YoutubeMusicUrl = None; YoutubeListId = None
      LastChecked = lastChecked }

let private direct (number: int) : Record =
    { Number = number
      Title = $"Titel {number}"
      Description = "Text"
      LinkfireUrl = None
      SpotifyUrl = Some "https://open.spotify.com/album/d"
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      YoutubeMusicUrl = None; YoutubeListId = None
      LastChecked = None }

let private links (spotify: string option) (apple: string option) : ProviderLinks =
    { ProviderLinks.SpotifyUrl = spotify
      ProviderLinks.AppleMusicUrl = apple
      ProviderLinks.AmazonMusicUrl = None
      ProviderLinks.DeezerUrl = None; ProviderLinks.YoutubeMusicUrl = None; ProviderLinks.YoutubeListId = None }

[<Fact>]
let ``queue: never-resolved first, then oldest, ties by number, direct records excluded`` () =
    let records =
        [ linkfire 3 (Some (at 2)) None
          linkfire 1 (Some (at 1)) None
          linkfire 2 None None
          direct 4
          linkfire 5 None None ]

    queue records |> List.map (fun (r, _) -> r.Number) |> should equal [ 2; 5; 1; 3 ]

[<Fact>]
let ``queue ties on the same timestamp are broken by number, whatever the input order`` () =
    let sameTime = Some (at 3)
    let forward = [ linkfire 4 sameTime None; linkfire 9 sameTime None; linkfire 6 sameTime None ]

    queue forward |> List.map (fun (r, _) -> r.Number) |> should equal [ 4; 6; 9 ]
    queue (List.rev forward) |> List.map (fun (r, _) -> r.Number) |> should equal [ 4; 6; 9 ]

[<Fact>]
let ``queue pairs each record with its linkfire url`` () =
    queue [ linkfire 7 None None ] |> should equal [ (linkfire 7 None None, "https://linkfire.com/7") ]

[<Fact>]
let ``resolved fields are replaced and the timestamp is set`` () =
    let updated, kind = applyResolved now (linkfire 1 None (Some "https://open.spotify.com/album/old")) (links (Some "https://open.spotify.com/album/new") None)

    kind |> should equal Resolved
    updated.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/new")
    updated.LastChecked |> should equal (Some now)

[<Fact>]
let ``a field that extracts as none keeps its previous value and the record is retained`` () =
    let updated, kind = applyResolved now (linkfire 1 None (Some "https://open.spotify.com/album/old")) (links None (Some "https://music.apple.com/a"))

    kind |> should equal (Retained [ "spotify_url" ])
    updated.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/old")
    updated.AppleMusicUrl |> should equal (Some "https://music.apple.com/a")
    updated.LastChecked |> should equal (Some now)

[<Fact>]
let ``a field that is none in both places stays none and is not counted as kept`` () =
    let _, kind = applyResolved now (linkfire 1 None None) (links None None)

    kind |> should equal Resolved

[<Fact>]
let ``merge keeps the original order and changes only resolved records`` () =
    let original = [ linkfire 1 None None; linkfire 2 None None; linkfire 3 None None ]
    let resolved = { (linkfire 3 None None) with SpotifyUrl = Some "https://open.spotify.com/album/x" }

    merge original [ resolved ] |> should equal [ linkfire 1 None None; linkfire 2 None None; resolved ]

[<Fact>]
let ``a youtube field that extracts as none keeps its previous value and is reported as kept`` () =
    let stored = { linkfire 1 None (Some "https://open.spotify.com/album/s") with YoutubeMusicUrl = Some "https://music.youtube.com/browse/MPREb_old"; YoutubeListId = Some "OLAK5uy_old" }
    let updated, kind = applyResolved now stored (links (Some "https://open.spotify.com/album/s") None)

    Expect.equal (Retained [ "youtube_music_url" ]) kind
    updated.YoutubeMusicUrl |> should equal (Some "https://music.youtube.com/browse/MPREb_old")
    updated.YoutubeListId |> should equal (Some "OLAK5uy_old")
