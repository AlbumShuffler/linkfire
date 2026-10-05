module CatalogueTests

open System.Threading.Tasks
open Xunit
open FsUnit.Xunit
open KassettenWechsler.Linkfire
open Catalogue.TkkgCatalogue

let private linkEntry (number: string) (linkfireHref: string) =
    $"""<div id="detail{number}"><h3>Titel {number}</h3><h4>Folge {number}: Test</h4><h5>Inhalt</h5><p>Beschreibung {number}</p><a href="{linkfireHref}"><span>Jetzt anhören</span></a></div>"""

let private directEntry (number: string) (links: string list) =
    let anchors = links |> List.map (fun l -> $"""<a href="{l}">Anbieter</a>""") |> String.concat ""
    $"""<div id="detail{number}"><h3>Titel {number}</h3><h4>Folge {number}: Test</h4><h5>Inhalt</h5><p>Beschreibung {number}</p>{anchors}</div>"""

let private pageOf (entries: string list) =
    $"""<html><body>
<!-- DO NOT REMOVE THIS COMMENT: LIST START -->
{String.concat "\n" entries}
<!-- DO NOT REMOVE THIS COMMENT: LIST END -->
</body></html>"""

let private emptyPage = pageOf []

let private expectOk (result: Result<'a, 'e>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwith $"expected Ok but got Error: %A{e}"

[<Fact>]
let ``entry with a Linkfire button keeps only the Linkfire url`` () =
    let page = parsePage (pageOf [ linkEntry "241" "https://linkfire.com/tkkg-241" ])

    page.Errors |> should be Empty
    page.Entries |> should equal [ { CandidateRecord.Number = 241
                                     CandidateRecord.Title = "Titel 241"
                                     CandidateRecord.Description = "Beschreibung 241"
                                     CandidateRecord.LinkfireUrl = Some "https://linkfire.com/tkkg-241"
                                     CandidateRecord.SpotifyUrl = None
                                     CandidateRecord.AppleMusicUrl = None
                                     CandidateRecord.AmazonMusicUrl = None
                                     CandidateRecord.DeezerUrl = None } ]

[<Fact>]
let ``entry without a Linkfire button classifies its direct provider links`` () =
    let links =
        [ "https://open.spotify.com/album/s1"
          "https://music.apple.com/de/album/a1"
          "https://www.deezer.com/album/d1"
          "https://music.amazon.com/albums/m1"
          "https://www.napster.de/x"
          "https://www.amazon.de/shop" ]
    let page = parsePage (pageOf [ directEntry "100" links ])

    page.Errors |> should be Empty
    let entry = page.Entries.Head
    entry.LinkfireUrl |> should equal None
    entry.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/s1")
    entry.AppleMusicUrl |> should equal (Some "https://music.apple.com/de/album/a1")
    entry.DeezerUrl |> should equal (Some "https://www.deezer.com/album/d1")
    entry.AmazonMusicUrl |> should equal (Some "https://music.amazon.com/albums/m1")

[<Fact>]
let ``entry without a Linkfire button does not inherit the Linkfire url of another entry`` () =
    let page =
        parsePage (pageOf [ linkEntry "241" "https://linkfire.com/tkkg-241"
                            directEntry "242" [ "https://open.spotify.com/album/s2" ] ])

    page.Errors |> should be Empty
    let direct = page.Entries |> List.find (fun e -> e.Number = 242)
    direct.LinkfireUrl |> should equal None
    direct.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/s2")

[<Fact>]
let ``entry without an episode number is reported as an error`` () =
    let entry = """<div id="detail1"><h3>Titel</h3><h4>ohne Nummer</h4><h5>Inhalt</h5><p>Text</p><a href="https://open.spotify.com/album/x">x</a></div>"""
    let page = parsePage (pageOf [ entry ])

    page.Entries |> should be Empty
    page.Errors |> should haveLength 1

[<Fact>]
let ``crawl stops at the first page without entries`` () =
    let fetch (index: int) =
        Task.FromResult(
            match index with
            | 0 -> Ok (pageOf [ linkEntry "241" "https://linkfire.com/tkkg-241" ])
            | _ -> Ok emptyPage)

    let entries = (crawl fetch).Result |> expectOk

    entries |> List.map _.Number |> should equal [ 241 ]

[<Fact>]
let ``crawl stops when the site repeats the entries of an earlier page`` () =
    let repeated = pageOf [ linkEntry "241" "https://linkfire.com/tkkg-241" ]
    let fetch (index: int) = Task.FromResult(Ok (if index <= 5 then repeated else emptyPage))

    let entries = (crawl fetch).Result |> expectOk

    entries |> List.map _.Number |> should equal [ 241 ]

[<Fact>]
let ``crawl fails when a page contains an invalid entry`` () =
    let broken = """<div id="detail1"><h3>Titel</h3><h5>Inhalt</h5><p>Text</p><a href="https://open.spotify.com/album/x">x</a></div>"""
    let fetch (index: int) = Task.FromResult(Ok (if index = 0 then pageOf [ broken ] else emptyPage))

    (crawl fetch).Result |> Result.isError |> should equal true

[<Fact>]
let ``crawl fails when a page cannot be downloaded`` () =
    let fetch (_: int) = Task.FromResult(Error "network down")

    (crawl fetch).Result |> Result.isError |> should equal true

[<Fact>]
let ``crawl fails when the same number appears on two pages`` () =
    let fetch (index: int) =
        Task.FromResult(
            match index with
            | 0 -> Ok (pageOf [ linkEntry "241" "https://linkfire.com/a" ])
            | 1 -> Ok (pageOf [ linkEntry "241" "https://linkfire.com/a"; linkEntry "242" "https://linkfire.com/b" ])
            | _ -> Ok emptyPage)

    (crawl fetch).Result |> Result.isError |> should equal true

[<Fact>]
let ``crawlObserved reports every attempted page in order, including the stop page`` () =
    let fetch (index: int) =
        Task.FromResult(
            match index with
            | 0 -> Ok (pageOf [ linkEntry "241" "https://linkfire.com/tkkg-241" ])
            | _ -> Ok emptyPage)
    let reports = ResizeArray<PageReport>()

    (crawlObserved reports.Add fetch).Result |> expectOk |> ignore

    reports |> List.ofSeq |> List.map (fun r -> r.Page, r.Entries, r.Errors) |> should equal [ 0, 1, 0; 1, 0, 0 ]
    reports.[0].Url |> should equal "https://www.tkkg.de/produkte/hoerspiele?page=0"

