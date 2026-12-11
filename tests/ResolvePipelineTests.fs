module ResolvePipelineTests

open System
open System.Collections.Generic
open System.Threading.Tasks
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports
open Outcome
open TestSupport

let private urlOf (number: int) = $"https://linkfire.com/{number}"

let private linkRecord (number: int) (lastChecked: DateTimeOffset option) (spotify: string option) : Record =
    { Number = number
      Title = $"Titel {number}"
      Description = "Text"
      LinkfireUrl = Some (urlOf number)
      Links = { SpotifyUrl = spotify; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = lastChecked }

let private directRecord (number: int) : Record =
    { Number = number
      Title = $"Titel {number}"
      Description = "Text"
      LinkfireUrl = None
      Links = { SpotifyUrl = Some "https://open.spotify.com/album/d"; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = None }

let private spotifyLinks (number: int) : ProviderLinks =
    { ProviderLinks.SpotifyUrl = Some $"https://open.spotify.com/album/{number}"
      ProviderLinks.AppleMusicUrl = None
      ProviderLinks.AmazonMusicUrl = None
      ProviderLinks.DeezerUrl = None; ProviderLinks.YouTube = None }

/// Resolver fake: answers from a table keyed by URL, records every call, and fails loudly for unknown URLs.
let private resolverOf (answers: IDictionary<string, Result<ProviderLinks, ResolveError>>) : LinkfireResolver * ResizeArray<string> =
    let calls = ResizeArray<string>()
    let resolver : LinkfireResolver =
        { Resolve = fun _ url ->
            calls.Add url
            Task.FromResult(answers.[url]) }
    resolver, calls

let private snapshot (records: Record list) : Snapshot = { Records = records; BaseSha = "base-1" }

let private okWrite (commit: string) : WriteRequest -> Result<string, StoreError> = fun _ -> Ok commit

let private run (store: Captured) (resolver: LinkfireResolver) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let ports : ResolvePorts = { Store = store.Store; Resolver = resolver; YouTube = noYouTube; Clock = fixedClock; Log = logger }
    (Pipelines.Resolve.run ports).Result, events

let private isInfra (outcome: RunOutcome) : bool =
    match outcome with
    | InfraFailure _ -> true
    | _ -> false

[<Fact>]
let ``an empty queue never calls the resolver and makes no commit`` () =
    let store = fakeStore (Ok (snapshot [ directRecord 100 ])) (okWrite "unused")
    let resolver, calls = resolverOf (dict [])

    let outcome, _ = run store resolver

    outcome |> should equal CleanNoOp
    calls |> should be Empty
    store.Writes () |> should be Empty

[<Fact>]
let ``a block on the second record pushes the first and stops`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-1")
    let resolver, calls =
        resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Error (Blocked 429) ])

    let outcome, events = run store resolver

    outcome |> should equal (StoppedPushed ("commit-1", Blocked 429))
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 242 ]
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 0 retained"
    write.Records |> List.map _.Number |> should equal [ 241; 242; 243 ]
    write.Records.Head.Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/241")
    write.Records.Head.LastChecked |> should equal (Some now)
    write.Records.[1] |> should equal (linkRecord 242 None None)
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail && List.contains (Log.Field.Status, I 429) e.Fields) |> should equal true

[<Fact>]
let ``a block on the first record stops with nothing written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (Timeout "goto failed") ])

    let outcome, _ = run store resolver

    outcome |> should equal (StoppedFirst (Timeout "goto failed"))
    store.Writes () |> should be Empty

/// Record 241 resolves, record 242 fails with the given error: the run stops, keeps 241, and never reaches 243.
let private stopsAfterFirstSuccess (error: ResolveError) =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-5")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Error error ])

    let outcome, _ = run store resolver

    outcome |> should equal (StoppedPushed ("commit-5", error))
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 242 ]
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 0 retained"
    write.Records |> List.map _.Number |> should equal [ 241; 242; 243 ]
    write.Records.Head.Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/241")
    write.Records.[1] |> should equal (linkRecord 242 None None)
    write.Records.[2] |> should equal (linkRecord 243 None None)

[<Fact>]
let ``an extraction error stops the run and keeps the earlier successes`` () =
    stopsAfterFirstSuccess (Extraction "no services rendered")

[<Fact>]
let ``a block stops the run and keeps the earlier successes`` () =
    stopsAfterFirstSuccess (Blocked 403)

[<Fact>]
let ``a timeout stops the run and keeps the earlier successes`` () =
    stopsAfterFirstSuccess (Timeout "goto failed")

[<Fact>]
let ``a browser that cannot start is an infrastructure failure with nothing written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (BrowserUnavailable "no binary") ])

    let outcome, _ = run store resolver

    isInfra outcome |> should equal true
    store.Writes () |> should be Empty

[<Fact>]
let ``a sha conflict after a partial run is an infrastructure failure`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (fun _ -> Error ShaConflict)
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Error (Blocked 403) ])

    let outcome, _ = run store resolver

    isInfra outcome |> should equal true
    store.Writes () |> should haveLength 1

[<Fact>]
let ``a successful run pushes every resolved record`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 (Some (now.AddDays(-1.0))) None ])) (okWrite "commit-2")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Ok (spotifyLinks 242) ])

    let outcome, _ = run store resolver

    outcome |> should equal (Pushed "commit-2")
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 242 ]
    store.Writes () |> List.exactlyOne |> _.Message |> should equal "resolution: 2 resolved, 0 retained"

[<Fact>]
let ``a retained field is counted and keeps its old value`` () =
    let oldSpotify = "https://open.spotify.com/album/old"
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None (Some oldSpotify) ])) (okWrite "commit-3")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok { ProviderLinks.SpotifyUrl = None; ProviderLinks.AppleMusicUrl = Some "https://music.apple.com/a"; ProviderLinks.AmazonMusicUrl = None; ProviderLinks.DeezerUrl = None; ProviderLinks.YouTube = None } ])

    let outcome, _ = run store resolver

    outcome |> should equal (Pushed "commit-3")
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 1 retained"
    write.Records.Head.Links.SpotifyUrl |> should equal (Some oldSpotify)
    write.Records.Head.Links.AppleMusicUrl |> should equal (Some "https://music.apple.com/a")

[<Fact>]
let ``direct records are never resolved`` () =
    let store = fakeStore (Ok (snapshot [ directRecord 100; linkRecord 241 None None ])) (okWrite "commit-4")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241) ])

    run store resolver |> fst |> should equal (Pushed "commit-4")
    calls |> List.ofSeq |> should equal [ urlOf 241 ]

[<Fact>]
let ``record.ok carries the url and the elapsed time`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-6")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241) ])

    let _, events = run store resolver

    let ok = events () |> List.find (fun e -> e.Event = Log.Event.RecordOk)
    ok.Fields |> List.contains (Log.Field.Url, S (urlOf 241)) |> should equal true
    ok.Fields |> List.contains (Log.Field.ElapsedMs, I 0) |> should equal true

[<Fact>]
let ``record.fail carries the url, the detail and no status for a timeout`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let detail = "wait for selector failed (Microsoft.Playwright.PlaywrightException): Timeout 30000ms exceeded."
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (Timeout detail) ])

    let _, events = run store resolver

    let fail = events () |> List.find (fun e -> e.Event = Log.Event.RecordFail)
    fail.Fields |> List.contains (Log.Field.Url, S (urlOf 241)) |> should equal true
    fail.Fields |> List.contains (Log.Field.Detail, S detail) |> should equal true
    fail.Fields |> List.contains (Log.Field.Status, Null) |> should equal true

[<Fact>]
let ``record.retain carries the url`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None (Some "https://open.spotify.com/album/old") ])) (okWrite "commit-7")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok { ProviderLinks.SpotifyUrl = None; ProviderLinks.AppleMusicUrl = None; ProviderLinks.AmazonMusicUrl = None; ProviderLinks.DeezerUrl = None; ProviderLinks.YouTube = None } ])

    let _, events = run store resolver

    let retain = events () |> List.find (fun e -> e.Event = Log.Event.RecordRetain)
    retain.Fields |> List.contains (Log.Field.Url, S (urlOf 241)) |> should equal true

[<Fact>]
let ``resolve.progress counts each resolved record against the queue`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-8")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Ok (spotifyLinks 242) ])

    let _, events = run store resolver

    events ()
    |> List.filter (fun e -> e.Event = Log.Event.ResolveProgress)
    |> List.map _.Fields
    |> should equal [ [ Log.Field.Done, I 1; Log.Field.Total, I 2 ]; [ Log.Field.Done, I 2; Log.Field.Total, I 2 ] ]


// YouTube Music step: fake Linkfire, fake lookup, no network.

let private browseOf (id: string) = $"https://music.youtube.com/browse/{id}"
let private playlistOf (listId: string) = $"https://music.youtube.com/playlist?list={listId}"

let private withYouTube (url: string) (links: ProviderLinks) : ProviderLinks = { links with YouTube = Some { Url = url; ListId = None } }

let private runWithYouTube (store: Captured) (resolver: LinkfireResolver) (youtube: YouTubeMusicLookup) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let ports : ResolvePorts = { Store = store.Store; Resolver = resolver; YouTube = youtube; Clock = fixedClock; Log = logger }
    (Pipelines.Resolve.run ports).Result, events

let private hasEvent (name: string) (lvl: Level) (events: LogEntry list) : bool =
    events |> List.exists (fun e -> e.Event = name && e.Lvl = lvl)

[<Fact>]
let ``a playlist link is converted to the browse url by one lookup and written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-y1")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (Some "MPREb_abc123"))

    let outcome, events = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-y1")
    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_abc123"))
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordOk && List.contains (Log.Field.Fields, S "spotify_url,youtube_music_url") e.Fields) |> should equal true

[<Fact>]
let ``a stored browse url with the same list id is reused without any lookup`` () =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = Some "OLAK5uy_abc" } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-y2")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (Some "MPREb_new"))

    let outcome, _ = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-y2")
    calls |> should be Empty
    let written = (store.Writes () |> List.exactlyOne).Records.Head
    written.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_old"))
    written.Links.YouTube |> Option.bind _.ListId |> should equal (Some "OLAK5uy_abc")

[<Fact>]
let ``a changed list id re-derives and replaces the stored browse url`` () =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = Some "OLAK5uy_old" } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-y2b")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (Some "MPREb_new"))

    let outcome, _ = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-y2b")
    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    let written = (store.Writes () |> List.exactlyOne).Records.Head
    written.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_new"))
    written.Links.YouTube |> Option.bind _.ListId |> should equal (Some "OLAK5uy_abc")

[<Fact>]
let ``a 404 for a changed list id clears the stored browse url instead of keeping another album's`` () =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = Some "OLAK5uy_old" } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-y2c")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, _ = youtubeFake (fun _ _ -> Ok None)

    let outcome, _ = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-y2c")
    let written = (store.Writes () |> List.exactlyOne).Records.Head
    written.Links.YouTube |> Option.map _.Url |> should equal None
    written.Links.YouTube |> Option.bind _.ListId |> should equal None

[<Fact>]
let ``a stored browse url without a list id is never reused`` () =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = None } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-y2d")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (Some "MPREb_new"))

    runWithYouTube store resolver lookup |> ignore

    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_new"))

[<Fact>]
let ``a youtube page without an album (404) resolves the record with the field null and a warning`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-y3")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, _ = youtubeFake (fun _ _ -> Ok None)

    let outcome, events = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-y3")
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal None
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordYouTubeUnresolved && e.Lvl = Warning && List.contains (Log.Field.Reason, S "not_found") e.Fields) |> should equal true

[<Fact>]
let ``a blocked youtube lookup on the first record stops with nothing written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, _ = youtubeFake (fun _ _ -> Error (Blocked 403))

    let outcome, events = runWithYouTube store resolver lookup

    Expect.equal (StoppedFirst (Blocked 403)) outcome
    store.Writes () |> should be Empty
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail && List.contains (Log.Field.Stage, S "youtube") e.Fields) |> should equal true

[<Fact>]
let ``a changed youtube page stops the run as youtube_unresolved and keeps the Linkfire data out of the write`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-y4")
    let resolver, _ =
        resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Ok (withYouTube (playlistOf "OLAK5uy_def") (spotifyLinks 242)) ])
    let lookup, _ = youtubeFake (fun number _ -> if number = 242 then Error (YouTubeUnresolved "no browse ID on the page") else Ok (Some "MPREb_x"))

    let outcome, events = runWithYouTube store resolver lookup

    outcome |> should equal (StoppedPushed ("commit-y4", YouTubeUnresolved "no browse ID on the page"))
    let write = store.Writes () |> List.exactlyOne
    write.Records.[1] |> should equal (linkRecord 242 None None)
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail && List.contains (Log.Field.Kind, S "youtube_unresolved") e.Fields) |> should equal true

[<Fact>]
let ``a timeout on the second of two records pushes the first and stops`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-y5")
    let resolver, _ =
        resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)); urlOf 242, Ok (withYouTube (playlistOf "OLAK5uy_def") (spotifyLinks 242)) ])
    let lookup, _ = youtubeFake (fun number _ -> if number = 241 then Ok (Some "MPREb_a") else Error (Timeout "youtube fetch failed (System.Net.Http.HttpRequestException)"))

    let outcome, _ = runWithYouTube store resolver lookup

    outcome |> should equal (StoppedPushed ("commit-y5", Timeout "youtube fetch failed (System.Net.Http.HttpRequestException)"))
    let write = store.Writes () |> List.exactlyOne
    write.Records |> List.map _.Number |> should equal [ 241; 242 ]
    write.Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_a"))
    write.Records.[1] |> should equal (linkRecord 242 None None)

[<Fact>]
let ``a watch link is skipped with an info event and the lookup is never called`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-y6")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube "https://music.youtube.com/watch?v=abc" (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (Some "MPREb_x"))

    let outcome, events = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-y6")
    calls |> should be Empty
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal None
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordYouTubeSkip && e.Lvl = Info && List.contains (Log.Field.Reason, S "unsupported_form") e.Fields) |> should equal true

[<Fact>]
let ``a blocked linkfire page never reaches youtube`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (Blocked 429) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (Some "MPREb_x"))

    let outcome, _ = runWithYouTube store resolver lookup

    Expect.equal (StoppedFirst (Blocked 429)) outcome
    calls |> should be Empty

[<Fact>]
let ``two consecutive youtube 404s then a found page continue the run and write the success`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-n1")
    let resolver, _ =
        resolverOf (dict [ for n in [ 241; 242; 243 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let lookup, calls = youtubeFake (fun number _ -> if number = 243 then Ok (Some "MPREb_ok") else Ok None)

    let outcome, _ = runWithYouTube store resolver lookup

    outcome |> should equal (Pushed "commit-n1")
    calls.Count |> should equal 3
    let written = store.Writes () |> List.exactlyOne
    written.Records.[0].Links.YouTube |> Option.map _.Url |> should equal None
    written.Records.[1].Links.YouTube |> Option.map _.Url |> should equal None
    written.Records.[2].Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_ok"))

[<Fact>]
let ``three consecutive youtube 404s stop the run as youtube_unresolved and push the records before the stop`` () =
    let store = fakeStore (Ok (snapshot [ for n in [ 241; 242; 243; 244 ] -> linkRecord n None None ])) (okWrite "commit-n2")
    let resolver, _ =
        resolverOf (dict [ for n in [ 241; 242; 243; 244 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok None)

    let outcome, events = runWithYouTube store resolver lookup

    outcome |> should equal (StoppedPushed ("commit-n2", YouTubeUnresolved "playlist not found (HTTP 404) 3 times in a row"))
    calls.Count |> should equal 3
    let written = store.Writes () |> List.exactlyOne
    written.Records |> List.map _.Number |> should equal [ 241; 242; 243; 244 ]
    written.Records.[0].Links.YouTube |> Option.map _.Url |> should equal None
    written.Records.[1].Links.YouTube |> Option.map _.Url |> should equal None
    written.Records.[2] |> should equal (linkRecord 243 None None)
    written.Records.[3] |> should equal (linkRecord 244 None None)
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail && List.contains (Log.Field.Kind, S "youtube_unresolved") e.Fields && List.contains (Log.Field.Stage, S "youtube") e.Fields) |> should equal true

[<Fact>]
let ``a blocked youtube lookup after two 404s stops at once as blocked, not as the 404 threshold`` () =
    let store = fakeStore (Ok (snapshot [ for n in [ 241; 242; 243 ] -> linkRecord n None None ])) (okWrite "commit-n3")
    let resolver, _ =
        resolverOf (dict [ for n in [ 241; 242; 243 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let lookup, calls = youtubeFake (fun number _ -> if number = 243 then Error (Blocked 403) else Ok None)

    let outcome, _ = runWithYouTube store resolver lookup

    outcome |> should equal (StoppedPushed ("commit-n3", Blocked 403))
    calls.Count |> should equal 3
