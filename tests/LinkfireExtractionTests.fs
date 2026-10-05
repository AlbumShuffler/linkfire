module LinkfireExtractionTests

open System
open System.IO
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Catalogue.LinkfireExtraction

let private fixture () : string =
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "linkfire", "tkkg_lnk.html"))

let private serviceItem (longdesc: string) =
    $"""<div class="music-service-list__content"><span data-test="music-service-item-button-label">Dienst</span><img longdesc="{longdesc}" src="logo.png"></div>"""

[<Fact>]
let ``saved Linkfire page renders ten services`` () =
    serviceCount (fixture ()) |> should equal 10

[<Fact>]
let ``saved Linkfire page yields one provider url per service, with entities decoded`` () =
    let urls = providerUrls (fixture ())

    urls |> should haveLength 10
    urls |> List.exists (fun (u: string) -> u.StartsWith("https://open.spotify.com/album/2o4MkaBd9xVDtUYIk9YKcq")) |> should equal true
    urls |> List.exists (fun (u: string) -> u.Contains("&utm_source=partner_linkfire")) |> should equal true

[<Fact>]
let ``saved Linkfire page classifies into the four providers`` () =
    let links = Core.Providers.classify (providerUrls (fixture ()))

    links.SpotifyUrl |> Option.map (fun (u: string) -> u.StartsWith("https://open.spotify.com/album/2o4MkaBd9xVDtUYIk9YKcq")) |> should equal (Some true)
    links.AppleMusicUrl |> Option.map (fun (u: string) -> u.StartsWith("https://music.apple.com/de/album/1880633189")) |> should equal (Some true)
    links.AmazonMusicUrl |> Option.map (fun (u: string) -> u.StartsWith("https://music.amazon.com/albums/B0GQH1N33Y")) |> should equal (Some true)
    links.DeezerUrl |> Option.map (fun (u: string) -> u.StartsWith("https://www.deezer.com/album/928600521")) |> should equal (Some true)

[<Fact>]
let ``page without service items has zero services and no urls`` () =
    let html = "<html><body><div>keine Dienste</div></body></html>"

    serviceCount html |> should equal 0
    providerUrls html |> should be Empty

[<Fact>]
let ``a provider lookalike host in a service item is not classified`` () =
    let html = "<html><body>" + serviceItem "https://open.spotify.com.evil.example/album/a1" + "</body></html>"

    providerUrls html |> should equal [ "https://open.spotify.com.evil.example/album/a1" ]
    Core.Providers.classify (providerUrls html) |> Core.Providers.isEmpty |> should equal true

[<Fact>]
let ``blank longdesc values are skipped`` () =
    let html = "<html><body>" + String.concat "" [ serviceItem ""; serviceItem "https://open.spotify.com/album/a1"; serviceItem "   " ] + "</body></html>"

    serviceCount html |> should equal 3
    providerUrls html |> should equal [ "https://open.spotify.com/album/a1" ]
