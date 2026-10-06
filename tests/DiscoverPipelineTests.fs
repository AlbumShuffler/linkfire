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
    let outcome = Pipelines.Discover.run { FetchPage = fetch; Store = store.Store; Clock = fixedClock; Log = logger }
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

[<Fact>]
let ``a crawl failure names the failing page in discover.crawl.fail`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "unused")

    let _, events = run failingFetch store

    let fail = events () |> List.find (fun e -> e.Event = "discover.crawl.fail")
    fail.Fields |> List.contains ("errors", I 1) |> should equal true
    fail.Fields |> List.contains ("messages", S "page 0: network down") |> should equal true

[<Fact>]
let ``discover.delete names the deleted numbers`` () =
    let gone100 = stored 100 "Weg" None None
    let store = fakeStore (Ok (snapshot [ gone100; existing241 ])) (ok "commit-5")

    let _, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    let deleted = events () |> List.find (fun e -> e.Event = "discover.delete")
    deleted.Lvl |> should equal Info
    deleted.Fields |> should equal [ "numbers", S "100" ]
    events () |> loggedEvents |> should contain "discovery.diff"

[<Fact>]
let ``per-page and per-number debug events are emitted`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-6")

    let _, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    let debugEvents = events () |> List.filter (fun e -> e.Lvl = Debug)
    debugEvents |> List.filter (fun e -> e.Event = "catalogue.page") |> List.length |> should equal 2
    debugEvents |> List.filter (fun e -> e.Event = "discover.entry") |> List.map _.Fields |> should equal [ [ "number", I 241; "title", S "Titel 241" ] ]
    debugEvents |> List.filter (fun e -> e.Event = "discover.reconcile") |> List.map _.Fields |> should equal [ [ "number", I 241; "case", S "inserted" ] ]
    events () |> List.filter (fun e -> e.Event = "discover.delete") |> should be Empty

[<Fact>]
let ``blacklisted catalogue entries are logged as discover.skip and the rest is written`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-7")
    let page =
        pageHtml [ linkEntry 236 "Schatten aus der Unterwelt – das Live-Album " "https://linkfire.com/live"
                   linkEntry 236 "Schatten aus der Unterwelt" "https://linkfire.com/regular"
                   linkEntry 239 "Die Weihnachtsgeiseln " "https://linkfire.com/xmas"
                   linkEntry 239 "Vollgas ins Verderben" "https://linkfire.com/vollgas" ]

    let outcome, events = run (pagesFetch [ page ]) store

    outcome |> should equal (Pushed "commit-7")
    let skips = events () |> List.filter (fun e -> e.Event = "discover.skip")
    skips |> List.map _.Lvl |> should equal [ Info; Info ]
    skips |> List.map _.Fields |> should equal [ [ "number", I 236; "title", S "Schatten aus der Unterwelt – das Live-Album" ]
                                                 [ "number", I 239; "title", S "Die Weihnachtsgeiseln" ] ]
    let write = store.Writes () |> List.exactlyOne
    write.Records |> List.map (fun r -> r.Number, r.Title) |> should equal [ 236, "Schatten aus der Unterwelt"; 239, "Vollgas ins Verderben" ]

