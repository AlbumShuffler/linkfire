module Pipelines.Resolve

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Outcome
open Core.Resolution

let private millisecondsBetween (start: DateTimeOffset) (finish: DateTimeOffset) : int =
    int (finish - start).TotalMilliseconds

/// elapsed_ms covers the whole record, including the LINKFIRE_PAUSE_MS wait that the browser adapter applies first.
let private resolveAll (ports: ResolvePorts) (queue: (Record * string) list) : Task<(Record * ResolveKind) list * ResolveError option> =
    let log = ports.Log.Emit
    let total = queue.Length
    let rec step (remaining: (Record * string) list) (acc: (Record * ResolveKind) list) =
        task {
            match remaining with
            | [] -> return List.rev acc, None
            | (record, url) :: rest ->
                let started = ports.Clock.UtcNow()
                let! result = ports.Resolver.Resolve record.Number url
                let finished = ports.Clock.UtcNow()
                let elapsed = millisecondsBetween started finished
                match result with
                | Ok links ->
                    let updated, kind = applyResolved finished record links
                    match kind with
                    | Resolved ->
                        log Info "record.ok"
                            [ "number", I record.Number; "url", S url; "fields", S (String.Join(",", presentFields links))
                              "elapsed_ms", I elapsed ]
                    | Retained kept ->
                        log Info "record.retain" [ "number", I record.Number; "url", S url; "kept", S (String.Join(",", kept)) ]
                    log Info "resolve.progress" [ "done", I (acc.Length + 1); "total", I total ]
                    return! step rest ((updated, kind) :: acc)
                | Error error ->
                    let status = match resolveErrorStatus error with Some s -> I s | None -> Null
                    let detail = match resolveErrorDetail error with Some d -> S d | None -> Null
                    log Warning "record.fail"
                        [ "number", I record.Number; "url", S url; "kind", S (resolveErrorKind error); "status", status
                          "detail", detail; "elapsed_ms", I elapsed ]
                    log Warning "run.stop" [ "reason", S (resolveErrorKind error) ]
                    return List.rev acc, Some error
        }
    step queue []

let run (ports: ResolvePorts) : Task<RunOutcome> =
    task {
        let log = ports.Log.Emit
        match! ports.Store.Read () with
        | Error error -> return InfraFailure (storeErrorText error)
        | Ok snapshot ->
            let queue = Core.Resolution.queue snapshot.Records
            log Info "resolve.queue" [ "count", I queue.Length ]
            if queue.IsEmpty then
                log Info "push.skip" [ "reason", S "queue empty" ]
                return CleanNoOp
            else
                let! resolved, stop = resolveAll ports queue
                match stop, resolved with
                | Some (BrowserUnavailable _ as error), _ -> return InfraFailure (resolveErrorText error)
                | Some error, [] -> return StoppedFirst error
                | _, [] -> return CleanNoOp
                | _ ->
                    let retained =
                        resolved
                        |> List.filter (fun (_, kind) -> match kind with Retained _ -> true | Resolved -> false)
                        |> List.length
                    let request : WriteRequest =
                        { BaseSha = snapshot.BaseSha
                          Records = Core.Resolution.merge snapshot.Records (resolved |> List.map fst)
                          Message = $"resolution: %i{resolved.Length} resolved, %i{retained} retained" }
                    match! ports.Store.Write request with
                    | Ok commit ->
                        log Info "push.ok" [ "commit", S commit; "message", S request.Message ]
                        match stop with
                        | None -> return Pushed commit
                        | Some error -> return StoppedPushed (commit, error)
                    | Error ShaConflict ->
                        log Warning "push.conflict" []
                        return InfraFailure (storeErrorText ShaConflict)
                    | Error error -> return InfraFailure (storeErrorText error)
    }
