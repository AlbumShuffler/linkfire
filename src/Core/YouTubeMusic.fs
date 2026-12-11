module Core.YouTubeMusic

open System
open System.Text.RegularExpressions

[<Literal>]
let Host = "music.youtube.com"

/// Why a music.youtube.com link was not usable. Its name is the `reason` in logs.
type DropReason =
    | UnsupportedForm

let dropReasonName (reason: DropReason) : string =
    match reason with
    | UnsupportedForm -> "unsupported_form"

type Normalised =
    | Browse of url: string
    | AlbumPlaylist of listId: string
    | Dropped of reason: DropReason

[<Literal>]
let BrowseIdPrefix = "MPREb_"

[<Literal>]
let ListIdPrefix = "OLAK5uy_"

[<Literal>]
let private IdCharacters = "[A-Za-z0-9_-]+"

[<Literal>]
let private BrowseSegment = "browse"

[<Literal>]
let private PlaylistSegment = "playlist"

[<Literal>]
let private ListParameter = "list"

/// An unanchored browse ID; the anchored forms below build on it.
let browseIdRegex = BrowseIdPrefix + IdCharacters

let private browseIdPattern = Regex($@"\A{browseIdRegex}\z", RegexOptions.CultureInvariant)
let private listIdPattern = Regex($@"\A{ListIdPrefix}{IdCharacters}\z", RegexOptions.CultureInvariant)
let private browseUrlPattern = Regex($@"\Ahttps://{Regex.Escape Host}/{BrowseSegment}/{browseIdRegex}\z", RegexOptions.CultureInvariant)

/// The only stored form: https://music.youtube.com/browse/MPREb_..., no query, no fragment.
let isBrowseUrl (url: string) : bool = browseUrlPattern.IsMatch url

let browseUrl (browseId: string) : string = $"https://%s{Host}/%s{BrowseSegment}/%s{browseId}"

/// The album playlist page of a list id, without any tracking parameters.
let playlistUrl (listId: string) : string = $"https://%s{Host}/%s{PlaylistSegment}?%s{ListParameter}=%s{listId}"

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
    | true, uri when uri.Scheme = Uri.UriSchemeHttps && uri.Host = Host ->
        match uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) with
        | [| BrowseSegment; id |] when browseIdPattern.IsMatch id -> Browse (browseUrl id)
        | [| PlaylistSegment |] ->
            match queryValues ListParameter uri with
            | [ listId ] when listIdPattern.IsMatch listId -> AlbumPlaylist listId
            | _ -> Dropped UnsupportedForm
        | _ -> Dropped UnsupportedForm
    | _ -> Dropped UnsupportedForm
