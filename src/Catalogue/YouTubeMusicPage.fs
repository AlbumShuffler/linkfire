module Catalogue.YouTubeMusicPage

open System
open System.Text
open System.Text.RegularExpressions

let private linkTagPattern = Regex(@"<link\b[^<>]*>", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)
let private canonicalPattern = Regex(@"\brel\s*=\s*""canonical""", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)
let private hrefPattern = Regex(@"\bhref\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)
let private browseIdPattern = Regex(Core.YouTubeMusic.browseIdRegex, RegexOptions.CultureInvariant)

let private canonicalHrefs (html: string) : string list =
    linkTagPattern.Matches html
    |> Seq.map _.Value
    |> Seq.filter canonicalPattern.IsMatch
    |> Seq.map (fun tag -> hrefPattern.Match(tag).Groups[1].Value)
    |> List.ofSeq

let private isIdentifierRune (rune: Rune) : bool =
    Rune.IsLetter rune || Rune.IsDigit rune || rune.Value = int '_'

let private runeBefore (html: string) (index: int) : Rune option =
    if index >= 2 && Char.IsHighSurrogate html[index - 2] && Char.IsLowSurrogate html[index - 1] then Some (Rune(html[index - 2], html[index - 1]))
    elif index >= 1 then
        match Rune.TryCreate html[index - 1] with
        | true, rune -> Some rune
        | _ -> None
    else None

let private runeAt (html: string) (index: int) : Rune option =
    if index >= html.Length then None
    elif Char.IsSurrogatePair(html, index) then Some (Rune(html[index], html[index + 1]))
    else
        match Rune.TryCreate html[index] with
        | true, rune -> Some rune
        | _ -> None

/// A token is a whole identifier-free run: no letter, digit or underscore (Unicode-aware) on either side.
/// An escaped quote (\x22) before it is a boundary, as is any other non-identifier character such as '"'.
let private isWholeToken (html: string) (index: int) (length: int) : bool =
    let escapedQuote = index >= 4 && String.CompareOrdinal(html, index - 4, "\\x22", 0, 4) = 0
    let leftOk = escapedQuote || (match runeBefore html index with Some rune -> not (isIdentifierRune rune) | None -> true)
    let rightOk = match runeAt html (index + length) with Some rune -> not (isIdentifierRune rune) | None -> true
    leftOk && rightOk

/// True when href is the playlist URL of some album list id (OLAK5uy_...). YouTube serves a re-listed album under its
/// old list id but names the new one as canonical (ADR-72).
let private isAlbumPlaylistUrl (href: string) : bool =
    let prefix = Core.YouTubeMusic.playlistUrl ""
    href.StartsWith(prefix, StringComparison.Ordinal) && Core.YouTubeMusic.isAlbumListId (href.Substring prefix.Length)

/// Finds the browse ID of an album in a fetched playlist page. Pure: no HTTP, no exceptions.
/// Rule 1: exactly one canonical link, and its href is the playlist URL of albumListId or, for a re-listed album, of
/// another album list id (ADR-72).
/// Rule 2: exactly one distinct MPREb_ token in the raw HTML (plain or escaped JSON both match). Zero or several is an error.
/// Guarantee: the page names the requested album and carries one browse token. Rule 2 cannot tell the album's own token
/// from a single foreign one on the same page; the fixture's token sits in the album's own browseEndpoint, but nothing
/// structural proves that for every page.
let browseIdOf (albumListId: string) (html: string) : Result<string, string> =
    let expected = Core.YouTubeMusic.playlistUrl albumListId
    match canonicalHrefs html with
    | [ href ] when href = expected || isAlbumPlaylistUrl href ->
        let tokens =
            browseIdPattern.Matches html
            |> Seq.filter (fun m -> isWholeToken html m.Index m.Length)
            |> Seq.map _.Value
            |> Seq.distinct
            |> List.ofSeq
        match tokens with
        | [ token ] -> Ok token
        | [] -> Error "no browse ID on the page"
        | _ -> Error "more than one browse ID on the page"
    | [ _ ] -> Error "canonical link is not an album playlist"
    | [] -> Error "no canonical link on the page"
    | _ -> Error "more than one canonical link on the page"
