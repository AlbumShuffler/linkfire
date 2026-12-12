module Pipelines.YouTubeStep

open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Core.YouTubeMusic

/// A lookup only happens when nothing is stored, the stored link has no list id, or the list id changed (ADR-55).
/// NotFound clears the stored link: YouTube says the album's playlist does not exist. Unreadable keeps a stored link
/// that has no list id (`kept`), because a page problem is no evidence against it; a stored link for another list id
/// belongs to another album and is cleared (`kept` = None) (ADR-73).
type Derivation =
    | Derived of link: YouTubeLink option
    | Skipped of reason: DropReason
    | NotFound
    | Unreadable of detail: string * kept: YouTubeLink option

/// The `reason` logged for a NotFound derivation.
[<Literal>]
let NotFoundReason = "not_found"

/// The `reason` logged for an Unreadable derivation (ADR-73).
[<Literal>]
let UnreadablePageReason = "unreadable_page"

/// The one derivation path for Resolve and Discover. A stored browse URL is reused without a request only when its
/// list id equals the current album list id (ADR-48, ADR-55); a changed list id is looked up again. Only an Error
/// (a failed request) stops the run; a missing or unreadable page is a per-album outcome (ADR-73).
let derive (lookup: YouTubeMusicLookup) (number: int) (stored: YouTubeLink option) (raw: string option) : Task<Result<Derivation, ResolveError>> =
    task {
        match raw with
        | None -> return Ok (Derived None)
        | Some link ->
            match normalise link with
            | Browse url -> return Ok (Derived (Some { YouTubeLink.Url = url; ListId = None }))
            | Dropped reason -> return Ok (Skipped reason)
            | AlbumPlaylist listId ->
                match stored with
                | Some { Url = url; ListId = Some storedListId } when storedListId = listId ->
                    return Ok (Derived (Some { YouTubeLink.Url = url; ListId = Some listId }))
                | _ ->
                    match! lookup.BrowseIdOf number listId with
                    | Ok (BrowseId browseId) -> return Ok (Derived (Some { YouTubeLink.Url = browseUrl browseId; ListId = Some listId }))
                    | Ok PlaylistNotFound -> return Ok NotFound
                    | Ok (UnreadablePage detail) ->
                        return Ok (Unreadable (detail, stored |> Option.filter (fun link -> link.ListId.IsNone)))
                    | Error error -> return Error error
    }
