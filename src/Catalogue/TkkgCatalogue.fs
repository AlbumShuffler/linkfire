module Catalogue.TkkgCatalogue

open System
open System.Net
open System.Text.RegularExpressions
open System.Threading.Tasks
open HtmlAgilityPack
open KassettenWechsler.Linkfire

let private startMarker = "<!-- DO NOT REMOVE THIS COMMENT: LIST START -->"
let private endMarker = "<!-- DO NOT REMOVE THIS COMMENT: LIST END -->"

let private linkfireButtonLabel = "Jetzt anhören"
let private linkfireButtonXPath = $".//span[normalize-space(.)='%s{linkfireButtonLabel}']"
let private entryXPath = "//div[starts-with(@id, 'detail')]"
let private titleXPath = ".//h3"
let private numberXPath = ".//h4"
let private descriptionXPath = ".//h5[normalize-space(text())='Inhalt']/following-sibling::p[1]"
let private anchorXPath = ".//a"
let private hrefAttribute = "href"
let private numberPattern = Regex(@"\b(\d{3})\b", RegexOptions.CultureInvariant)

/// tkkg.de numbers its catalogue pages from 1. page=0 serves the same list as page=1, so a crawl that started at 0
/// would take page 1 for a repeat and stop after the first page (ADR-64).
let firstPage = 1

let pageUrl (index: int) : string =
    $"https://www.tkkg.de/produkte/hoerspiele?page=%i{index}"

/// Why a catalogue entry is left out of the crawl. It is logged, never stored.
type EntrySkipReason =
    /// The title is on the blacklist because the site data for it is wrong (ADR-39).
    | Blacklisted
    /// The entry has no episode number, such as a seasonal special (ADR-63).
    | NoEpisodeNumber

let entrySkipReasonName (reason: EntrySkipReason) : string =
    match reason with
    | Blacklisted -> "blacklisted"
    | NoEpisodeNumber -> "no_episode_number"

type SkippedEntry = {
    Number: int option
    Title: string
    Reason: EntrySkipReason
}

type PageResult = {
    Entries: CandidateRecord list
    Skipped: SkippedEntry list
    Errors: string list
}

// Site data is wrong for these entries: each is a special listed under the number of a regular episode (ADR-39).
let private blacklistedTitles =
    set [ "Schatten aus der Unterwelt – das Live-Album"                // live recording, listed as 236
          "Die Weihnachtsgeiseln"                                      // Christmas special, listed as 239
          "Schreckliche Weihnacht überall (Adventskalender)"           // advent calendar, listed as 221
          "Das Geheimnis um TKKG (Neuaufnahme)"                        // re-recording, listed as 209
          "Adventskalender: Ein fast perfektes Weihnachtsmenü" ]       // advent calendar, listed as 208

let private extractContent (page: string) : Result<string, string> =
    let startIndex = page.IndexOf startMarker
    if startIndex = -1 then Error "start marker not found"
    else
        let afterStart = page.Substring(startIndex + startMarker.Length).Trim()
        let endIndex = afterStart.IndexOf endMarker
        if endIndex = -1 then Error "end marker not found"
        else Ok (afterStart.Substring(0, endIndex).Trim())

let private singleText (xpath: string) (node: HtmlNode) : Result<string option, string> =
    match node.SelectNodes xpath |> Option.ofObj with
    | None -> Ok None
    | Some nodes when nodes.Count = 0 -> Ok None
    | Some nodes when nodes.Count = 1 -> Ok (Some (WebUtility.HtmlDecode(nodes[0].InnerText).Trim()))
    | Some nodes -> Error $"expected one node for '%s{xpath}' but found %i{nodes.Count}"

let private required (name: string) (value: 'a option) : Result<'a, string> =
    match value with
    | Some v -> Ok v
    | None -> Error $"%s{name} is missing"

let private tryParseNumber (text: string) : int option =
    let m = numberPattern.Match text
    if m.Success then Some (int m.Groups[1].Value) else None

let private hrefsOf (node: HtmlNode) : string list =
    node.SelectNodes anchorXPath
    |> Option.ofObj
    |> Option.map (fun anchors -> anchors |> Seq.choose (fun a -> a.GetAttributeValue(hrefAttribute, null) |> Option.ofObj |> Option.map HtmlEntity.DeEntitize) |> List.ofSeq)
    |> Option.defaultValue []

let private linkfireUrlOf (title: string) (number: int) (node: HtmlNode) : Result<string option, string> =
    let button = node.SelectSingleNode linkfireButtonXPath
    if isNull button then Ok None
    else
        match button.ParentNode.GetAttributeValue(hrefAttribute, null) with
        | null -> Error $"'%s{linkfireButtonLabel}' button of '%s{title}' (%i{number}) has no link"
        | href -> Ok (Some (HtmlEntity.DeEntitize href))

let private parseEntry (node: HtmlNode) : Result<CandidateRecord, string> =
    singleText titleXPath node
    |> Result.bind (required "title")
    |> Result.bind (fun title ->
        singleText numberXPath node
        |> Result.bind (fun text -> text |> Option.bind tryParseNumber |> required $"episode number of '%s{title}'")
        |> Result.bind (fun number ->
            singleText descriptionXPath node
            |> Result.bind (required $"description of '%s{title}' (%i{number})")
            |> Result.bind (fun description ->
                linkfireUrlOf title number node
                |> Result.bind (fun linkfireUrl ->
                    let links = if linkfireUrl.IsSome then Core.Providers.classify [] else Core.Providers.classify (hrefsOf node)
                    if linkfireUrl.IsNone && Core.Providers.isEmpty links then
                        Error $"'%s{title}' (%i{number}) has neither a Linkfire link nor provider links"
                    else
                        Ok { CandidateRecord.Number = number
                             CandidateRecord.Title = title
                             CandidateRecord.Description = description
                             CandidateRecord.LinkfireUrl = linkfireUrl
                             CandidateRecord.Links = links }))))

/// An entry is skipped when its title is blacklisted, or when it has a title but no episode number. An entry
/// without a title, or with more than one number heading, is not skipped: parseEntry reports it as an error.
let private skippedOf (node: HtmlNode) : SkippedEntry option =
    match singleText titleXPath node with
    | Ok (Some title) when not (String.IsNullOrWhiteSpace title) ->
        let numberText = singleText numberXPath node
        let number = numberText |> Result.toOption |> Option.flatten |> Option.bind tryParseNumber
        if blacklistedTitles.Contains title then Some { Number = number; Title = title; Reason = Blacklisted }
        else
            match numberText with
            | Ok _ when number.IsNone -> Some { Number = None; Title = title; Reason = NoEpisodeNumber }
            | _ -> None
    | _ -> None

let parsePage (page: string) : PageResult =
    match extractContent page with
    | Error e -> { Entries = []; Skipped = []; Errors = [ e ] }
    | Ok content ->
        let doc = HtmlDocument()
        doc.LoadHtml content
        let nodes =
            doc.DocumentNode.SelectNodes entryXPath
            |> Option.ofObj
            |> Option.map List.ofSeq
            |> Option.defaultValue []
        let classified = nodes |> List.map (fun n -> n, skippedOf n)
        let results = classified |> List.filter (fun (_, skipped) -> skipped.IsNone) |> List.map (fst >> parseEntry)
        { Entries = results |> List.choose (function Ok e -> Some e | Error _ -> None)
          Skipped = classified |> List.choose snd
          Errors = results |> List.choose (function Error e -> Some e | Ok _ -> None) }

let private validate (entries: CandidateRecord list) (errors: string list) : Result<CandidateRecord list, string list> =
    match errors @ Core.Validation.duplicateNumberErrors (entries |> List.map _.Number) with
    | [] -> Ok entries
    | all -> Error all

/// One attempted catalogue page. A failed download is reported as one error and no entries.
/// ElapsedMs runs from the start of the page's fetch to the end of its parse.
type PageReport = { Page: int; Url: string; Entries: int; Errors: int; ElapsedMs: int; Skipped: SkippedEntry list }

let private pageError (index: int) (error: string) : string = $"page %i{index}: %s{error}"

/// Walks the catalogue pages in order from `firstPage`. Stops at the first page without entries or skipped entries, or at
/// a page whose entries and skipped entries were all seen already (the site repeating itself). Any fetch, parse or duplicate error fails the whole crawl.
/// `observe` is called once per attempted page, in order. `now` is the only time source.
let crawlObserved (now: unit -> DateTimeOffset) (observe: PageReport -> unit) (fetchPage: int -> Task<Result<string, string>>) : Task<Result<CandidateRecord list, string list>> =
    let elapsedSince (start: DateTimeOffset) = int (now () - start).TotalMilliseconds
    let rec step (index: int) (acc: CandidateRecord list) (skippedTitles: Set<string>) (errors: string list) =
        task {
            let started = now ()
            match! fetchPage index with
            | Error e ->
                observe { Page = index; Url = pageUrl index; Entries = 0; Errors = 1; ElapsedMs = elapsedSince started; Skipped = [] }
                return Error (errors @ [ pageError index e ])
            | Ok html ->
                let page = parsePage html
                observe { Page = index; Url = pageUrl index; Entries = page.Entries.Length; Errors = page.Errors.Length
                          ElapsedMs = elapsedSince started; Skipped = page.Skipped }
                let errors = errors @ (page.Errors |> List.map (pageError index))
                let seen = acc |> List.map _.Number |> Set.ofList
                let isEmpty = page.Entries.IsEmpty && page.Skipped.IsEmpty
                let isRepeat =
                    not isEmpty
                    && page.Entries |> List.forall (fun e -> seen.Contains e.Number)
                    && page.Skipped |> List.forall (fun s -> skippedTitles.Contains s.Title)
                if isEmpty || isRepeat then return validate acc errors
                else
                    let skippedTitles = page.Skipped |> List.fold (fun titles s -> Set.add s.Title titles) skippedTitles
                    return! step (index + 1) (acc @ page.Entries) skippedTitles errors
        }
    step firstPage [] Set.empty []

let crawl (fetchPage: int -> Task<Result<string, string>>) : Task<Result<CandidateRecord list, string list>> =
    crawlObserved (fun () -> DateTimeOffset.UnixEpoch) ignore fetchPage
