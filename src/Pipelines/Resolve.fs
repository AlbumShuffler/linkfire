module Pipelines.Resolve

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Outcome
open Core.Resolution
open Pipelines.YouTubeStep

let private millisecondsBetween (start: DateTimeOffset) (finish: DateTimeOffset) : int =
    int (finish - start).TotalMilliseconds

/// A failed record stops the run. The stage says which service failed.
let private failRecord (ports: ResolvePorts) (record: Record) (url: string) (stage: Service) (error: ResolveError) (elapsed: int) : unit =
    let log = ports.Log.Emit
    let status = match resolveErrorStatus error with Some s -> I s | None -> Null
    let detail = match resolveErrorDetail error with Some d -> S d | None -> Null
    log Warning Log.Event.RecordFail
        [ Log.Field.Number, I record.Number; Log.Field.Url, S url; Log.Field.Stage, S (Service.name stage)
          Log.Field.Kind, S (resolveErrorKind error); Log.Field.Status, status; Log.Field.Detail, detail; Log.Field.ElapsedMs, I elapsed ]
    log Warning Log.Event.RunStop [ Log.Field.Reason, S (resolveErrorKind error) ]

/// One visited record: resolved (some fields possibly kept), or its Linkfire page is gone (ADR-74).
type private Visit =
    | Updated of record: Record * kind: ResolveKind
    | LinkfireGone of record: Record

let private recordOf (visit: Visit) : Record =
    match visit with
    | Updated (record, _) -> record
    | LinkfireGone record -> record

/// elapsed_ms covers the whole record, including the pacing wait that the adapters apply before each request.
let private resolveAll (ports: ResolvePorts) (queue: (Record * string) list) : Task<Visit list * ResolveError option> =
    let log = ports.Log.Emit
    let total = queue.Length
    let rec step (remaining: (Record * string) list) (acc: Visit list) =
        task {
            match remaining with
            | [] -> return List.rev acc, None
            | (record, url) :: rest ->
                let started = ports.Clock.UtcNow()
                let! linkfire = ports.Resolver.Resolve record.Number url
                match linkfire with
                | Error error ->
                    failRecord ports record url Service.Linkfire error (millisecondsBetween started (ports.Clock.UtcNow()))
                    return List.rev acc, Some error
                | Ok (PageGone status) ->
                    let finished = ports.Clock.UtcNow()
                    log Warning Log.Event.RecordLinkfireGone
                        [ Log.Field.Number, I record.Number; Log.Field.Url, S url; Log.Field.Status, I status
                          Log.Field.ElapsedMs, I (millisecondsBetween started finished) ]
                    log Info Log.Event.ResolveProgress [ Log.Field.Done, I (acc.Length + 1); Log.Field.Total, I total ]
                    // Links stay as they are. LastChecked moves, so the record waits for the re-check window instead of
                    // heading the queue on every run (ADR-74).
                    return! step rest (LinkfireGone { record with LastChecked = Some finished } :: acc)
                | Ok (PageLinks links) ->
                    match! derive ports.YouTube record.Number record.Links.YouTube (links.YouTube |> Option.map _.Url) with
                    | Error error ->
                        failRecord ports record url Service.YouTube error (millisecondsBetween started (ports.Clock.UtcNow()))
                        return List.rev acc, Some error
                    | Ok derivation ->
                        // A cleared stored link must not come back through null-preservation; a kept one does, and the
                        // record is then Retained (ADR-73).
                        let youtube, baseRecord =
                            match derivation with
                            | Derived link -> link, record
                            | Skipped reason ->
                                log Info Log.Event.RecordYouTubeSkip [ Log.Field.Number, I record.Number; Log.Field.Reason, S (Core.YouTubeMusic.dropReasonName reason) ]
                                None, record
                            | NotFound ->
                                log Warning Log.Event.RecordYouTubeUnresolved [ Log.Field.Number, I record.Number; Log.Field.Reason, S NotFoundReason ]
                                None, { record with Links.YouTube = None }
                            | Unreadable (detail, kept) ->
                                log Warning Log.Event.RecordYouTubeUnresolved
                                    [ Log.Field.Number, I record.Number; Log.Field.Reason, S UnreadablePageReason; Log.Field.Detail, S detail ]
                                None, { record with Links.YouTube = kept }
                        let finished = ports.Clock.UtcNow()
                        let elapsed = millisecondsBetween started finished
                        let resolvedLinks = { links with ProviderLinks.YouTube = youtube }
                        let updated, kind = applyResolved finished baseRecord resolvedLinks
                        match kind with
                        | Resolved ->
                            log Info Log.Event.RecordOk
                                [ Log.Field.Number, I record.Number; Log.Field.Url, S url; Log.Field.Fields, S (Log.listValue (presentFields resolvedLinks))
                                  Log.Field.ElapsedMs, I elapsed ]
                        | Retained kept ->
                            log Info Log.Event.RecordRetain [ Log.Field.Number, I record.Number; Log.Field.Url, S url; Log.Field.Kept, S (Log.listValue kept) ]
                        log Info Log.Event.ResolveProgress [ Log.Field.Done, I (acc.Length + 1); Log.Field.Total, I total ]
                        return! step rest (Updated (updated, kind) :: acc)
        }
    step queue []

/// RecheckDays is the re-check window (ADR-69): only records never checked or checked at least that many days ago are due.
/// MaxRecords is the per-run cap (ADR-71): at most that many due records are resolved; the rest wait for a later run.
type Settings = { RecheckDays: int; MaxRecords: int }

/// Reaching the cap is a normal end: the records resolved so far are pushed and the outcome is Pushed. A gone Linkfire page
/// is not a stop; its LastChecked bump is written like a resolved record, so a stop after it is StoppedPushed (ADR-74).
let run (settings: Settings) (ports: ResolvePorts) : Task<RunOutcome> =
    task {
        let log = ports.Log.Emit
        match! ports.Store.Read () with
        | Error error -> return InfraFailure (storeErrorText error)
        | Ok snapshot ->
            let now = ports.Clock.UtcNow()
            let { Due = queue; Fresh = fresh; Deferred = deferred } =
                Core.Resolution.queue now (TimeSpan.FromDays(float settings.RecheckDays)) snapshot.Records
                |> Core.Resolution.capped settings.MaxRecords
            log Info Log.Event.ResolveQueue
                [ Log.Field.Count, I queue.Length; Log.Field.Deferred, I deferred; Log.Field.Fresh, I fresh
                  Log.Field.RecheckDays, I settings.RecheckDays; Log.Field.MaxRecords, I settings.MaxRecords ]
            if queue.IsEmpty then
                log Info Log.Event.PushSkip [ Log.Field.Reason, S (skipReasonName QueueEmpty) ]
                return CleanNoOp
            else
                let! resolved, stop = resolveAll ports queue
                match stop, resolved with
                | Some (BrowserUnavailable _ as error), _ -> return InfraFailure (resolveErrorText error)
                | Some error, [] -> return StoppedFirst error
                | _, [] -> return CleanNoOp
                | _ ->
                    let kinds = resolved |> List.choose (function Updated (_, kind) -> Some kind | LinkfireGone _ -> None)
                    let retained = kinds |> List.filter (function Retained _ -> true | Resolved -> false) |> List.length
                    let gone = resolved.Length - kinds.Length
                    let counts = $"resolution: %i{kinds.Length} resolved, %i{retained} retained"
                    let request : WriteRequest =
                        { BaseSha = snapshot.BaseSha
                          Records = Core.Resolution.merge snapshot.Records (resolved |> List.map recordOf)
                          Message = if gone = 0 then counts else $"%s{counts}, %i{gone} gone" }
                    match! ports.Store.Write request with
                    | Ok commit ->
                        log Info Log.Event.PushOk [ Log.Field.Commit, S commit; Log.Field.Message, S request.Message ]
                        match stop with
                        | None -> return Pushed commit
                        | Some error -> return StoppedPushed (commit, error)
                    | Error ShaConflict ->
                        log Warning Log.Event.PushConflict []
                        return InfraFailure (storeErrorText ShaConflict)
                    | Error error -> return InfraFailure (storeErrorText error)
    }
