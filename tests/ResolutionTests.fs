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
      Links = { SpotifyUrl = spotify; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = lastChecked }

let private direct (number: int) : Record =
    { Number = number
      Title = $"Titel {number}"
      Description = "Text"
      LinkfireUrl = None
      Links = { SpotifyUrl = Some "https://open.spotify.com/album/d"; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = None }

let private links (spotify: string option) (apple: string option) : ProviderLinks =
    { ProviderLinks.SpotifyUrl = spotify
      ProviderLinks.AppleMusicUrl = apple
      ProviderLinks.AmazonMusicUrl = None
      ProviderLinks.DeezerUrl = None; ProviderLinks.YouTube = None }

[<Fact>]
let ``queue: never-resolved first, then oldest, ties by number, direct records excluded`` () =
    let records =
        [ linkfire 3 (Some (at 2)) None
          linkfire 1 (Some (at 1)) None
          linkfire 2 None None
          direct 4
          linkfire 5 None None ]

    (queue now TimeSpan.Zero records).Due |> List.map (fun (r, _) -> r.Number) |> should equal [ 2; 5; 1; 3 ]

[<Fact>]
let ``queue ties on the same timestamp are broken by number, whatever the input order`` () =
    let sameTime = Some (at 3)
    let forward = [ linkfire 4 sameTime None; linkfire 9 sameTime None; linkfire 6 sameTime None ]

    (queue now TimeSpan.Zero forward).Due |> List.map (fun (r, _) -> r.Number) |> should equal [ 4; 6; 9 ]
    (queue now TimeSpan.Zero (List.rev forward)).Due |> List.map (fun (r, _) -> r.Number) |> should equal [ 4; 6; 9 ]

[<Fact>]
let ``queue pairs each record with its linkfire url`` () =
    (queue now TimeSpan.Zero [ linkfire 7 None None ]).Due |> should equal [ (linkfire 7 None None, "https://linkfire.com/7") ]

// Re-check window (ADR-69): now = 2026-10-05T12:00:00Z, window 7 days unless a test says otherwise.

let private week = TimeSpan.FromDays 7.0
let private ago (span: TimeSpan) = Some (now - span)
let private numbersDue (q: ResolveQueue) = q.Due |> List.map (fun (r, _) -> r.Number)

[<Fact>]
let ``a record checked one second short of the window is fresh`` () =
    let q = queue now week [ linkfire 1 (ago (TimeSpan(6, 23, 59, 59))) None ]

    q.Due |> should be Empty
    q.Fresh |> should equal 1

[<Fact>]
let ``a record checked exactly the window ago is due`` () =
    let q = queue now week [ linkfire 1 (ago week) None ]

    numbersDue q |> should equal [ 1 ]
    q.Fresh |> should equal 0

[<Fact>]
let ``a record checked one second past the window is due`` () =
    numbersDue (queue now week [ linkfire 1 (ago (week + TimeSpan.FromSeconds 1.0)) None ]) |> should equal [ 1 ]

[<Fact>]
let ``a record never checked is due`` () =
    numbersDue (queue now week [ linkfire 1 None None ]) |> should equal [ 1 ]

[<Fact>]
let ``a direct record is neither due nor counted as fresh`` () =
    let q = queue now week [ direct 4 ]

    q.Due |> should be Empty
    q.Fresh |> should equal 0

[<Fact>]
let ``a mixed set queues due records null first, then oldest, ties by number, and counts the fresh ones`` () =
    let tenDays = ago (TimeSpan.FromDays 10.0)
    let records =
        [ linkfire 9 tenDays None
          linkfire 3 (ago (TimeSpan.FromDays 1.0)) None
          direct 4
          linkfire 8 None None
          linkfire 2 (ago (TimeSpan.FromDays 30.0)) None
          linkfire 7 tenDays None
          linkfire 5 (ago (TimeSpan.FromDays 6.0)) None
          linkfire 6 None None ]

    let q = queue now week records

    numbersDue q |> should equal [ 6; 8; 2; 7; 9 ]
    q.Fresh |> should equal 2

[<Fact>]
let ``a last_checked in the future is fresh, with the window and without one`` () =
    let future = [ linkfire 1 (Some (now.AddHours 1.0)) None ]

    (queue now week future).Fresh |> should equal 1
    (queue now week future).Due |> should be Empty
    (queue now TimeSpan.Zero future).Fresh |> should equal 1
    (queue now TimeSpan.Zero future).Due |> should be Empty

[<Fact>]
let ``a zero window makes every past last_checked due`` () =
    let records = [ linkfire 1 (ago (TimeSpan.FromSeconds 1.0)) None; linkfire 2 (Some now) None; linkfire 3 (ago week) None ]

    let q = queue now TimeSpan.Zero records

    numbersDue q |> should equal [ 3; 1; 2 ]
    q.Fresh |> should equal 0

[<Fact>]
let ``the largest stored timestamp with the largest window is fresh and does not overflow`` () =
    let latest = DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero)

    let q = queue now (TimeSpan.FromDays 365.0) [ linkfire 1 (Some latest) None ]

    q.Due |> should be Empty
    q.Fresh |> should equal 1

// Per-run cap (ADR-71).

[<Fact>]
let ``queue defers nothing before the cap is applied`` () =
    (queue now week [ linkfire 1 None None; linkfire 2 None None ]).Deferred |> should equal 0

[<Fact>]
let ``a cap smaller than the due list keeps the head in queue order and counts the rest as deferred`` () =
    let records = [ linkfire 4 (ago week) None; linkfire 3 None None; linkfire 2 (ago (TimeSpan.FromDays 9.0)) None; linkfire 1 None None ]

    let q = queue now week records |> capped 2

    numbersDue q |> should equal [ 1; 3 ]
    q.Deferred |> should equal 2

[<Fact>]
let ``a cap larger than the due list keeps every due record and defers nothing`` () =
    let records = [ linkfire 1 None None; linkfire 2 (ago (TimeSpan.FromDays 1.0)) None ]

    let q = queue now week records |> capped 5

    numbersDue q |> should equal [ 1 ]
    q.Deferred |> should equal 0
    q.Fresh |> should equal 1

[<Fact>]
let ``resolved fields are replaced and the timestamp is set`` () =
    let updated, kind = applyResolved now (linkfire 1 None (Some "https://open.spotify.com/album/old")) (links (Some "https://open.spotify.com/album/new") None)

    kind |> should equal Resolved
    updated.Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/new")
    updated.LastChecked |> should equal (Some now)

[<Fact>]
let ``a field that extracts as none keeps its previous value and the record is retained`` () =
    let updated, kind = applyResolved now (linkfire 1 None (Some "https://open.spotify.com/album/old")) (links None (Some "https://music.apple.com/a"))

    kind |> should equal (Retained [ "spotify_url" ])
    updated.Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/old")
    updated.Links.AppleMusicUrl |> should equal (Some "https://music.apple.com/a")
    updated.LastChecked |> should equal (Some now)

[<Fact>]
let ``a field that is none in both places stays none and is not counted as kept`` () =
    let _, kind = applyResolved now (linkfire 1 None None) (links None None)

    kind |> should equal Resolved

[<Fact>]
let ``merge keeps the original order and changes only resolved records`` () =
    let original = [ linkfire 1 None None; linkfire 2 None None; linkfire 3 None None ]
    let resolved = { (linkfire 3 None None) with Links.SpotifyUrl = Some "https://open.spotify.com/album/x" }

    merge original [ resolved ] |> should equal [ linkfire 1 None None; linkfire 2 None None; resolved ]

[<Fact>]
let ``a youtube field that extracts as none keeps its previous value and is reported as kept`` () =
    let stored = { linkfire 1 None (Some "https://open.spotify.com/album/s") with Links.YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_old"; ListId = Some "OLAK5uy_old" } }
    let updated, kind = applyResolved now stored (links (Some "https://open.spotify.com/album/s") None)

    Expect.equal (Retained [ "youtube_music_url" ]) kind
    updated.Links.YouTube |> Option.map _.Url |> should equal (Some "https://music.youtube.com/browse/MPREb_old")
    updated.Links.YouTube |> Option.bind _.ListId |> should equal (Some "OLAK5uy_old")
