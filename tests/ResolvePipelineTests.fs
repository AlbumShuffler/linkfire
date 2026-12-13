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
let private resolverOfPages (answers: IDictionary<string, Result<LinkfirePage, ResolveError>>) : LinkfireResolver * ResizeArray<string> =
    let calls = ResizeArray<string>()
    let resolver : LinkfireResolver =
        { Resolve = fun _ url ->
            calls.Add url
            Task.FromResult(answers.[url]) }
    resolver, calls

/// The same for pages that render links: every Ok is a PageLinks.
let private resolverOf (answers: IDictionary<string, Result<ProviderLinks, ResolveError>>) : LinkfireResolver * ResizeArray<string> =
    resolverOfPages (dict [ for KeyValue (url, answer) in answers -> url, Result.map PageLinks answer ])

let private snapshot (records: Record list) : Snapshot = { Records = records; BaseSha = "base-1" }

let private okWrite (commit: string) : WriteRequest -> Result<string, StoreError> = fun _ -> Ok commit

/// The largest cap: tests that are not about the cap never reach it.
let private uncapped = 500

let private settings (recheckDays: int) (maxRecords: int) : Pipelines.Resolve.Settings =
    { RecheckDays = recheckDays; MaxRecords = maxRecords }

let private runWith (settings: Pipelines.Resolve.Settings) (store: Captured) (resolver: LinkfireResolver) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let ports : ResolvePorts = { Store = store.Store; Resolver = resolver; YouTube = noYouTube; Clock = fixedClock; Log = logger }
    (Pipelines.Resolve.run settings ports).Result, events

/// recheckDays 0 keeps every record with a past last_checked due, so tests that are not about the window see all of them.
let private run (recheckDays: int) (store: Captured) (resolver: LinkfireResolver) : RunOutcome * (unit -> LogEntry list) =
    runWith (settings recheckDays uncapped) store resolver

let private isInfra (outcome: RunOutcome) : bool =
    match outcome with
    | InfraFailure _ -> true
    | _ -> false

[<Fact>]
let ``an empty queue never calls the resolver and makes no commit`` () =
    let store = fakeStore (Ok (snapshot [ directRecord 100 ])) (okWrite "unused")
    let resolver, calls = resolverOf (dict [])

    let outcome, _ = run 0 store resolver

    outcome |> should equal CleanNoOp
    calls |> should be Empty
    store.Writes () |> should be Empty

[<Fact>]
let ``a block on the second record pushes the first and stops`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-1")
    let resolver, calls =
        resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Error (Blocked 429) ])

    let outcome, events = run 0 store resolver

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

    let outcome, _ = run 0 store resolver

    outcome |> should equal (StoppedFirst (Timeout "goto failed"))
    store.Writes () |> should be Empty

/// Record 241 resolves, record 242 fails with the given error: the run stops, keeps 241, and never reaches 243.
let private stopsAfterFirstSuccess (error: ResolveError) =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-5")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Error error ])

    let outcome, _ = run 0 store resolver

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

    let outcome, _ = run 0 store resolver

    isInfra outcome |> should equal true
    store.Writes () |> should be Empty

[<Fact>]
let ``a sha conflict after a partial run is an infrastructure failure`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (fun _ -> Error ShaConflict)
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Error (Blocked 403) ])

    let outcome, _ = run 0 store resolver

    isInfra outcome |> should equal true
    store.Writes () |> should haveLength 1

[<Fact>]
let ``a successful run pushes every resolved record`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 (Some (now.AddDays(-1.0))) None ])) (okWrite "commit-2")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Ok (spotifyLinks 242) ])

    let outcome, _ = run 0 store resolver

    outcome |> should equal (Pushed "commit-2")
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 242 ]
    store.Writes () |> List.exactlyOne |> _.Message |> should equal "resolution: 2 resolved, 0 retained"

[<Fact>]
let ``a retained field is counted and keeps its old value`` () =
    let oldSpotify = "https://open.spotify.com/album/old"
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None (Some oldSpotify) ])) (okWrite "commit-3")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok { ProviderLinks.SpotifyUrl = None; ProviderLinks.AppleMusicUrl = Some "https://music.apple.com/a"; ProviderLinks.AmazonMusicUrl = None; ProviderLinks.DeezerUrl = None; ProviderLinks.YouTube = None } ])

    let outcome, _ = run 0 store resolver

    outcome |> should equal (Pushed "commit-3")
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 1 retained"
    write.Records.Head.Links.SpotifyUrl |> should equal (Some oldSpotify)
    write.Records.Head.Links.AppleMusicUrl |> should equal (Some "https://music.apple.com/a")

[<Fact>]
let ``direct records are never resolved`` () =
    let store = fakeStore (Ok (snapshot [ directRecord 100; linkRecord 241 None None ])) (okWrite "commit-4")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241) ])

    run 0 store resolver |> fst |> should equal (Pushed "commit-4")
    calls |> List.ofSeq |> should equal [ urlOf 241 ]

[<Fact>]
let ``record.ok carries the url and the elapsed time`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-6")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241) ])

    let _, events = run 0 store resolver

    let ok = events () |> List.find (fun e -> e.Event = Log.Event.RecordOk)
    ok.Fields |> List.contains (Log.Field.Url, S (urlOf 241)) |> should equal true
    ok.Fields |> List.contains (Log.Field.ElapsedMs, I 0) |> should equal true

[<Fact>]
let ``record.fail carries the url, the detail and no status for a timeout`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let detail = "wait for selector failed (Microsoft.Playwright.PlaywrightException): Timeout 30000ms exceeded."
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (Timeout detail) ])

    let _, events = run 0 store resolver

    let fail = events () |> List.find (fun e -> e.Event = Log.Event.RecordFail)
    fail.Fields |> List.contains (Log.Field.Url, S (urlOf 241)) |> should equal true
    fail.Fields |> List.contains (Log.Field.Detail, S detail) |> should equal true
    fail.Fields |> List.contains (Log.Field.Status, Null) |> should equal true

[<Fact>]
let ``record.retain carries the url`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None (Some "https://open.spotify.com/album/old") ])) (okWrite "commit-7")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok { ProviderLinks.SpotifyUrl = None; ProviderLinks.AppleMusicUrl = None; ProviderLinks.AmazonMusicUrl = None; ProviderLinks.DeezerUrl = None; ProviderLinks.YouTube = None } ])

    let _, events = run 0 store resolver

    let retain = events () |> List.find (fun e -> e.Event = Log.Event.RecordRetain)
    retain.Fields |> List.contains (Log.Field.Url, S (urlOf 241)) |> should equal true

[<Fact>]
let ``resolve.progress counts each resolved record against the queue`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-8")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Ok (spotifyLinks 242) ])

    let _, events = run 0 store resolver

    events ()
    |> List.filter (fun e -> e.Event = Log.Event.ResolveProgress)
    |> List.map _.Fields
    |> should equal [ [ Log.Field.Done, I 1; Log.Field.Total, I 2 ]; [ Log.Field.Done, I 2; Log.Field.Total, I 2 ] ]


// Re-check window (ADR-69).

let private daysAgo (days: float) = Some (now.AddDays(-days))

[<Fact>]
let ``with a 7-day window and every record checked yesterday nothing is resolved or written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 (daysAgo 1.0) None; linkRecord 242 (daysAgo 1.0) None; directRecord 100 ])) (okWrite "unused")
    let resolver, calls = resolverOf (dict [])

    let outcome, events = run 7 store resolver

    outcome |> should equal CleanNoOp
    calls |> should be Empty
    store.Writes () |> should be Empty
    events ()
    |> List.filter (fun e -> e.Event = Log.Event.ResolveQueue || e.Event = Log.Event.PushSkip)
    |> should equal
        [ { Lvl = Info
            Event = Log.Event.ResolveQueue
            Fields =
              [ Log.Field.Count, I 0; Log.Field.Deferred, I 0; Log.Field.Fresh, I 2; Log.Field.RecheckDays, I 7
                Log.Field.MaxRecords, I uncapped ] }
          { Lvl = Info; Event = Log.Event.PushSkip; Fields = [ Log.Field.Reason, S "queue empty" ] } ]

[<Fact>]
let ``with a 7-day window only due records are resolved and the others are written back unchanged in place`` () =
    let fresh = linkRecord 243 (daysAgo 1.0) None
    let records = [ linkRecord 241 (daysAgo 8.0) None; fresh; directRecord 100; linkRecord 242 None None ]
    let store = fakeStore (Ok (snapshot records)) (okWrite "commit-w1")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 242, Ok (spotifyLinks 242) ])

    let outcome, events = run 7 store resolver

    outcome |> should equal (Pushed "commit-w1")
    calls |> List.ofSeq |> should equal [ urlOf 242; urlOf 241 ]
    let write = store.Writes () |> List.exactlyOne
    write.Records |> List.map _.Number |> should equal [ 241; 243; 100; 242 ]
    write.Records.[1] |> should equal fresh
    write.Records.[2] |> should equal (directRecord 100)
    write.Message |> should equal "resolution: 2 resolved, 0 retained"
    events ()
    |> List.find (fun e -> e.Event = Log.Event.ResolveQueue)
    |> _.Fields
    |> should equal
        [ Log.Field.Count, I 2; Log.Field.Deferred, I 0; Log.Field.Fresh, I 1; Log.Field.RecheckDays, I 7; Log.Field.MaxRecords, I uncapped ]

// Gone Linkfire pages (ADR-74).

let private gonePage (status: int) : Result<LinkfirePage, ResolveError> = Ok (PageGone status)
let private linksPage (number: int) : Result<LinkfirePage, ResolveError> = Ok (PageLinks (spotifyLinks number))

[<Fact>]
let ``a gone linkfire page on the second of three records resolves the others and only bumps the gone record`` () =
    let gone = { linkRecord 242 (daysAgo 9.0) (Some "https://open.spotify.com/album/kept") with Links.YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_kept"; ListId = Some "OLAK5uy_kept" } }
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; gone; linkRecord 243 None None ])) (okWrite "commit-g1")
    let resolver, calls = resolverOfPages (dict [ urlOf 241, linksPage 241; urlOf 242, gonePage 404; urlOf 243, linksPage 243 ])

    let outcome, events = run 7 store resolver

    outcome |> should equal (Pushed "commit-g1")
    exitCode outcome |> should equal 0
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 243; urlOf 242 ]
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 2 resolved, 0 retained, 1 gone"
    write.Records |> List.map _.Number |> should equal [ 241; 242; 243 ]
    write.Records.[1] |> should equal { gone with LastChecked = Some now }
    write.Records.[0].Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/241")
    write.Records.[2].Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/243")
    events ()
    |> List.filter (fun e -> e.Event = Log.Event.RecordLinkfireGone)
    |> should equal
        [ { Lvl = Warning
            Event = Log.Event.RecordLinkfireGone
            Fields = [ Log.Field.Number, I 242; Log.Field.Url, S (urlOf 242); Log.Field.Status, I 404; Log.Field.ElapsedMs, I 0 ] } ]
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail || e.Event = Log.Event.RunStop) |> should equal false

[<Fact>]
let ``a gone page on the only due record pushes the last_checked bump and ends normally, for 404 and 410`` () =
    for status in [ 404; 410 ] do
        let record = linkRecord 241 None (Some "https://open.spotify.com/album/kept")
        let store = fakeStore (Ok (snapshot [ record; directRecord 100 ])) (okWrite "commit-g2")
        let resolver, _ = resolverOfPages (dict [ urlOf 241, gonePage status ])

        let outcome, events = run 7 store resolver

        outcome |> should equal (Pushed "commit-g2")
        exitCode outcome |> should equal 0
        let write = store.Writes () |> List.exactlyOne
        write.Message |> should equal "resolution: 0 resolved, 0 retained, 1 gone"
        write.Records |> should equal [ { record with LastChecked = Some now }; directRecord 100 ]
        events () |> List.exists (fun e -> e.Event = Log.Event.RecordLinkfireGone && List.contains (Log.Field.Status, I status) e.Fields) |> should equal true

[<Fact>]
let ``a gone page counts toward the cap`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-g3")
    let resolver, calls = resolverOfPages (dict [ urlOf 241, gonePage 410; urlOf 242, linksPage 242 ])

    let outcome, events = runWith (settings 7 2) store resolver

    outcome |> should equal (Pushed "commit-g3")
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 242 ]
    (store.Writes () |> List.exactlyOne).Message |> should equal "resolution: 1 resolved, 0 retained, 1 gone"
    events () |> List.exists (fun e -> e.Event = Log.Event.ResolveQueue && List.contains (Log.Field.Deferred, I 1) e.Fields) |> should equal true

[<Fact>]
let ``a stop after a gone page still pushes the bump and exits 2`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-g4")
    let resolver, _ = resolverOfPages (dict [ urlOf 241, gonePage 404; urlOf 242, Error (Blocked 429) ])

    let outcome, _ = run 7 store resolver

    outcome |> should equal (StoppedPushed ("commit-g4", Blocked 429))
    exitCode outcome |> should equal 2
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 0 resolved, 0 retained, 1 gone"
    write.Records |> should equal [ linkRecord 241 (Some now) None; linkRecord 242 None None ]

[<Fact>]
let ``another linkfire client error still stops the run`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "unused")
    let resolver, calls = resolverOf (dict [ urlOf 241, Error (ClientError 400) ])

    let outcome, _ = run 7 store resolver

    outcome |> should equal (StoppedFirst (ClientError 400))
    exitCode outcome |> should equal 3
    calls |> List.ofSeq |> should equal [ urlOf 241 ]
    store.Writes () |> should be Empty

// Per-run cap (ADR-71).

let private fourDue () = [ linkRecord 244 (daysAgo 9.0) None; linkRecord 243 None None; linkRecord 242 (daysAgo 20.0) None; linkRecord 241 None None ]

let private resolvesAll () =
    resolverOf (dict [ for n in [ 241; 242; 243; 244 ] -> urlOf n, Ok (spotifyLinks n) ])

[<Fact>]
let ``a cap smaller than the due list resolves the head in queue order, pushes it and ends normally`` () =
    let store = fakeStore (Ok (snapshot (fourDue ()))) (okWrite "commit-c1")
    let resolver, calls = resolvesAll ()

    let outcome, events = runWith (settings 7 2) store resolver

    outcome |> should equal (Pushed "commit-c1")
    exitCode outcome |> should equal 0
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 243 ]
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 2 resolved, 0 retained"
    write.Records |> List.map _.Number |> should equal [ 244; 243; 242; 241 ]
    write.Records.[0] |> should equal (linkRecord 244 (daysAgo 9.0) None)
    write.Records.[2] |> should equal (linkRecord 242 (daysAgo 20.0) None)
    write.Records.[1].LastChecked |> should equal (Some now)
    write.Records.[3].LastChecked |> should equal (Some now)
    events ()
    |> List.find (fun e -> e.Event = Log.Event.ResolveQueue)
    |> _.Fields
    |> should equal [ Log.Field.Count, I 2; Log.Field.Deferred, I 2; Log.Field.Fresh, I 0; Log.Field.RecheckDays, I 7; Log.Field.MaxRecords, I 2 ]

[<Fact>]
let ``a cap larger than the due list resolves every due record`` () =
    let store = fakeStore (Ok (snapshot (fourDue ()))) (okWrite "commit-c2")
    let resolver, calls = resolvesAll ()

    let outcome, events = runWith (settings 7 10) store resolver

    outcome |> should equal (Pushed "commit-c2")
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 243; urlOf 242; urlOf 244 ]
    events () |> List.exists (fun e -> e.Event = Log.Event.ResolveQueue && List.contains (Log.Field.Deferred, I 0) e.Fields) |> should equal true

[<Fact>]
let ``a failure before the cap still stops the run with exit 2 after a success`` () =
    let store = fakeStore (Ok (snapshot (fourDue ()))) (okWrite "commit-c3")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241); urlOf 243, Error (Blocked 429) ])

    let outcome, _ = runWith (settings 7 3) store resolver

    outcome |> should equal (StoppedPushed ("commit-c3", Blocked 429))
    exitCode outcome |> should equal 2
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 243 ]
    (store.Writes () |> List.exactlyOne).Message |> should equal "resolution: 1 resolved, 0 retained"

[<Fact>]
let ``a failure on the first record under a cap still stops with exit 3 and nothing written`` () =
    let store = fakeStore (Ok (snapshot (fourDue ()))) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (Blocked 403) ])

    let outcome, _ = runWith (settings 7 2) store resolver

    outcome |> should equal (StoppedFirst (Blocked 403))
    exitCode outcome |> should equal 3
    store.Writes () |> should be Empty

// YouTube Music step: fake Linkfire, fake lookup, no network.

let private browseOf (id: string) = $"https://music.youtube.com/browse/{id}"
let private playlistOf (listId: string) = $"https://music.youtube.com/playlist?list={listId}"

let private withYouTube (url: string) (links: ProviderLinks) : ProviderLinks = { links with YouTube = Some { Url = url; ListId = None } }

let private runWithYouTube (recheckDays: int) (store: Captured) (resolver: LinkfireResolver) (youtube: YouTubeMusicLookup) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let ports : ResolvePorts = { Store = store.Store; Resolver = resolver; YouTube = youtube; Clock = fixedClock; Log = logger }
    (Pipelines.Resolve.run (settings recheckDays uncapped) ports).Result, events

let private hasEvent (name: string) (lvl: Level) (events: LogEntry list) : bool =
    events |> List.exists (fun e -> e.Event = name && e.Lvl = lvl)

[<Fact>]
let ``a playlist link is converted to the browse url by one lookup and written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-y1")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_abc123"))

    let outcome, events = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-y1")
    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_abc123"))
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordOk && List.contains (Log.Field.Fields, S "spotify_url,youtube_music_url") e.Fields) |> should equal true

[<Fact>]
let ``a stored browse url with the same list id is reused without any lookup`` () =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = Some "OLAK5uy_abc" } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-y2")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_new"))

    let outcome, _ = runWithYouTube 0 store resolver lookup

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
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_new"))

    let outcome, _ = runWithYouTube 0 store resolver lookup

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
    let lookup, _ = youtubeFake (fun _ _ -> Ok PlaylistNotFound)

    let outcome, _ = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-y2c")
    let written = (store.Writes () |> List.exactlyOne).Records.Head
    written.Links.YouTube |> Option.map _.Url |> should equal None
    written.Links.YouTube |> Option.bind _.ListId |> should equal None

[<Fact>]
let ``a stored browse url without a list id is never reused`` () =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = None } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-y2d")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_new"))

    runWithYouTube 0 store resolver lookup |> ignore

    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_new"))

[<Fact>]
let ``a youtube page without an album (404) resolves the record with the field null and a warning`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-y3")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, _ = youtubeFake (fun _ _ -> Ok PlaylistNotFound)

    let outcome, events = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-y3")
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal None
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordYouTubeUnresolved && e.Lvl = Warning && List.contains (Log.Field.Reason, S "not_found") e.Fields) |> should equal true

[<Fact>]
let ``a blocked youtube lookup on the first record stops with nothing written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)) ])
    let lookup, _ = youtubeFake (fun _ _ -> Error (Blocked 403))

    let outcome, events = runWithYouTube 0 store resolver lookup

    Expect.equal (StoppedFirst (Blocked 403)) outcome
    store.Writes () |> should be Empty
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail && List.contains (Log.Field.Stage, S "youtube") e.Fields) |> should equal true

[<Fact>]
let ``an unreadable youtube page on the second of three records resolves all three, the second without youtube`` () =
    let stored = { linkRecord 242 None None with Links.YouTube = Some { Url = browseOf "MPREb_other"; ListId = Some "OLAK5uy_old" } }
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; stored; linkRecord 243 None None ])) (okWrite "commit-y4")
    let resolver, calls =
        resolverOf (dict [ for n in [ 241; 242; 243 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let detail = "canonical link is not an album playlist"
    let lookup, _ = youtubeFake (fun number _ -> if number = 242 then Ok (UnreadablePage detail) else Ok (BrowseId $"MPREb_{number}"))

    let outcome, events = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-y4")
    exitCode outcome |> should equal 0
    calls |> List.ofSeq |> should equal [ urlOf 241; urlOf 242; urlOf 243 ]
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 3 resolved, 0 retained"
    write.Records.[0].Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_241"))
    write.Records.[1].Links.YouTube |> should equal None
    write.Records.[1].Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/242")
    write.Records.[1].LastChecked |> should equal (Some now)
    write.Records.[2].Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_243"))
    events ()
    |> List.filter (fun e -> e.Event = Log.Event.RecordYouTubeUnresolved)
    |> should equal
        [ { Lvl = Warning
            Event = Log.Event.RecordYouTubeUnresolved
            Fields = [ Log.Field.Number, I 242; Log.Field.Reason, S "unreadable_page"; Log.Field.Detail, S detail ] } ]
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail || e.Event = Log.Event.RunStop) |> should equal false

[<Fact>]
let ``a timeout on the second of two records pushes the first and stops`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-y5")
    let resolver, _ =
        resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_abc") (spotifyLinks 241)); urlOf 242, Ok (withYouTube (playlistOf "OLAK5uy_def") (spotifyLinks 242)) ])
    let lookup, _ = youtubeFake (fun number _ -> if number = 241 then Ok (BrowseId "MPREb_a") else Error (Timeout "youtube fetch failed (System.Net.Http.HttpRequestException)"))

    let outcome, _ = runWithYouTube 0 store resolver lookup

    outcome |> should equal (StoppedPushed ("commit-y5", Timeout "youtube fetch failed (System.Net.Http.HttpRequestException)"))
    let write = store.Writes () |> List.exactlyOne
    write.Records |> List.map _.Number |> should equal [ 241; 242 ]
    write.Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_a"))
    write.Records.[1] |> should equal (linkRecord 242 None None)

[<Fact>]
let ``a watch link is skipped with an info event and the lookup is never called`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "commit-y6")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube "https://music.youtube.com/watch?v=abc" (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_x"))

    let outcome, events = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-y6")
    calls |> should be Empty
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal None
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordYouTubeSkip && e.Lvl = Info && List.contains (Log.Field.Reason, S "unsupported_form") e.Fields) |> should equal true

[<Fact>]
let ``a blocked linkfire page never reaches youtube`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Error (Blocked 429) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_x"))

    let outcome, _ = runWithYouTube 0 store resolver lookup

    Expect.equal (StoppedFirst (Blocked 429)) outcome
    calls |> should be Empty

[<Fact>]
let ``two consecutive youtube 404s then a found page continue the run and write the success`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None; linkRecord 243 None None ])) (okWrite "commit-n1")
    let resolver, _ =
        resolverOf (dict [ for n in [ 241; 242; 243 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let lookup, calls = youtubeFake (fun number _ -> if number = 243 then Ok (BrowseId "MPREb_ok") else Ok PlaylistNotFound)

    let outcome, _ = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-n1")
    calls.Count |> should equal 3
    let written = store.Writes () |> List.exactlyOne
    written.Records.[0].Links.YouTube |> Option.map _.Url |> should equal None
    written.Records.[1].Links.YouTube |> Option.map _.Url |> should equal None
    written.Records.[2].Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_ok"))

[<Fact>]
let ``a youtube redirect to another host stops the run under the usual exit rules`` () =
    let redirected = YouTubeUnresolved "redirected to consent.youtube.com"
    let resolver () =
        resolverOf (dict [ for n in [ 241; 242 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ]) |> fst

    let secondStore = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "commit-r1")
    let second, _ = youtubeFake (fun number _ -> if number = 242 then Error redirected else Ok (BrowseId "MPREb_a"))
    let outcome, events = runWithYouTube 0 secondStore (resolver ()) second
    outcome |> should equal (StoppedPushed ("commit-r1", redirected))
    exitCode outcome |> should equal 2
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail && List.contains (Log.Field.Stage, S "youtube") e.Fields) |> should equal true

    let firstStore = fakeStore (Ok (snapshot [ linkRecord 241 None None; linkRecord 242 None None ])) (okWrite "unused")
    let first, _ = youtubeFake (fun _ _ -> Error redirected)
    let outcome, _ = runWithYouTube 0 firstStore (resolver ()) first
    outcome |> should equal (StoppedFirst redirected)
    exitCode outcome |> should equal 3
    firstStore.Writes () |> should be Empty

/// A stored pair and a Linkfire page whose album playlist (OLAK5uy_new) must be looked up.
let private storedAndLookedUp (storedListId: string option) (answer: BrowseLookup) =
    let stored = { linkRecord 241 None None with Links.YouTube = Some { Url = browseOf "MPREb_stored"; ListId = storedListId } }
    let store = fakeStore (Ok (snapshot [ stored ])) (okWrite "commit-k")
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok (withYouTube (playlistOf "OLAK5uy_new") (spotifyLinks 241)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok answer)
    let outcome, events = runWithYouTube 0 store resolver lookup
    outcome, events, calls, store

[<Fact>]
let ``an unreadable page keeps a stored link that has no list id and reports it as retained`` () =
    let outcome, events, calls, store = storedAndLookedUp None (UnreadablePage "no browse ID")

    outcome |> should equal (Pushed "commit-k")
    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_new" ]
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 1 retained"
    write.Records.Head.Links.YouTube |> should equal (Some { Url = browseOf "MPREb_stored"; ListId = None })
    write.Records.Head.LastChecked |> should equal (Some now)
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordYouTubeUnresolved && List.contains (Log.Field.Reason, S "unreadable_page") e.Fields) |> should equal true
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordRetain && List.contains (Log.Field.Kept, S "youtube_music_url") e.Fields) |> should equal true

[<Fact>]
let ``an unreadable page clears a stored link for another list id`` () =
    let outcome, _, _, store = storedAndLookedUp (Some "OLAK5uy_old") (UnreadablePage "no browse ID")

    outcome |> should equal (Pushed "commit-k")
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 0 retained"
    write.Records.Head.Links.YouTube |> should equal None

[<Fact>]
let ``a 404 clears a stored link with or without a list id`` () =
    for storedListId in [ None; Some "OLAK5uy_old" ] do
        let outcome, _, _, store = storedAndLookedUp storedListId PlaylistNotFound

        outcome |> should equal (Pushed "commit-k")
        (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> should equal None

[<Fact>]
let ``any number of youtube 404s in a row never stops the run`` () =
    let numbers = [ 241 .. 246 ]
    let store = fakeStore (Ok (snapshot [ for n in numbers -> linkRecord n None None ])) (okWrite "commit-n2")
    let resolver, _ =
        resolverOf (dict [ for n in numbers -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let lookup, calls = youtubeFake (fun _ _ -> Ok PlaylistNotFound)

    let outcome, events = runWithYouTube 0 store resolver lookup

    outcome |> should equal (Pushed "commit-n2")
    calls.Count |> should equal numbers.Length
    let written = store.Writes () |> List.exactlyOne
    written.Records |> List.forall (fun r -> r.Links.YouTube.IsNone && r.LastChecked = Some now) |> should equal true
    events () |> List.filter (fun e -> e.Event = Log.Event.RecordYouTubeUnresolved) |> should haveLength numbers.Length
    events () |> List.exists (fun e -> e.Event = Log.Event.RecordFail) |> should equal false

[<Fact>]
let ``a blocked youtube lookup after 404s still stops the run`` () =
    let store = fakeStore (Ok (snapshot [ for n in [ 241; 242; 243 ] -> linkRecord n None None ])) (okWrite "commit-n3")
    let resolver, _ =
        resolverOf (dict [ for n in [ 241; 242; 243 ] -> urlOf n, Ok (withYouTube (playlistOf $"OLAK5uy_{n}") (spotifyLinks n)) ])
    let lookup, calls = youtubeFake (fun number _ -> if number = 243 then Error (Blocked 403) else Ok PlaylistNotFound)

    let outcome, _ = runWithYouTube 0 store resolver lookup

    outcome |> should equal (StoppedPushed ("commit-n3", Blocked 403))
    calls.Count |> should equal 3
