module Core.YouTubeMusic

open System
open System.Text.RegularExpressions

type Normalised =
    | Browse of url: string
    | AlbumPlaylist of listId: string
    | Dropped of reason: string

let private browseIdPattern = Regex(@"\AMPREb_[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)
let private listIdPattern = Regex(@"\AOLAK5uy_[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)
let private browseUrlPattern = Regex(@"\Ahttps://music\.youtube\.com/browse/MPREb_[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)

/// The only stored form: https://music.youtube.com/browse/MPREb_..., no query, no fragment.
let isBrowseUrl (url: string) : bool = browseUrlPattern.IsMatch url

let browseUrl (browseId: string) : string = $"https://music.youtube.com/browse/%s{browseId}"

/// The album list id (OLAK5uy_...) that a browse URL was derived from. Stored next to the URL so a changed list id re-derives.
let isAlbumListId (listId: string) : bool = listIdPattern.IsMatch listId

let private queryValues (name: string) (uri: Uri) : string list =
    uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun pair ->
        match pair.Split('=', 2) with
        | [| key; value |] when key = name -> Some (Uri.UnescapeDataString value)
        | [| key |] when key = name -> Some ""
        | _ -> None)
    |> List.ofArray

/// Classifies a music.youtube.com link already accepted by Core.Providers. Only the browse form and the album playlist form
/// (/playlist with exactly one list=OLAK5uy_... value) are usable. Everything else is Dropped.
let normalise (raw: string) : Normalised =
    match Uri.TryCreate(raw, UriKind.Absolute) with
    | true, uri when uri.Scheme = Uri.UriSchemeHttps && uri.Host = "music.youtube.com" ->
        match uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) with
        | [| "browse"; id |] when browseIdPattern.IsMatch id -> Browse (browseUrl id)
        | [| "playlist" |] ->
            match queryValues "list" uri with
            | [ listId ] when listIdPattern.IsMatch listId -> AlbumPlaylist listId
            | _ -> Dropped "unsupported_form"
        | _ -> Dropped "unsupported_form"
    | _ -> Dropped "unsupported_form"
