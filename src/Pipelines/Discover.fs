module Pipelines.Discover

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Outcome
open Core.Reconcile

let private caseField (c: MergeCase) : string =
    match c with
    | Inserted -> "inserted"
    | Deleted -> "deleted"
    | ResetForReresolution -> "reset_for_reresolution"
    | SwitchedToDirect -> "switched_to_direct"
    | SwitchedToLinkfire -> "switched_to_linkfire"
    | DirectUpdated -> "direct_updated"
    | MetadataUpdated -> "metadata_updated"
    | Unchanged -> "unchanged"

let private commitMessage (cases: Map<MergeCase, int>) : string =
    let count (c: MergeCase) = Map.find c cases
    let added = count Inserted
    let removed = count Deleted
    let updated =
        count ResetForReresolution + count SwitchedToDirect + count SwitchedToLinkfire
        + count DirectUpdated + count MetadataUpdated
    $"discovery: %i{added} added, %i{updated} updated, %i{removed} removed"

let run (ports: DiscoverPorts) : Task<RunOutcome> =
    task {
        let log = ports.Log.Emit
        match! Catalogue.TkkgCatalogue.crawl ports.FetchPage with
        | Error errors ->
            log Warning "discover.crawl.fail" [ "errors", I errors.Length ]
            return InfraFailure (String.Join("; ", errors))
        | Ok entries ->
            log Info "discover.crawl.ok" [ "entries", I entries.Length ]
            match Core.Validation.candidates entries with
            | Error errors ->
                log Warning "discover.validate.fail" [ "errors", S (String.Join("; ", errors)) ]
                return InfraFailure (String.Join("; ", errors))
            | Ok candidates ->
                match! ports.Store.Read () with
                | Error error -> return InfraFailure (storeErrorText error)
                | Ok snapshot ->
                    let reconciliation = Core.Reconcile.reconcile snapshot.Records candidates
                    log Info "discovery.diff" [ for c in allCases -> caseField c, I (Map.find c reconciliation.Cases) ]
                    let changed = reconciliation.Cases |> Map.exists (fun c n -> c <> Unchanged && n > 0)
                    if not changed then
                        log Info "push.skip" [ "reason", S "no changes" ]
                        return CleanNoOp
                    else
                        let message = commitMessage reconciliation.Cases
                        let request : WriteRequest =
                            { BaseSha = snapshot.BaseSha
                              Records = reconciliation.Records
                              Message = message }
                        match! ports.Store.Write request with
                        | Ok commit ->
                            log Info "push.ok" [ "commit", S commit; "message", S message ]
                            return Pushed commit
                        | Error ShaConflict ->
                            log Warning "push.conflict" []
                            return InfraFailure (storeErrorText ShaConflict)
                        | Error error -> return InfraFailure (storeErrorText error)
    }
