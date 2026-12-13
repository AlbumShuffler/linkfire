module Ports

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire

type Snapshot = { Records: Record list; BaseSha: string }

type StoreError =
    | NotFound
    | ShaConflict
    | Unauthorized
    | Network of string
    | Malformed of string

type WriteRequest = { BaseSha: string; Records: Record list; Message: string }

type GitHubStore = {
    Read  : unit -> Task<Result<Snapshot, StoreError>>
    Write : WriteRequest -> Task<Result<string, StoreError>>
}

/// Page index (0-based) -> raw HTML of the TKKG listing page, or an error text. No retries.
type CatalogueFetch = int -> Task<Result<string, string>>

/// The external service a resolve step called. Its name is the `stage` and `target` value in logs.
[<RequireQualifiedAccess>]
type Service =
    | Linkfire
    | YouTube

[<RequireQualifiedAccess>]
module Service =
    let name (service: Service) : string =
        match service with
        | Service.Linkfire -> "linkfire"
        | Service.YouTube -> "youtube"

type ResolveError =
    | Blocked of status: int
    | Timeout of detail: string       // exception type and message, with the stage that failed
    | ServerError of status: int
    | ClientError of status: int
    | Extraction of string
    | BrowserUnavailable of string
    | YouTubeUnresolved of detail: string   // YouTube Music answered with an unexpected HTTP status

/// What one Linkfire page gave. PageGone is about that album only and never stops a run (ADR-74).
type LinkfirePage =
    | PageLinks of ProviderLinks
    | PageGone of status: int    // HTTP 404 or 410

type LinkfireResolver = {
    Resolve : int -> string -> Task<Result<LinkfirePage, ResolveError>>   // episode number, linkfire URL
}

/// What YouTube Music answered for one album. All three are about that album only and never stop a run (ADR-73).
type BrowseLookup =
    | BrowseId of string                  // MPREb_...
    | PlaylistNotFound                    // HTTP 404 or 410
    | UnreadablePage of detail: string    // 2xx, but no single browse ID for the album, or a body over the size cap

/// Episode number, album list ID (OLAK5uy_...) -> what the playlist page says. An Error is a failed request (blocked,
/// timeout, 5xx, other unexpected status) and stops the run.
type YouTubeMusicLookup = {
    BrowseIdOf : int -> string -> Task<Result<BrowseLookup, ResolveError>>
}

type Level = Debug | Info | Warning
type LogValue = S of string | I of int | B of bool | Null
type Logger = { Emit : Level -> string -> (string * LogValue) list -> unit }

type Clock = { UtcNow : unit -> DateTimeOffset }

type DiscoverPorts = { FetchPage : CatalogueFetch; Store : GitHubStore; YouTube : YouTubeMusicLookup; Clock : Clock; Log : Logger }
type ResolvePorts  = { Store : GitHubStore; Resolver : LinkfireResolver; YouTube : YouTubeMusicLookup; Clock : Clock; Log : Logger }
