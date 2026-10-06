module Pipelines.YouTubeStep

open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Core.YouTubeMusic

type Derivation =
    | Derived of url: string option * listId: string option
    | Skipped of reason: string
    | NotFound

/// The browse URL and the list id it was derived from, when the record holds both.
let storedDerivation (record: Record) : (string * string) option =
    match record.YoutubeMusicUrl, record.YoutubeListId with
    | Some url, Some listId -> Some (url, listId)
    | _ -> None

/// Consecutive 404s from the playlist endpoint that stop a run (ADR-47, amended).
[<Literal>]
let NotFoundStopThreshold = 3

/// The consecutive-404 counter after one lookup. A 404 adds one and stops at the threshold. A page found resets it to
/// zero. Any other error leaves it unchanged and is not a stop here: the caller stops on the Error itself.
let advanceNotFound (previous: int) (lookup: Result<string option, ResolveError>) : int * bool =
    match lookup with
    | Ok None ->
        let count = previous + 1
        count, count >= NotFoundStopThreshold
    | Ok (Some _) -> 0, false
    | Error _ -> previous, false

/// The one derivation path for Resolve and Discover. A stored browse URL is reused without a request only when its
/// list id equals the current album list id (ADR-48, ADR-55); a changed list id is looked up again. Only a request
/// changes the counter. The threshold 404 becomes a YouTubeUnresolved error, which stops the run.
let derive (lookup: YouTubeMusicLookup) (number: int) (consecutiveNotFound: int) (stored: (string * string) option) (raw: string option) : Task<Result<Derivation * int, ResolveError>> =
    task {
        match raw with
        | None -> return Ok (Derived (None, None), consecutiveNotFound)
        | Some link ->
            match normalise link with
            | Browse url -> return Ok (Derived (Some url, None), consecutiveNotFound)
            | Dropped reason -> return Ok (Skipped reason, consecutiveNotFound)
            | AlbumPlaylist listId ->
                match stored with
                | Some (url, storedListId) when storedListId = listId -> return Ok (Derived (Some url, Some listId), consecutiveNotFound)
                | _ ->
                    let! lookupResult = lookup.BrowseIdOf number listId
                    let count, stop = advanceNotFound consecutiveNotFound lookupResult
                    match lookupResult with
                    | Ok (Some browseId) -> return Ok (Derived (Some (browseUrl browseId), Some listId), count)
                    | Ok None when stop ->
                        return Error (YouTubeUnresolved $"playlist not found (HTTP 404) %i{NotFoundStopThreshold} times in a row")
                    | Ok None -> return Ok (NotFound, count)
                    | Error error -> return Error error
    }
