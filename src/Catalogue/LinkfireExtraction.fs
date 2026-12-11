module Catalogue.LinkfireExtraction

open HtmlAgilityPack

let private serviceLabelTestId = "music-service-item-button-label"

/// The rendered service item. Adapters.LinkfireBrowser waits for it before reading the page.
let serviceSelector = $"span[data-test='%s{serviceLabelTestId}']"

let private serviceXPath = $"//span[@data-test='%s{serviceLabelTestId}']"
let private urlAttribute = "longdesc"
let private imageXPath = "./ancestor::div[contains(@class,'music-service-list__content')][1]//img"

let private serviceNodes (html: string) : HtmlNode list =
    let doc = HtmlDocument()
    doc.LoadHtml html
    doc.DocumentNode.SelectNodes serviceXPath
    |> Option.ofObj
    |> Option.map List.ofSeq
    |> Option.defaultValue []

/// Number of rendered service items. Zero means the page rendered no services.
let serviceCount (html: string) : int =
    serviceNodes html |> List.length

/// Provider URLs in page order, one per service item (the image's longdesc). Blank values are skipped.
let providerUrls (html: string) : string list =
    serviceNodes html
    |> List.choose (fun service ->
        match service.SelectSingleNode imageXPath with
        | null -> None
        | img ->
            img.GetAttributeValue(urlAttribute, null)
            |> Option.ofObj
            |> Option.map (fun raw -> HtmlEntity.DeEntitize(raw).Trim())
            |> Option.filter (fun url -> url <> ""))
