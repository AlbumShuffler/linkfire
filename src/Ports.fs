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

type ResolveError =
    | Blocked of status: int
    | Timeout of detail: string       // exception type and message, with the stage that failed
    | ServerError of status: int
    | ClientError of status: int
    | Extraction of string
    | BrowserUnavailable of string

type LinkfireResolver = {
    Resolve : int -> string -> Task<Result<ProviderLinks, ResolveError>>   // episode number, linkfire URL
}

type Level = Debug | Info | Warning
type LogValue = S of string | I of int | B of bool | Null
type Logger = { Emit : Level -> string -> (string * LogValue) list -> unit }

type Clock = { UtcNow : unit -> DateTimeOffset }

type DiscoverPorts = { FetchPage : CatalogueFetch; Store : GitHubStore; Clock : Clock; Log : Logger }
type ResolvePorts  = { Store : GitHubStore; Resolver : LinkfireResolver; Clock : Clock; Log : Logger }
