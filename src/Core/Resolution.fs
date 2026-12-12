module Core.Resolution

open System
open KassettenWechsler.Linkfire

type ResolveKind =
    | Resolved
    | Retained of keptFields: string list

/// Due: Linkfire-sourced records to resolve, in resolution order, each with its Linkfire URL.
/// Fresh: Linkfire-sourced records left out because they were checked within the window; direct records are not counted.
/// Deferred: due records left for a later run by the per-run cap (ADR-71); 0 until `capped` is applied.
type ResolveQueue = { Due: (Record * string) list; Fresh: int; Deferred: int }

/// ADR-69. Inclusive boundary; a timestamp in the future is fresh. Subtracts the stored value from now instead of adding
/// the window to it, so no stored timestamp can overflow.
let isDue (now: DateTimeOffset) (recheck: TimeSpan) (lastChecked: DateTimeOffset option) : bool =
    match lastChecked with
    | None -> true
    | Some t -> now - t >= recheck

/// Due records in resolution order: never resolved first, then oldest, ties by Number.
let queue (now: DateTimeOffset) (recheck: TimeSpan) (records: Record list) : ResolveQueue =
    let due, fresh =
        records
        |> List.choose (fun r -> r.LinkfireUrl |> Option.map (fun url -> r, url))
        |> List.partition (fun (r, _) -> isDue now recheck r.LastChecked)
    { Due = due |> List.sortBy (fun (r, _) -> r.LastChecked, r.Number); Fresh = fresh.Length; Deferred = 0 }

/// ADR-71. Keeps at most maxRecords from the head of Due; the rest are counted as Deferred.
let capped (maxRecords: int) (q: ResolveQueue) : ResolveQueue =
    let kept = List.truncate maxRecords q.Due
    { q with Due = kept; Deferred = q.Deferred + q.Due.Length - kept.Length }

let presentFields (links: ProviderLinks) : string list =
    Core.Providers.all |> List.filter (fun s -> (s.Url links).IsSome) |> List.map _.Key

/// Null-preservation: a slot that extracted as None keeps its existing value; the YouTube URL keeps its list id with it.
/// Any kept slot makes the result Retained; the record is resolved either way and gets LastChecked = now.
let applyResolved (now: DateTimeOffset) (record: Record) (links: ProviderLinks) : Record * ResolveKind =
    let merged, kept =
        Core.Providers.all
        |> List.fold
            (fun (acc: ProviderLinks, kept: string list) s ->
                match s.Url links, s.Url record.Links with
                | None, Some _ -> s.Keep record.Links acc, kept @ [ s.Key ]
                | _ -> acc, kept)
            (links, [])
    { record with Links = merged; LastChecked = Some now }, (if kept.IsEmpty then Resolved else Retained kept)

/// Replaces the resolved records in place; every other record keeps its position and exact values.
let merge (original: Record list) (resolved: Record list) : Record list =
    let byNumber = resolved |> List.map (fun r -> r.Number, r) |> Map.ofList
    original |> List.map (fun r -> defaultArg (Map.tryFind r.Number byNumber) r)
