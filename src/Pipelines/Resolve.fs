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

/// A failed record stops the run. The stage says which service failed: linkfire or youtube.
let private failRecord (ports: ResolvePorts) (record: Record) (url: string) (stage: string) (error: ResolveError) (elapsed: int) : unit =
    let log = ports.Log.Emit
    let status = match resolveErrorStatus error with Some s -> I s | None -> Null
    let detail = match resolveErrorDetail error with Some d -> S d | None -> Null
    log Warning "record.fail"
        [ "number", I record.Number; "url", S url; "stage", S stage; "kind", S (resolveErrorKind error); "status", status
          "detail", detail; "elapsed_ms", I elapsed ]
    log Warning "run.stop" [ "reason", S (resolveErrorKind error) ]

/// elapsed_ms covers the whole record, including the pacing wait that the adapters apply before each request.
let private resolveAll (ports: ResolvePorts) (queue: (Record * string) list) : Task<(Record * ResolveKind) list * ResolveError option> =
    let log = ports.Log.Emit
    let total = queue.Length
    let rec step (remaining: (Record * string) list) (acc: (Record * ResolveKind) list) (consecutiveNotFound: int) =
        task {
            match remaining with
            | [] -> return List.rev acc, None
            | (record, url) :: rest ->
                let started = ports.Clock.UtcNow()
                let! linkfire = ports.Resolver.Resolve record.Number url
                match linkfire with
                | Error error ->
                    failRecord ports record url "linkfire" error (millisecondsBetween started (ports.Clock.UtcNow()))
                    return List.rev acc, Some error
                | Ok links ->
                    match! derive ports.YouTube record.Number consecutiveNotFound (storedDerivation record) links.YoutubeMusicUrl with
                    | Error error ->
                        failRecord ports record url "youtube" error (millisecondsBetween started (ports.Clock.UtcNow()))
                        return List.rev acc, Some error
                    | Ok (derivation, notFound) ->
                        // A 404 for a changed list id must not null-preserve the stored browse URL: it belongs to another album.
                        let youtubeUrl, youtubeListId, baseRecord =
                            match derivation with
                            | Derived (browse, listId) -> browse, listId, record
                            | Skipped reason ->
                                log Info "record.youtube_skip" [ "number", I record.Number; "reason", S reason ]
                                None, None, record
                            | NotFound ->
                                log Warning "record.youtube_unresolved" [ "number", I record.Number; "reason", S "not_found" ]
                                None, None, { record with YoutubeMusicUrl = None; YoutubeListId = None }
                        let finished = ports.Clock.UtcNow()
                        let elapsed = millisecondsBetween started finished
                        let resolvedLinks = { links with YoutubeMusicUrl = youtubeUrl; YoutubeListId = youtubeListId }
                        let updated, kind = applyResolved finished baseRecord resolvedLinks
                        match kind with
                        | Resolved ->
                            log Info "record.ok"
                                [ "number", I record.Number; "url", S url; "fields", S (String.Join(",", presentFields resolvedLinks))
                                  "elapsed_ms", I elapsed ]
                        | Retained kept ->
                            log Info "record.retain" [ "number", I record.Number; "url", S url; "kept", S (String.Join(",", kept)) ]
                        log Info "resolve.progress" [ "done", I (acc.Length + 1); "total", I total ]
                        return! step rest ((updated, kind) :: acc) notFound
        }
    step queue [] 0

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
