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
      Links = { SpotifyUrl = Some "https://open.spotify.com/album/s241"; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = Some now }

let private snapshot (records: Record list) : Snapshot = { Records = records; BaseSha = "base-1" }

let private ok (commit: string) : WriteRequest -> Result<string, StoreError> = fun _ -> Ok commit

let private run (fetch: CatalogueFetch) (store: Captured) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let outcome = Pipelines.Discover.run specialsBlacklist { FetchPage = fetch; Store = store.Store; YouTube = noYouTube; Clock = fixedClock; Log = logger }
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
    events () |> loggedEvents |> should contain Log.Event.PushConflict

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
          Links = { SpotifyUrl = Some "https://open.spotify.com/album/s100"; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
          LastChecked = None }
    let store = fakeStore (Ok (snapshot [ gone100; stale241 ])) (ok "commit-2")

    let outcome, _ = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    outcome |> should equal (Pushed "commit-2")
    let write = store.Writes () |> List.exactlyOne
    write.Message |> should equal "discovery: 0 added, 1 updated, 1 removed\n\nremoved:\n- 100: Weg"
    write.Records |> List.map _.Number |> should equal [ 241 ]
    write.Records.Head.LastChecked |> should equal (Some now)

[<Fact>]
let ``the diff is logged with one count per merge case`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-3")

    let _, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    let diff = events () |> List.find (fun e -> e.Event = Log.Event.DiscoveryDiff)
    diff.Fields |> List.length |> should equal 8
    diff.Fields |> List.contains ("inserted", I 1) |> should equal true

[<Fact>]
let ``a crawl failure names the failing page in discover.crawl.fail`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "unused")

    let _, events = run failingFetch store

    let fail = events () |> List.find (fun e -> e.Event = Log.Event.DiscoverCrawlFail)
    fail.Fields |> List.contains (Log.Field.Errors, I 1) |> should equal true
    fail.Fields |> List.contains (Log.Field.Messages, S "page 1: network down") |> should equal true

[<Fact>]
let ``discover.delete names the deleted numbers`` () =
    let gone100 = stored 100 "Weg" None None
    let store = fakeStore (Ok (snapshot [ gone100; existing241 ])) (ok "commit-5")

    let _, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    let deleted = events () |> List.find (fun e -> e.Event = Log.Event.DiscoverDelete)
    deleted.Lvl |> should equal Info
    deleted.Fields |> should equal [ Log.Field.Numbers, S "100" ]
    events () |> loggedEvents |> should contain Log.Event.DiscoveryDiff

[<Fact>]
let ``per-page and per-number debug events are emitted`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-6")

    let _, events = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    let debugEvents = events () |> List.filter (fun e -> e.Lvl = Debug)
    debugEvents |> List.filter (fun e -> e.Event = Log.Event.CataloguePage) |> List.length |> should equal 2
    debugEvents |> List.filter (fun e -> e.Event = Log.Event.DiscoverEntry) |> List.map _.Fields |> should equal [ [ Log.Field.Number, I 241; Log.Field.Title, S "Titel 241" ] ]
    debugEvents |> List.filter (fun e -> e.Event = Log.Event.DiscoverReconcile) |> List.map _.Fields |> should equal [ [ Log.Field.Number, I 241; Log.Field.Case, S "inserted" ] ]
    events () |> List.filter (fun e -> e.Event = Log.Event.DiscoverDelete) |> should be Empty

[<Fact>]
let ``the commit message lists every deleted episode with its title in ascending order`` () =
    let store = fakeStore (Ok (snapshot [ stored 102 "Weg 2" None None; stored 100 "Weg" None None; existing241 ])) (ok "commit-10")

    let _, _ = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    (store.Writes () |> List.exactlyOne).Message
    |> should equal "discovery: 0 added, 0 updated, 2 removed\n\nremoved:\n- 100: Weg\n- 102: Weg 2"

[<Fact>]
let ``the commit message has no body when nothing was deleted`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-11")

    let _, _ = run (pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]) store

    (store.Writes () |> List.exactlyOne).Message |> should equal "discovery: 1 added, 0 updated, 0 removed"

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
    let skips = events () |> List.filter (fun e -> e.Event = Log.Event.DiscoverSkip)
    skips |> List.map _.Lvl |> should equal [ Info; Info ]
    skips |> List.map _.Fields |> should equal [ [ Log.Field.Number, I 236; Log.Field.Title, S "Schatten aus der Unterwelt – das Live-Album"; Log.Field.Reason, S "blacklisted" ]
                                                 [ Log.Field.Number, I 239; Log.Field.Title, S "Die Weihnachtsgeiseln"; Log.Field.Reason, S "blacklisted" ] ]
    let write = store.Writes () |> List.exactlyOne
    write.Records |> List.map (fun r -> r.Number, r.Title) |> should equal [ 236, "Schatten aus der Unterwelt"; 239, "Vollgas ins Verderben" ]

[<Fact>]
let ``catalogue.page reports each page's fields and the time its fetch took`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-8")
    let time = ref now
    let clock : Clock = { UtcNow = fun () -> time.Value }
    let pages = pagesFetch [ pageHtml [ linkEntry 241 "Titel 241" url241 ] ]
    let fetchMs = [ 250.0; 40.0 ]
    let slowFetch (index: int) =
        time.Value <- time.Value.AddMilliseconds(List.item (index - Catalogue.TkkgCatalogue.firstPage) fetchMs)
        pages index
    let logger, events = collectingLogger ()

    (Pipelines.Discover.run specialsBlacklist { FetchPage = slowFetch; Store = store.Store; YouTube = noYouTube; Clock = clock; Log = logger }).Result |> ignore

    events () |> List.filter (fun e -> e.Event = Log.Event.CataloguePage) |> List.map _.Fields
    |> should equal [ [ Log.Field.Page, I 1; Log.Field.Url, S "https://www.tkkg.de/produkte/hoerspiele?page=1"; Log.Field.Entries, I 1; Log.Field.Errors, I 0; Log.Field.ElapsedMs, I 250 ]
                      [ Log.Field.Page, I 2; Log.Field.Url, S "https://www.tkkg.de/produkte/hoerspiele?page=2"; Log.Field.Entries, I 0; Log.Field.Errors, I 0; Log.Field.ElapsedMs, I 40 ] ]

[<Fact>]
let ``a catalogue entry without an episode number is logged as discover.skip and not written`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-9")
    let special = """<div id="detail0"><h3>Die Jagd nach dem Luxusadventskalender</h3><h4>TKKG Hörspiel</h4><h5>Inhalt</h5><p>Text</p><a href="https://linkfire.com/advent"><span>Jetzt anhören</span></a></div>"""
    let page = pageHtml [ special; linkEntry 241 "Titel 241" url241 ]

    let outcome, events = run (pagesFetch [ page ]) store

    outcome |> should equal (Pushed "commit-9")
    events () |> List.filter (fun e -> e.Event = Log.Event.DiscoverSkip) |> List.map (fun e -> e.Lvl, e.Fields)
    |> should equal [ Info, [ Log.Field.Number, Null; Log.Field.Title, S "Die Jagd nach dem Luxusadventskalender"; Log.Field.Reason, S "no_episode_number" ] ]
    store.Writes () |> List.exactlyOne |> _.Records |> List.map _.Number |> should equal [ 241 ]


// YouTube Music step in Discover: the lookup is the only effect besides the catalogue and the store.

let private browseOf (id: string) = $"https://music.youtube.com/browse/{id}"
let private playlistOf (listId: string) = $"https://music.youtube.com/playlist?list={listId}"

let private directEntryWith (number: int) (hrefs: string list) : string =
    let anchors = hrefs |> List.map (fun href -> $"""<a href="{href}">Anbieter</a>""") |> String.concat ""
    $"""<div id="detail{number}"><h3>Titel {number}</h3><h4>Folge {number}: Test</h4><h5>Inhalt</h5><p>Beschreibung {number}</p>{anchors}</div>"""

let private runWithYouTube (page: string) (store: Captured) (youtube: YouTubeMusicLookup) : RunOutcome * (unit -> LogEntry list) =
    let logger, events = collectingLogger ()
    let ports : DiscoverPorts = { FetchPage = pagesFetch [ page ]; Store = store.Store; YouTube = youtube; Clock = fixedClock; Log = logger }
    (Pipelines.Discover.run specialsBlacklist ports).Result, events

let private directSpotify = "https://open.spotify.com/album/s241"

[<Fact>]
let ``a playlist link in the catalogue is converted and stored as the browse url`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-d1")
    let page = pageHtml [ directEntryWith 241 [ directSpotify; playlistOf "OLAK5uy_abc" ] ]
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_abc"))

    let outcome, _ = runWithYouTube page store lookup

    outcome |> should equal (Pushed "commit-d1")
    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_abc"))

[<Fact>]
let ``a stored browse url with the same list id is reused and an unchanged record causes no lookup and no write`` () =
    let stored = { existing241 with LinkfireUrl = None; Links.SpotifyUrl = None; Links.DeezerUrl = Some "https://www.deezer.com/album/241"; LastChecked = None; Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = Some "OLAK5uy_abc" } }
    let store = fakeStore (Ok (snapshot [ stored ])) (ok "unused")
    let page = pageHtml [ directEntryWith 241 [ playlistOf "OLAK5uy_abc"; "https://www.deezer.com/album/241" ] ]
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_new"))

    let outcome, _ = runWithYouTube page store lookup

    outcome |> should equal CleanNoOp
    calls |> should be Empty
    store.Writes () |> should be Empty

[<Fact>]
let ``a changed playlist link in the catalogue re-derives and replaces the stored browse url`` () =
    let stored = { existing241 with LinkfireUrl = None; Links.SpotifyUrl = None; Links.DeezerUrl = Some "https://www.deezer.com/album/241"; LastChecked = None; Links.YouTube = Some { Url = browseOf "MPREb_old"; ListId = Some "OLAK5uy_old" } }
    let store = fakeStore (Ok (snapshot [ stored ])) (ok "commit-d2")
    let page = pageHtml [ directEntryWith 241 [ playlistOf "OLAK5uy_abc"; "https://www.deezer.com/album/241" ] ]
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_new"))

    let outcome, _ = runWithYouTube page store lookup

    outcome |> should equal (Pushed "commit-d2")
    calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_abc" ]
    let written = (store.Writes () |> List.exactlyOne).Records.Head
    written.Links.YouTube |> Option.map _.Url |> should equal (Some (browseOf "MPREb_new"))
    written.Links.YouTube |> Option.bind _.ListId |> should equal (Some "OLAK5uy_abc")

[<Fact>]
let ``a blocked youtube lookup in discover fails the run with nothing written`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "unused")
    let page = pageHtml [ directEntryWith 241 [ directSpotify; playlistOf "OLAK5uy_abc" ] ]
    let lookup, _ = youtubeFake (fun _ _ -> Error (Blocked 403))

    let outcome, events = runWithYouTube page store lookup

    isInfra outcome |> should equal true
    store.Writes () |> should be Empty
    events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeFail && e.Lvl = Warning) |> should equal true

[<Fact>]
let ``a 404 for a catalogue playlist keeps the entry with its other provider and the field null`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-d4")
    let page = pageHtml [ directEntryWith 241 [ directSpotify; playlistOf "OLAK5uy_abc" ] ]
    let lookup, _ = youtubeFake (fun _ _ -> Ok PlaylistNotFound)

    let outcome, events = runWithYouTube page store lookup

    outcome |> should equal (Pushed "commit-d4")
    (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> Option.map _.Url |> should equal None
    events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeUnresolved && e.Lvl = Warning) |> should equal true

/// A direct record with a stored pair, and a catalogue entry whose playlist (OLAK5uy_new) must be looked up.
let private storedDirect (storedListId: string option) (answer: BrowseLookup) =
    let stored =
        { existing241 with
            LinkfireUrl = None; Links.SpotifyUrl = None; Links.DeezerUrl = Some "https://www.deezer.com/album/241"; LastChecked = None
            Links.YouTube = Some { Url = browseOf "MPREb_stored"; ListId = storedListId } }
    let store = fakeStore (Ok (snapshot [ stored ])) (ok "commit-k")
    let page = pageHtml [ directEntryWith 241 [ playlistOf "OLAK5uy_new"; "https://www.deezer.com/album/241" ] ]
    let lookup, calls = youtubeFake (fun _ _ -> Ok answer)
    let outcome, events = runWithYouTube page store lookup
    outcome, events, calls, store

[<Fact>]
let ``discover clears a stored link for another list id on an unreadable page or a 404`` () =
    for answer in [ UnreadablePage "no browse ID"; PlaylistNotFound ] do
        let outcome, events, calls, store = storedDirect (Some "OLAK5uy_old") answer

        outcome |> should equal (Pushed "commit-k")
        calls |> List.ofSeq |> should equal [ 241, "OLAK5uy_new" ]
        (store.Writes () |> List.exactlyOne).Records.Head.Links.YouTube |> should equal None
        events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeUnresolved && e.Lvl = Warning) |> should equal true

[<Fact>]
let ``discover keeps a stored link without a list id on an unreadable page`` () =
    let outcome, events, calls, store = storedDirect None (UnreadablePage "no browse ID")

    outcome |> should equal CleanNoOp
    calls.Count |> should equal 1
    store.Writes () |> should be Empty
    events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeUnresolved && List.contains (Log.Field.Reason, S "unreadable_page") e.Fields) |> should equal true

[<Fact>]
let ``any number of 404s in a row in discover never stops the run`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-d6")
    let numbers = [ 241 .. 245 ]
    let page = pageHtml [ for n in numbers -> directEntryWith n [ directSpotify; playlistOf $"OLAK5uy_{n}" ] ]
    let lookup, calls = youtubeFake (fun _ _ -> Ok PlaylistNotFound)

    let outcome, events = runWithYouTube page store lookup

    outcome |> should equal (Pushed "commit-d6")
    calls.Count |> should equal numbers.Length
    (store.Writes () |> List.exactlyOne).Records |> List.map _.Number |> should equal numbers
    events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeFail) |> should equal false

[<Fact>]
let ``an unreadable youtube page in discover keeps the entry without youtube, warns and writes`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-d7")
    let page = pageHtml [ for n in [ 241; 242; 243 ] -> directEntryWith n [ directSpotify; playlistOf $"OLAK5uy_{n}" ] ]
    let detail = "canonical link is not an album playlist"
    let lookup, _ = youtubeFake (fun number _ -> if number = 242 then Ok (UnreadablePage detail) else Ok (BrowseId $"MPREb_{number}"))

    let outcome, events = runWithYouTube page store lookup

    outcome |> should equal (Pushed "commit-d7")
    let written = (store.Writes () |> List.exactlyOne).Records
    written |> List.map _.Number |> should equal [ 241; 242; 243 ]
    written |> List.map (fun r -> r.Links.YouTube |> Option.map _.Url)
    |> should equal [ Some (browseOf "MPREb_241"); None; Some (browseOf "MPREb_243") ]
    events ()
    |> List.filter (fun e -> e.Event = Log.Event.DiscoverYouTubeUnresolved)
    |> should equal
        [ { Lvl = Warning
            Event = Log.Event.DiscoverYouTubeUnresolved
            Fields = [ Log.Field.Number, I 242; Log.Field.Reason, S "unreadable_page"; Log.Field.Detail, S detail ] } ]
    events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeFail) |> should equal false

[<Fact>]
let ``a catalogue watch link is skipped with an info event`` () =
    let store = fakeStore (Ok (snapshot [])) (ok "commit-d5")
    let page = pageHtml [ directEntryWith 241 [ directSpotify; "https://music.youtube.com/watch?v=abc" ] ]
    let lookup, calls = youtubeFake (fun _ _ -> Ok (BrowseId "MPREb_x"))

    let outcome, events = runWithYouTube page store lookup

    outcome |> should equal (Pushed "commit-d5")
    calls |> should be Empty
    events () |> List.exists (fun e -> e.Event = Log.Event.DiscoverYouTubeSkip && e.Lvl = Info) |> should equal true
