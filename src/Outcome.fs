module Outcome

open Ports

type RunOutcome =
    | Pushed of commit: string
    | CleanNoOp
    | StoppedPushed of commit: string * reason: ResolveError
    | StoppedFirst of reason: ResolveError
    | InfraFailure of message: string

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
    | YouTubeUnresolved detail -> $"YouTube Music page could not be read: %s{detail}"

/// The same categories as resolveErrorText, worded for the YouTube Music service. Used for YouTube lookups in Discover.
let youtubeErrorText (error: ResolveError) : string =
    match error with
    | Blocked status -> $"blocked by YouTube Music (HTTP %i{status})"
    | Timeout _ -> "YouTube Music did not respond in time"
    | ServerError status -> $"YouTube Music server error (HTTP %i{status})"
    | ClientError status -> $"YouTube Music client error (HTTP %i{status})"
    | YouTubeUnresolved detail -> $"YouTube Music page could not be read: %s{detail}"
    | Extraction detail -> $"YouTube Music page could not be extracted: %s{detail}"
    | BrowserUnavailable detail -> $"browser unavailable: %s{detail}"

/// Cause text for logs. Only failures that carry a cause have one; HTTP status errors are described by their status.
let resolveErrorDetail (error: ResolveError) : string option =
    match error with
    | Timeout detail | Extraction detail | BrowserUnavailable detail | YouTubeUnresolved detail -> Some detail
    | Blocked _ | ServerError _ | ClientError _ -> None
