module TestSupport

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports

let now = DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero)

let fixedClock : Clock = { UtcNow = fun () -> now }

/// The specials of the shipped blacklist file, fixed here so catalogue tests do not depend on the file's contents.
let specialsBlacklist : Set<string> =
    set [ "Schatten aus der Unterwelt – das Live-Album"
          "Die Weihnachtsgeiseln"
          "Schreckliche Weihnacht überall (Adventskalender)"
          "Das Geheimnis um TKKG (Neuaufnahme)"
          "Adventskalender: Ein fast perfektes Weihnachtsmenü" ]

let emptyPage =
    "<html><body><!-- DO NOT REMOVE THIS COMMENT: LIST START --><!-- DO NOT REMOVE THIS COMMENT: LIST END --></body></html>"

let pageHtml (entries: string list) : string =
    let body = String.concat "\n" entries
    $"""<html><body>
<!-- DO NOT REMOVE THIS COMMENT: LIST START -->
{body}
<!-- DO NOT REMOVE THIS COMMENT: LIST END -->
</body></html>"""

let linkEntry (number: int) (title: string) (url: string) : string =
    $"""<div id="detail{number}"><h3>{title}</h3><h4>Folge {number}: Test</h4><h5>Inhalt</h5><p>Beschreibung {number}</p><a href="{url}"><span>Jetzt anhören</span></a></div>"""

/// Serves `pages` in order from the catalogue's first page; any other index gets an empty page.
let pagesFetch (pages: string list) : CatalogueFetch =
    fun index ->
        let position = index - Catalogue.TkkgCatalogue.firstPage
        Task.FromResult(Ok (if position >= 0 && position < pages.Length then List.item position pages else emptyPage))

/// Fails the test if a run calls YouTube where the test expects no lookup.
let noYouTube : YouTubeMusicLookup =
    { BrowseIdOf = fun _ _ -> failwith "YouTube must not be called in this test" }

/// Answers from a function of (episode number, album list id) and records every call.
let youtubeFake (answer: int -> string -> Result<string option, ResolveError>) : YouTubeMusicLookup * ResizeArray<int * string> =
    let calls = ResizeArray<int * string>()
    let lookup : YouTubeMusicLookup =
        { BrowseIdOf = fun number listId ->
            calls.Add((number, listId))
            Task.FromResult(answer number listId) }
    lookup, calls

let failingFetch : CatalogueFetch =
    fun _ -> Task.FromResult(Error "network down")

type Captured = {
    Store: GitHubStore
    ReadCount: unit -> int
    Writes: unit -> WriteRequest list
}

let fakeStore (read: Result<Snapshot, StoreError>) (write: WriteRequest -> Result<string, StoreError>) : Captured =
    let reads = ref 0
    let writes = ResizeArray<WriteRequest>()
    let store : GitHubStore =
        { Read = (fun () -> reads.Value <- reads.Value + 1; Task.FromResult read)
          Write = (fun request -> writes.Add request; Task.FromResult(write request)) }
    { Store = store
      ReadCount = (fun () -> reads.Value)
      Writes = (fun () -> List.ofSeq writes) }

type LogEntry = {
    Lvl: Level
    Event: string
    Fields: (string * LogValue) list
}

let collectingLogger () : Logger * (unit -> LogEntry list) =
    let entries = ResizeArray<LogEntry>()
    let logger : Logger = { Emit = fun level event fields -> entries.Add({ Lvl = level; Event = event; Fields = fields }) }
    logger, (fun () -> List.ofSeq entries)

let stored (number: int) (title: string) (linkfireUrl: string option) (lastChecked: DateTimeOffset option) : Record =
    { Number = number
      Title = title
      Description = $"Beschreibung {number}"
      LinkfireUrl = linkfireUrl
      Links = { SpotifyUrl = None; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = lastChecked }
