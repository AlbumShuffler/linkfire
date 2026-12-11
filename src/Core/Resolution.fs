module Core.Resolution

open System
open KassettenWechsler.Linkfire

type ResolveKind =
    | Resolved
    | Retained of keptFields: string list

/// Linkfire-sourced records in resolution order: never resolved first, then oldest, ties by Number.
let queue (records: Record list) : (Record * string) list =
    records
    |> List.choose (fun r -> r.LinkfireUrl |> Option.map (fun url -> r, url))
    |> List.sortBy (fun (r, _) -> r.LastChecked, r.Number)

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
