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
                                     CandidateRecord.DeezerUrl = None; CandidateRecord.YoutubeMusicUrl = None; CandidateRecord.YoutubeListId = None } ]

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
let ``an http provider link is not stored and an https link of the same entry is kept`` () =
    let page = parsePage (pageOf [ directEntry "242" [ "http://open.spotify.com/album/s2"; "https://music.apple.com/de/album/a2" ] ])

    page.Errors |> should be Empty
    let entry = page.Entries.Head
    entry.SpotifyUrl |> should equal None
    entry.AppleMusicUrl |> should equal (Some "https://music.apple.com/de/album/a2")

[<Fact>]
let ``an entry whose only provider link is http is an error`` () =
    let page = parsePage (pageOf [ directEntry "242" [ "http://open.spotify.com/album/s2" ] ])

    page.Entries |> should be Empty
    page.Errors |> should haveLength 1

[<Fact>]
let ``an http linkfire href is kept by the parser and rejected by candidate validation`` () =
    let page = parsePage (pageOf [ linkEntry "241" "http://linkfire.com/tkkg-241" ])

    page.Errors |> should be Empty
    page.Entries.Head.LinkfireUrl |> should equal (Some "http://linkfire.com/tkkg-241")
    match Core.Validation.candidates page.Entries with
    | Error errors -> errors.Head.Contains "linkfire_url is not an absolute https URL" |> should equal true
    | Ok _ -> failwith "expected validation to reject the http linkfire url"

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

let private titledEntry (number: string) (title: string) (href: string) =
    $"""<div id="detail{number}"><h3>{title}</h3><h4>Folge {number}: Test</h4><h5>Inhalt</h5><p>Beschreibung {number}</p><a href="{href}"><span>Jetzt anhören</span></a></div>"""

[<Fact>]
let ``blacklisted live album with trailing space is skipped and the regular episode 236 is kept`` () =
    let page =
        parsePage (pageOf [ titledEntry "236" "Schatten aus der Unterwelt – das Live-Album " "https://linkfire.com/live"
                            titledEntry "236" "Schatten aus der Unterwelt" "https://linkfire.com/regular" ])

    page.Errors |> should be Empty
    page.Entries |> List.map (fun e -> e.Number, e.Title) |> should equal [ 236, "Schatten aus der Unterwelt" ]
    page.Skipped |> should equal [ { Number = Some 236; Title = "Schatten aus der Unterwelt – das Live-Album" } ]

[<Fact>]
let ``blacklisted Weihnachtsgeiseln is skipped and Vollgas ins Verderben 239 passes the crawl without a duplicate error`` () =
    let page =
        pageOf [ titledEntry "239" "Die Weihnachtsgeiseln " "https://linkfire.com/xmas"
                 titledEntry "239" "Vollgas ins Verderben" "https://linkfire.com/vollgas" ]
    let fetch (index: int) = Task.FromResult(Ok (if index = 0 then page else emptyPage))

    let parsed = parsePage page
    parsed.Errors |> should be Empty
    parsed.Entries |> List.map (fun e -> e.Number, e.Title) |> should equal [ 239, "Vollgas ins Verderben" ]
    Expect.equal (Ok [ "Vollgas ins Verderben" ]) ((crawl fetch).Result |> Result.map (List.map (fun e -> e.Title)))

[<Fact>]
let ``blacklisted title is matched after trimming surrounding whitespace`` () =
    let page = parsePage (pageOf [ titledEntry "239" "  Die Weihnachtsgeiseln  " "https://linkfire.com/xmas" ])

    page.Entries |> should be Empty
    page.Skipped |> should equal [ { Number = Some 239; Title = "Die Weihnachtsgeiseln" } ]

[<Fact>]
let ``title that merely contains a blacklisted title is not skipped`` () =
    let page = parsePage (pageOf [ titledEntry "240" "Weihnachtsgeiseln 2" "https://linkfire.com/x2" ])

    page.Skipped |> should be Empty
    page.Entries |> List.map _.Number |> should equal [ 240 ]

[<Fact>]
let ``blacklist matching is case-sensitive`` () =
    let page = parsePage (pageOf [ titledEntry "240" "die weihnachtsgeiseln" "https://linkfire.com/x3" ])

    page.Skipped |> should be Empty
    page.Entries |> List.map _.Number |> should equal [ 240 ]

[<Fact>]
let ``blacklisted entry with an unparseable number is skipped without an error`` () =
    let entry = """<div id="detail9"><h3>Die Weihnachtsgeiseln </h3><h4>ohne Nummer</h4><h5>Inhalt</h5><p>Text</p></div>"""

    let page = parsePage (pageOf [ entry ])

    page.Errors |> should be Empty
    page.Entries |> should be Empty
    page.Skipped |> should equal [ { Number = None; Title = "Die Weihnachtsgeiseln" } ]

[<Fact>]
let ``crawl continues past a page whose only entries are skipped`` () =
    let fetch (index: int) =
        Task.FromResult(
            match index with
            | 0 -> Ok (pageOf [ titledEntry "239" "Die Weihnachtsgeiseln" "https://linkfire.com/xmas" ])
            | 1 -> Ok (pageOf [ linkEntry "241" "https://linkfire.com/tkkg-241" ])
            | _ -> Ok emptyPage)

    Expect.equal (Ok [ 241 ]) ((crawl fetch).Result |> Result.map (List.map _.Number))


[<Fact>]
let ``a youtube music link of a direct entry is kept as the raw candidate url`` () =
    let page = parsePage (pageOf [ directEntry "241" [ "https://music.youtube.com/playlist?list=OLAK5uy_abc" ] ])
    page.Entries.Head.YoutubeMusicUrl |> should equal (Some "https://music.youtube.com/playlist?list=OLAK5uy_abc")
