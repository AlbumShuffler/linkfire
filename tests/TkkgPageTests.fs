module TkkgPageTests

open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Catalogue.TkkgCatalogue

let private parsePage = parsePage Set.empty

let private pageOf (entries: string list) =
    let body = String.concat "\n" entries
    $"""<html><body>
<!-- DO NOT REMOVE THIS COMMENT: LIST START -->
{body}
<!-- DO NOT REMOVE THIS COMMENT: LIST END -->
</body></html>"""

[<Fact>]
let ``page url uses the zero-based page query`` () =
    pageUrl 0 |> should equal "https://www.tkkg.de/produkte/hoerspiele?page=0"
    pageUrl 7 |> should equal "https://www.tkkg.de/produkte/hoerspiele?page=7"

[<Fact>]
let ``title and description are trimmed and html-decoded`` () =
    let entry = """<div id="detail5">  <h3>  Titel &amp; 5 </h3><h4>Folge 005</h4><h5>Inhalt</h5><p>  Text  </p><a href="https://open.spotify.com/album/x">x</a></div>"""

    let page = parsePage (pageOf [ entry ])

    page.Errors |> should be Empty
    let parsed = page.Entries.Head
    parsed.Number |> should equal 5
    parsed.Title |> should equal "Titel & 5"
    parsed.Description |> should equal "Text"

[<Fact>]
let ``an ampersand entity in a provider href is decoded`` () =
    let entry = """<div id="detail6"><h3>Titel 6</h3><h4>Folge 006</h4><h5>Inhalt</h5><p>Text</p><a href="https://open.spotify.com/album/x?si=1&amp;utm=2">x</a></div>"""

    let page = parsePage (pageOf [ entry ])

    page.Errors |> should be Empty
    page.Entries.Head.Links.SpotifyUrl |> should equal (Some "https://open.spotify.com/album/x?si=1&utm=2")

[<Fact>]
let ``an ampersand entity in the linkfire href is decoded`` () =
    let entry = """<div id="detail7"><h3>Titel 7</h3><h4>Folge 007</h4><h5>Inhalt</h5><p>Text</p><a href="https://linkfire.com/tkkg-7?a=1&amp;b=2"><span>Jetzt anhören</span></a></div>"""

    let page = parsePage (pageOf [ entry ])

    page.Errors |> should be Empty
    page.Entries.Head.LinkfireUrl |> should equal (Some "https://linkfire.com/tkkg-7?a=1&b=2")
