module Pipelines.Discover

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Outcome
open Core.Reconcile
open Pipelines.YouTubeStep

/// The field name of a merge case in discovery.diff, and its value in discover.reconcile.
let caseField (c: MergeCase) : string =
    match c with
    | Inserted -> "inserted"
    | Deleted -> "deleted"
    | ResetForReresolution -> "reset_for_reresolution"
    | SwitchedToDirect -> "switched_to_direct"
    | SwitchedToLinkfire -> "switched_to_linkfire"
    | DirectUpdated -> "direct_updated"
    | MetadataUpdated -> "metadata_updated"
    | Unchanged -> "unchanged"

/// Subject line with the counts. When records were deleted, the body lists each deleted episode as "- <number>: <title>",
/// ascending by number, so deletions are readable in git log without the diff.
let private commitMessage (cases: Map<MergeCase, int>) (deleted: Record list) : string =
    let count (c: MergeCase) = Map.find c cases
    let added = count Inserted
    let removed = count Deleted
    let updated =
        count ResetForReresolution + count SwitchedToDirect + count SwitchedToLinkfire
        + count DirectUpdated + count MetadataUpdated
    let subject = $"discovery: %i{added} added, %i{updated} updated, %i{removed} removed"
    match deleted with
    | [] -> subject
    | records ->
        let lines = records |> List.sortBy _.Number |> List.map (fun r -> $"- %i{r.Number}: %s{r.Title}")
        String.concat "\n" ([ subject; ""; "removed:" ] @ lines)

/// Turns each direct candidate's YouTube link into a browse URL. Stops at the first failed request; nothing is written
/// then. A missing or unreadable page only empties that candidate's YouTube field (ADR-73).
let private deriveYouTube (ports: DiscoverPorts) (stored: Record list) (entries: CandidateRecord list) : Task<Result<CandidateRecord list, string>> =
    let log = ports.Log.Emit
    let storedLink (number: int) = stored |> List.tryFind (fun r -> r.Number = number) |> Option.bind _.Links.YouTube
    let rec step (remaining: CandidateRecord list) (acc: CandidateRecord list) =
        task {
            match remaining with
            | [] -> return Ok (List.rev acc)
            | candidate :: rest ->
                match! derive ports.YouTube candidate.Number (storedLink candidate.Number) (candidate.Links.YouTube |> Option.map _.Url) with
                | Error error ->
                    log Warning Log.Event.DiscoverYouTubeFail
                        [ Log.Field.Number, I candidate.Number; Log.Field.Kind, S (resolveErrorKind error)
                          Log.Field.Status, (match resolveErrorStatus error with Some s -> I s | None -> Null)
                          Log.Field.Detail, (match resolveErrorDetail error with Some d -> S d | None -> Null) ]
                    return Error (youtubeErrorText error)
                | Ok derivation ->
                    let youtube =
                        match derivation with
                        | Derived link -> link
                        | Skipped reason ->
                            log Info Log.Event.DiscoverYouTubeSkip [ Log.Field.Number, I candidate.Number; Log.Field.Reason, S (Core.YouTubeMusic.dropReasonName reason) ]
                            None
                        | NotFound ->
                            log Warning Log.Event.DiscoverYouTubeUnresolved [ Log.Field.Number, I candidate.Number; Log.Field.Reason, S NotFoundReason ]
                            None
                        | Unreadable (detail, kept) ->
                            log Warning Log.Event.DiscoverYouTubeUnresolved
                                [ Log.Field.Number, I candidate.Number; Log.Field.Reason, S UnreadablePageReason; Log.Field.Detail, S detail ]
                            kept
                    return! step rest ({ candidate with Links.YouTube = youtube } :: acc)
        }
    step entries []

/// `blacklist` holds the catalogue titles to leave out, as read from the blacklist file (ADR-66).
let run (blacklist: Set<string>) (ports: DiscoverPorts) : Task<RunOutcome> =
    task {
        let log = ports.Log.Emit
        let observePage (page: Catalogue.TkkgCatalogue.PageReport) =
            log Debug Log.Event.CataloguePage
                [ Log.Field.Page, I page.Page; Log.Field.Url, S page.Url; Log.Field.Entries, I page.Entries
                  Log.Field.Errors, I page.Errors; Log.Field.ElapsedMs, I page.ElapsedMs ]
            for skipped in page.Skipped do
                log Info Log.Event.DiscoverSkip
                    [ Log.Field.Number, (match skipped.Number with Some n -> I n | None -> Null); Log.Field.Title, S skipped.Title
                      Log.Field.Reason, S (Catalogue.TkkgCatalogue.entrySkipReasonName skipped.Reason) ]
        match! Catalogue.TkkgCatalogue.crawlObserved blacklist ports.Clock.UtcNow observePage ports.FetchPage with
        | Error errors ->
            log Warning Log.Event.DiscoverCrawlFail [ Log.Field.Errors, I errors.Length; Log.Field.Messages, S (joinErrors errors) ]
            return InfraFailure (joinErrors errors)
        | Ok [] ->
            log Info Log.Event.DiscoverCrawlOk [ Log.Field.Entries, I 0 ]
            log Warning Log.Event.DiscoverValidateFail [ Log.Field.Errors, S Core.Validation.emptyCatalogueMessage ]
            return InfraFailure Core.Validation.emptyCatalogueMessage
        | Ok entries ->
            log Info Log.Event.DiscoverCrawlOk [ Log.Field.Entries, I entries.Length ]
            for entry in entries do
                log Debug Log.Event.DiscoverEntry [ Log.Field.Number, I entry.Number; Log.Field.Title, S entry.Title ]
            match! ports.Store.Read () with
            | Error error -> return InfraFailure (storeErrorText error)
            | Ok snapshot ->
                match! deriveYouTube ports snapshot.Records entries with
                | Error message -> return InfraFailure message
                | Ok derived ->
                    match Core.Validation.candidates derived with
                    | Error errors ->
                        log Warning Log.Event.DiscoverValidateFail [ Log.Field.Errors, S (joinErrors errors) ]
                        return InfraFailure (joinErrors errors)
                    | Ok candidates ->
                        let reconciliation = Core.Reconcile.reconcile snapshot.Records candidates
                        for (number, mergeCase) in reconciliation.Decisions do
                            log Debug Log.Event.DiscoverReconcile [ Log.Field.Number, I number; Log.Field.Case, S (caseField mergeCase) ]
                        log Info Log.Event.DiscoveryDiff [ for c in allCases -> caseField c, I (Map.find c reconciliation.Cases) ]
                        let deleted = reconciliation.Decisions |> List.filter (fun (_, c) -> c = Deleted) |> List.map fst
                        if not deleted.IsEmpty then
                            log Info Log.Event.DiscoverDelete [ Log.Field.Numbers, S (Log.listValue deleted) ]
                        let changed = reconciliation.Cases |> Map.exists (fun c n -> c <> Unchanged && n > 0)
                        if not changed then
                            log Info Log.Event.PushSkip [ Log.Field.Reason, S (skipReasonName NoChanges) ]
                            return CleanNoOp
                        else
                            let deletedRecords = snapshot.Records |> List.filter (fun r -> List.contains r.Number deleted)
                            let message = commitMessage reconciliation.Cases deletedRecords
                            let request : WriteRequest =
                                { BaseSha = snapshot.BaseSha
                                  Records = reconciliation.Records
                                  Message = message }
                            match! ports.Store.Write request with
                            | Ok commit ->
                                log Info Log.Event.PushOk [ Log.Field.Commit, S commit; Log.Field.Message, S message ]
                                return Pushed commit
                            | Error ShaConflict ->
                                log Warning Log.Event.PushConflict []
                                return InfraFailure (storeErrorText ShaConflict)
                            | Error error -> return InfraFailure (storeErrorText error)
    }
