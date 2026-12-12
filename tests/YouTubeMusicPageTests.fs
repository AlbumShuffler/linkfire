module YouTubeMusicPageTests

open System
open System.IO
open FsUnit.Xunit
open Xunit
open Catalogue.YouTubeMusicPage

let private albumListId = "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE"

let private fixture () : string =
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "youtube", "yt_pl.html"))

let private canonical (listId: string) = $"""<link rel="canonical" href="https://music.youtube.com/playlist?list={listId}">"""

let private pageWith (listId: string) (body: string) = $"<html><head>{canonical listId}</head><body>{body}</body></html>"

[<Fact>]
let ``the saved album page yields the single browse id of the album`` () =
    Expect.equal (Ok "MPREb_la82gzBUhXv") (browseIdOf albumListId (fixture ()))

[<Fact>]
let ``the real page requested under an older list id is accepted as a re-listed album (ADR-72)`` () =
    browseIdOf "OLAK5uy_other" (fixture ()) |> should equal (browseIdOf albumListId (fixture ()))

[<Fact>]
let ``a page without any browse id is an error`` () =
    Expect.equal (Error "no browse ID on the page") (browseIdOf albumListId (pageWith albumListId "<p>no id here</p>"))

[<Fact>]
let ``two distinct browse ids are an error`` () =
    Expect.equal (Error "more than one browse ID on the page") (browseIdOf albumListId (pageWith albumListId "MPREb_aaa111 MPREb_bbb222"))

[<Fact>]
let ``the same browse id repeated is accepted`` () =
    Expect.equal (Ok "MPREb_aaa111") (browseIdOf albumListId (pageWith albumListId "MPREb_aaa111 MPREb_aaa111 \\\"browseId\\\":\\\"MPREb_aaa111\\\""))

[<Fact>]
let ``plain json and escaped json occurrences both count`` () =
    Expect.equal (Ok "MPREb_plain1") (browseIdOf albumListId (pageWith albumListId "{\"browseId\":\"MPREb_plain1\"}"))
    Expect.equal (Ok "MPREb_esc123") (browseIdOf albumListId (pageWith albumListId "\\x22browseId\\x22:\\x22MPREb_esc123\\x22"))

[<Fact>]
let ``a page without a canonical link is an error`` () =
    Expect.equal (Error "no canonical link on the page") (browseIdOf albumListId "<html><body>MPREb_aaa111</body></html>")

[<Fact>]
let ``a re-listed album whose canonical link names another album playlist yields its single browse ID`` () =
    Expect.equal (Ok "MPREb_aaa111") (browseIdOf albumListId (pageWith "OLAK5uy_relisted" "MPREb_aaa111"))

[<Fact>]
let ``a re-listed album with two browse IDs is still an error`` () =
    Expect.equal (Error "more than one browse ID on the page") (browseIdOf albumListId (pageWith "OLAK5uy_relisted" "MPREb_aaa111 MPREb_bbb222"))

[<Fact>]
let ``a canonical link that is not an album playlist is an error`` () =
    let html (href: string) = $"""<html><head><link rel="canonical" href="{href}"></head><body>MPREb_aaa111</body></html>"""
    for href in [ "https://music.youtube.com/playlist?list=PLsomething"
                  "https://music.youtube.com/playlist?list="
                  "https://music.youtube.com/"
                  "https://www.youtube.com/playlist?list=OLAK5uy_relisted"
                  "https://music.youtube.com/playlist?list=OLAK5uy_relisted&feature=share" ] do
        Expect.equal (Error "canonical link is not an album playlist") (browseIdOf albumListId (html href))

[<Fact>]
let ``two canonical links are an error`` () =
    let html = $"<html><head>{canonical albumListId}{canonical albumListId}</head><body>MPREb_aaa111</body></html>"
    Expect.equal (Error "more than one canonical link on the page") (browseIdOf albumListId html)

[<Fact>]
let ``a token that starts inside a longer identifier is not a browse id`` () =
    Expect.equal (Error "no browse ID on the page") (browseIdOf albumListId (pageWith albumListId "PLxMPREb_abc"))
    Expect.equal (Error "no browse ID on the page") (browseIdOf albumListId (pageWith albumListId "2MPREb_abc"))

[<Fact>]
let ``a token ends at the first non-identifier character`` () =
    Expect.equal (Ok "MPREb_ABC") (browseIdOf albumListId (pageWith albumListId "MPREb_ABC.def"))
    Expect.equal (Ok "MPREb_ABC") (browseIdOf albumListId (pageWith albumListId "\\x22MPREb_ABC\\x22"))

[<Fact>]
let ``a token delimited by double quotes is a browse id`` () =
    Expect.equal (Ok "MPREb_QTE123") (browseIdOf albumListId (pageWith albumListId "x=\"MPREb_QTE123\""))
    Expect.equal (Ok "MPREb_QTE123") (browseIdOf albumListId (pageWith albumListId "{\"v\":\"MPREb_QTE123\"}"))

[<Fact>]
let ``a non-ascii letter before the token makes it part of an identifier`` () =
    Expect.equal (Error "no browse ID on the page") (browseIdOf albumListId (pageWith albumListId "éMPREb_ABC"))
    Expect.equal (Error "no browse ID on the page") (browseIdOf albumListId (pageWith albumListId "\U0001D400MPREb_ABC"))

[<Fact>]
let ``a non-ascii letter after the token makes it part of an identifier`` () =
    Expect.equal (Error "no browse ID on the page") (browseIdOf albumListId (pageWith albumListId "MPREb_ABCé"))

[<Fact>]
let ``a long run of unclosed link tags is parsed quickly and still finds the token`` () =
    let page = canonical albumListId + String.replicate 300000 "<link " + "MPREb_ABC"
    let watch = Diagnostics.Stopwatch.StartNew()
    let result = browseIdOf albumListId page
    watch.Stop()
    Expect.equal (Ok "MPREb_ABC") result
    (watch.ElapsedMilliseconds < 2000L) |> should equal true
