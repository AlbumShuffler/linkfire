module Outcome

open System
open Ports

/// One text for a list of error messages, as logged and as carried by InfraFailure and Malformed.
let joinErrors (errors: string list) : string = String.Join("; ", errors)

type RunOutcome =
    | Pushed of commit: string
    | CleanNoOp
    | StoppedPushed of commit: string * reason: ResolveError
    | StoppedFirst of reason: ResolveError
    | InfraFailure of message: string

/// Why a run wrote nothing. Its name is the `reason` of push.skip.
type SkipReason =
    | NoChanges
    | QueueEmpty

let skipReasonName (reason: SkipReason) : string =
    match reason with
    | NoChanges -> "no changes"
    | QueueEmpty -> "queue empty"

let exitCode (outcome: RunOutcome) : int =
    match outcome with
    | Pushed _ | CleanNoOp -> 0
    | InfraFailure _ -> 1
    | StoppedPushed _ -> 2
    | StoppedFirst _ -> 3

let name (outcome: RunOutcome) : string =
    match outcome with
    | Pushed _ -> "pushed"
    | CleanNoOp -> "clean_noop"
    | StoppedPushed _ -> "stopped_pushed"
    | StoppedFirst _ -> "stopped_first"
    | InfraFailure _ -> "infra_failure"

/// Short text for logs and exit messages: status codes and kinds only, never response bodies.
let storeErrorText (error: StoreError) : string =
    match error with
    | NotFound -> "records file not found"
    | ShaConflict -> "records file changed since it was read"
    | Unauthorized -> "GitHub rejected the request (401/403)"
    | Network detail -> $"GitHub request failed: %s{detail}"
    | Malformed detail -> $"records file is malformed: %s{detail}"

/// 404 and 410: the page is gone. A per-album outcome in both adapters, never a stop (ADR-73, ADR-74).
let isGoneStatus (status: int) : bool = status = 404 || status = 410

/// The error for an HTTP error status (400 and up); None below 400. Shared by the Linkfire and YouTube Music adapters,
/// which check isGoneStatus first.
let statusError (status: int) : ResolveError option =
    if status = 401 || status = 403 || status = 429 then Some (Blocked status)
    elif status >= 500 then Some (ServerError status)
    elif status >= 400 then Some (ClientError status)
    else None

let resolveErrorKind (error: ResolveError) : string =
    match error with
    | Blocked _ -> "blocked"
    | Timeout _ -> "timeout"
    | ServerError _ -> "server_error"
    | ClientError _ -> "client_error"
    | Extraction _ -> "extraction"
    | BrowserUnavailable _ -> "browser_unavailable"
    | YouTubeUnresolved _ -> "youtube_unresolved"

let resolveErrorStatus (error: ResolveError) : int option =
    match error with
    | Blocked status | ServerError status | ClientError status -> Some status
    | Timeout _ | Extraction _ | BrowserUnavailable _ | YouTubeUnresolved _ -> None

let resolveErrorText (error: ResolveError) : string =
    match error with
    | Blocked status -> $"blocked by Linkfire (HTTP %i{status})"
    | Timeout _ -> "Linkfire did not respond or render in time"
    | ServerError status -> $"Linkfire server error (HTTP %i{status})"
    | ClientError status -> $"Linkfire client error (HTTP %i{status})"
    | Extraction detail -> $"Linkfire page could not be extracted: %s{detail}"
    | BrowserUnavailable detail -> $"browser unavailable: %s{detail}"
    | YouTubeUnresolved detail -> $"YouTube Music lookup failed: %s{detail}"

/// The same categories as resolveErrorText, worded for the YouTube Music service. Used for YouTube lookups in Discover.
let youtubeErrorText (error: ResolveError) : string =
    match error with
    | Blocked status -> $"blocked by YouTube Music (HTTP %i{status})"
    | Timeout _ -> "YouTube Music did not respond in time"
    | ServerError status -> $"YouTube Music server error (HTTP %i{status})"
    | ClientError status -> $"YouTube Music client error (HTTP %i{status})"
    | Extraction detail -> $"YouTube Music page could not be extracted: %s{detail}"
    | YouTubeUnresolved _ | BrowserUnavailable _ -> resolveErrorText error

/// Cause text for logs. Only failures that carry a cause have one; HTTP status errors are described by their status.
let resolveErrorDetail (error: ResolveError) : string option =
    match error with
    | Timeout detail | Extraction detail | BrowserUnavailable detail | YouTubeUnresolved detail -> Some detail
    | Blocked _ | ServerError _ | ClientError _ -> None
