module Catalogue.TkkgCatalogue

open System
open System.Net
open System.Text.RegularExpressions
open System.Threading.Tasks
open HtmlAgilityPack
open KassettenWechsler.Linkfire

let private startMarker = "<!-- DO NOT REMOVE THIS COMMENT: LIST START -->"
let private endMarker = "<!-- DO NOT REMOVE THIS COMMENT: LIST END -->"

let private linkfireButtonXPath = ".//span[normalize-space(.)='Jetzt anhören']"

let pageUrl (index: int) : string =
    $"https://www.tkkg.de/produkte/hoerspiele?page=%i{index}"

type SkippedEntry = {
    Number: int option
    Title: string
}

type PageResult = {
    Entries: CandidateRecord list
    Skipped: SkippedEntry list
    Errors: string list
}

// Site data is wrong for these two entries (a live recording carrying episode 236, a Christmas special carrying 239).
let private blacklistedTitles = set [ "Schatten aus der Unterwelt – das Live-Album"; "Die Weihnachtsgeiseln" ]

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
    let m = Regex.Match(text, @"\b(\d{3})\b")
    if m.Success then Some (int m.Groups[1].Value) else None

let private hrefsOf (node: HtmlNode) : string list =
    node.SelectNodes ".//a"
    |> Option.ofObj
    |> Option.map (fun anchors -> anchors |> Seq.choose (fun a -> a.GetAttributeValue("href", null) |> Option.ofObj |> Option.map HtmlEntity.DeEntitize) |> List.ofSeq)
    |> Option.defaultValue []

let private linkfireUrlOf (title: string) (number: int) (node: HtmlNode) : Result<string option, string> =
    let button = node.SelectSingleNode linkfireButtonXPath
    if isNull button then Ok None
    else
        match button.ParentNode.GetAttributeValue("href", null) with
        | null -> Error $"'Jetzt anhören' button of '%s{title}' (%i{number}) has no link"
        | href -> Ok (Some (HtmlEntity.DeEntitize href))

let private parseEntry (node: HtmlNode) : Result<CandidateRecord, string> =
    singleText ".//h3" node
    |> Result.bind (required "title")
    |> Result.bind (fun title ->
        singleText ".//h4" node
        |> Result.bind (fun text -> text |> Option.bind tryParseNumber |> required $"episode number of '%s{title}'")
        |> Result.bind (fun number ->
            singleText ".//h5[normalize-space(text())='Inhalt']/following-sibling::p[1]" node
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
                             CandidateRecord.SpotifyUrl = links.SpotifyUrl
                             CandidateRecord.AppleMusicUrl = links.AppleMusicUrl
                             CandidateRecord.AmazonMusicUrl = links.AmazonMusicUrl
                             CandidateRecord.DeezerUrl = links.DeezerUrl
                             CandidateRecord.YoutubeMusicUrl = links.YoutubeMusicUrl
                             CandidateRecord.YoutubeListId = None }))))

let private skippedOf (node: HtmlNode) : SkippedEntry option =
    match singleText ".//h3" node with
    | Ok (Some title) when blacklistedTitles.Contains title ->
        let number = singleText ".//h4" node |> Result.toOption |> Option.flatten |> Option.bind tryParseNumber
        Some { Number = number; Title = title }
    | _ -> None

let parsePage (page: string) : PageResult =
    match extractContent page with
    | Error e -> { Entries = []; Skipped = []; Errors = [ e ] }
    | Ok content ->
        let doc = HtmlDocument()
        doc.LoadHtml content
        let nodes =
            doc.DocumentNode.SelectNodes "//div[starts-with(@id, 'detail')]"
            |> Option.ofObj
            |> Option.map List.ofSeq
            |> Option.defaultValue []
        let results = nodes |> List.filter (fun n -> (skippedOf n).IsNone) |> List.map parseEntry
        { Entries = results |> List.choose (function Ok e -> Some e | Error _ -> None)
          Skipped = nodes |> List.choose skippedOf
          Errors = results |> List.choose (function Error e -> Some e | Ok _ -> None) }

let private validate (entries: CandidateRecord list) (errors: string list) : Result<CandidateRecord list, string list> =
    let duplicates =
        entries
        |> List.countBy _.Number
        |> List.filter (fun (_, count) -> count > 1)
        |> List.map (fun (number, _) -> $"duplicate number %i{number}")
    match errors @ duplicates with
    | [] -> Ok entries
    | all -> Error all

/// One attempted catalogue page. A failed download is reported as one error and no entries.
type PageReport = { Page: int; Url: string; Entries: int; Errors: int; Skipped: SkippedEntry list }

/// Walks the catalogue pages in order. Stops at the first page without entries or skipped entries, or at a page whose
/// entries were all seen already (the site repeating itself). Any fetch, parse or duplicate error fails the whole crawl.
/// `observe` is called once per attempted page, in order.
let crawlObserved (observe: PageReport -> unit) (fetchPage: int -> Task<Result<string, string>>) : Task<Result<CandidateRecord list, string list>> =
    let rec step (index: int) (acc: CandidateRecord list) (errors: string list) =
        task {
            match! fetchPage index with
            | Error e ->
                observe { Page = index; Url = pageUrl index; Entries = 0; Errors = 1; Skipped = [] }
                return Error (errors @ [ $"page %i{index}: %s{e}" ])
            | Ok html ->
                let page = parsePage html
                observe { Page = index; Url = pageUrl index; Entries = page.Entries.Length; Errors = page.Errors.Length; Skipped = page.Skipped }
                let errors = errors @ (page.Errors |> List.map (fun e -> $"page %i{index}: %s{e}"))
                let seen = acc |> List.map _.Number |> Set.ofList
                let isRepeat = not page.Entries.IsEmpty && page.Entries |> List.forall (fun e -> seen.Contains e.Number)
                if (page.Entries.IsEmpty && page.Skipped.IsEmpty) || isRepeat then return validate acc errors
                else return! step (index + 1) (acc @ page.Entries) errors
        }
    step 0 [] []

let crawl (fetchPage: int -> Task<Result<string, string>>) : Task<Result<CandidateRecord list, string list>> =
    crawlObserved ignore fetchPage
