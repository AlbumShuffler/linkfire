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
      SpotifyUrl = spotify
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      LastChecked = lastChecked }

let private directRecord (number: int) : Record =
    { Number = number
      Title = $"Titel {number}"
      Description = "Text"
      LinkfireUrl = None
      SpotifyUrl = Some "https://open.spotify.com/album/d"
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      LastChecked = None }

let private spotifyLinks (number: int) : ProviderLinks =
    { ProviderLinks.SpotifyUrl = Some $"https://open.spotify.com/album/{number}"
      ProviderLinks.AppleMusicUrl = None
      ProviderLinks.AmazonMusicUrl = None
      ProviderLinks.DeezerUrl = None }

/// Resolver fake: answers from a table keyed by URL, records every call, and fails loudly for unknown URLs.
let private resolverOf (answers: IDictionary<string, Result<ProviderLinks, ResolveError>>) : LinkfireResolver * ResizeArray<string> =
    let calls = ResizeArray<string>()
    let resolver : LinkfireResolver =
        { Resolve = fun url ->
            calls.Add url
            Task.FromResult(answers.[url]) }
    resolver, calls

let private snapshot (records: Record list) : Snapshot = { Records = records; BaseSha = "base-1" }

let private okWrite (commit: string) : WriteRequest -> Result<string, StoreError> = fun _ -> Ok commit

let private run (store: Captured) (resolver: LinkfireResolver) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let ports : ResolvePorts = { Store = store.Store; Resolver = resolver; Clock = fixedClock; Log = logger }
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
    write.Records.Head.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/241")
    write.Records.Head.LastChecked |> should equal (Some now)
    write.Records.[1] |> should equal (linkRecord 242 None None)
    events () |> List.exists (fun e -> e.Event = "record.fail" && List.contains ("status", I 429) e.Fields) |> should equal true

[<Fact>]
let ``a block on the first record stops with nothing written`` () =
    let store = fakeStore (Ok (snapshot [ linkRecord 241 None None ])) (okWrite "unused")
    let resolver, _ = resolverOf (dict [ urlOf 241, Error Timeout ])

    let outcome, _ = run store resolver

    outcome |> should equal (StoppedFirst Timeout)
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
    write.Records.Head.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/241")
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
    stopsAfterFirstSuccess Timeout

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
    let resolver, _ = resolverOf (dict [ urlOf 241, Ok { ProviderLinks.SpotifyUrl = None; ProviderLinks.AppleMusicUrl = Some "https://music.apple.com/a"; ProviderLinks.AmazonMusicUrl = None; ProviderLinks.DeezerUrl = None } ])

    let outcome, _ = run store resolver

    outcome |> should equal (Pushed "commit-3")
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "resolution: 1 resolved, 1 retained"
    write.Records.Head.SpotifyUrl |> should equal (Some oldSpotify)
    write.Records.Head.AppleMusicUrl |> should equal (Some "https://music.apple.com/a")

[<Fact>]
let ``direct records are never resolved`` () =
    let store = fakeStore (Ok (snapshot [ directRecord 100; linkRecord 241 None None ])) (okWrite "commit-4")
    let resolver, calls = resolverOf (dict [ urlOf 241, Ok (spotifyLinks 241) ])

    run store resolver |> fst |> should equal (Pushed "commit-4")
    calls |> List.ofSeq |> should equal [ urlOf 241 ]
