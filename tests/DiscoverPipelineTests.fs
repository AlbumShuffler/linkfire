module DiscoverPipelineTests

open System
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports
open Outcome
open TestSupport

let private isInfra (outcome: RunOutcome) : bool =
    match outcome with
    | InfraFailure _ -> true
    | _ -> false

let private loggedEvents (entries: LogEntry list) : string list = entries |> List.map _.Event

let private url241 = "https://linkfire.com/tkkg-241"

let private existing241 : Record =
    { Number = 241
      Title = "Titel 241"
      Description = "Beschreibung 241"
      LinkfireUrl = Some url241
      SpotifyUrl = Some "https://open.spotify.com/album/s241"
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      LastChecked = Some now }

let private snapshot (records: Record list) : Snapshot = { Records = records; BaseSha = "base-1" }

let private ok (commit: string) : WriteRequest -> Result<string, StoreError> = fun _ -> Ok commit

let private run (fetch: CatalogueFetch) (store: Captured) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let outcome = Pipelines.Discover.run { FetchPage = fetch; Store = store.Store; Log = logger }
    outcome.Result, events

[<Fact>]
let ``a crawl failure stops before the store is read or written`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "unused")

    let outcome, _ = run failingFetch store

    outcome |> isInfra |> should equal true
    store.ReadCount () |> should equal 0
    store.Writes () |> should be Empty

[<Fact>]
let ``an empty scrape is refused without touching the store`` () =
    let store = fakeStore (Ok (snapshot [ existing241 ])) (ok "unused")

    let outcome, _ = run (pagesFetch []) store

    outcome |> isInfra |> should equal true
    store.ReadCount () |> should equal 0
    store.Writes () |> should be Empty

[<Fact>]
let ``a missing records file fails the run without a write`` () =
    let store = fakeStore (Error NotFound) (ok "unused")

    let outcome, _ = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    outcome |> should equal (InfraFailure "records file not found")
    store.Writes () |> should be Empty

[<Fact>]
let ``unchanged data produces no commit`` () =
    let store = fakeStore (Ok (snapshot [ existing241 ])) (ok "unused")

    let outcome, _ = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    outcome |> should equal CleanNoOp
    store.Writes () |> should be Empty

[<Fact>]
let ``a sha conflict on write is an infrastructure failure and is logged`` () =
    let store = fakeStore (Ok (snapshot [])) (fun _ -> Error ShaConflict)

    let outcome, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    outcome |> should equal (InfraFailure "records file changed since it was read")
    store.Writes () |> should haveLength 1
    events () |> loggedEvents |> should contain "push.conflict"

[<Fact>]
let ``new entries produce one commit with the base sha and the exact message`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-1")
    let entries = [ linkEntry 242 "Titel 242" "https://linkfire.com/tkkg-242"; linkEntry 241 "Titel 241" url241 ]

    let outcome, _ = run (pagesFetch [ pageHtml entries ]) store

    outcome |> should equal (Pushed "commit-1")
    let write = store.Writes () |> List.exactlyOne
    write.BaseSha |> should equal "base-1"
    write.Message |> should equal "discovery: 2 added, 0 updated, 0 removed"
    write.Records |> List.map _.Number |> should equal [ 241; 242 ]

[<Fact>]
let ``updates and deletions are counted in the commit message`` () =
    let stale241 = { existing241 with Title = "Alt" }
    let gone100 : Record =
        { Number = 100
          Title = "Weg"
          Description = "Beschreibung 100"
          LinkfireUrl = None
          SpotifyUrl = Some "https://open.spotify.com/album/s100"
          AppleMusicUrl = None
          AmazonMusicUrl = None
          DeezerUrl = None
          LastChecked = None }
    let store = fakeStore (Ok (snapshot [ gone100; stale241 ])) (ok "commit-2")

    let outcome, _ = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    outcome |> should equal (Pushed "commit-2")
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "discovery: 0 added, 1 updated, 1 removed"
    write.Records |> List.map _.Number |> should equal [ 241 ]
    write.Records.Head.LastChecked |> should equal (Some now)

[<Fact>]
let ``the diff is logged with one count per merge case`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-3")

    let _, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    let diff = events () |> List.find (fun e -> e.Event = "discovery.diff")
    diff.Fields |> List.length |> should equal 8
    diff.Fields |> List.contains ("inserted", I 1) |> should equal true
