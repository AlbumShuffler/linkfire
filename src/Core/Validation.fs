module Core.Validation

open System
open KassettenWechsler.Linkfire

let isHttpsUrl (url: string) : bool =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.Scheme = Uri.UriSchemeHttps
    | _ -> false

let private browseUrlForm = Core.YouTubeMusic.browseUrl $"%s{Core.YouTubeMusic.BrowseIdPrefix}..."

let httpsUrlErrors (label: string) (key: string) (url: string option) : string list =
    match url with
    | Some u when not (isHttpsUrl u) -> [ $"%s{label}: %s{key} is not an absolute https URL" ]
    | _ -> []

/// The malformed-list-id message. RecordCodec also applies it to a stored list id that has no URL.
let listIdErrors (label: string) (listId: string option) : string list =
    match listId with
    | Some id when not (Core.YouTubeMusic.isAlbumListId id) -> [ $"%s{label}: %s{Core.Providers.Keys.YoutubeListId} must be an album list id %s{Core.YouTubeMusic.ListIdPrefix}..." ]
    | _ -> []

/// Stored-form errors of the provider slots, in table order, then the YouTube list id. Shared by candidates and stored records.
let linkErrors (label: string) (links: ProviderLinks) : string list =
    let urlErrors =
        Core.Providers.all
        |> List.collect (fun s ->
            match s.Rule, s.Url links with
            | Core.Providers.UrlRule.Https, url -> httpsUrlErrors label s.Key url
            | Core.Providers.UrlRule.YouTubeBrowse, Some u when not (Core.YouTubeMusic.isBrowseUrl u) -> [ $"%s{label}: %s{s.Key} must be a browse URL %s{browseUrlForm}" ]
            | Core.Providers.UrlRule.YouTubeBrowse, _ -> [])
    urlErrors @ listIdErrors label (links.YouTube |> Option.bind _.ListId)

/// Shape errors of a record or candidate. RecordCodec applies the same rules to stored records.
let shapeErrors (label: string) (number: int) (title: string) (description: string) : string list =
    [ if number <= 0 then $"%s{label}: %s{RecordKeys.Number} must be positive"
      if String.IsNullOrWhiteSpace title then $"%s{label}: %s{RecordKeys.Title} is blank"
      if String.IsNullOrWhiteSpace description then $"%s{label}: %s{RecordKeys.Description} is blank" ]

/// One error per number that occurs more than once, in first-occurrence order.
let duplicateNumberErrors (numbers: int list) : string list =
    numbers
    |> List.countBy id
    |> List.filter (fun (_, count) -> count > 1)
    |> List.map (fun (number, _) -> $"duplicate number %i{number}")

let private candidateErrors (c: CandidateRecord) : string list =
    let label = $"candidate %i{c.Number}"
    let sourceErrors =
        match c.LinkfireUrl.IsSome, not (Core.Providers.isEmpty c.Links) with
        | true, true -> [ $"%s{label}: has both a Linkfire url and provider urls" ]
        | false, false -> [ $"%s{label}: has neither a Linkfire url nor provider urls" ]
        | _ -> []
    shapeErrors label c.Number c.Title c.Description @ httpsUrlErrors label RecordKeys.LinkfireUrl c.LinkfireUrl @ linkErrors label c.Links @ sourceErrors

let emptyCatalogueMessage = "no candidates scraped: refusing an empty catalogue"

/// Validates the freshly scraped set. An empty set is rejected: it would otherwise delete every stored record.
let candidates (entries: CandidateRecord list) : Result<CandidateRecord list, string list> =
    if entries.IsEmpty then
        Error [ emptyCatalogueMessage ]
    else
        match (entries |> List.collect candidateErrors) @ duplicateNumberErrors (entries |> List.map _.Number) with
        | [] -> Ok entries
        | errors -> Error errors
