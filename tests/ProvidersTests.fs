module ProvidersTests

open FsUnit.Xunit
open Microsoft.FSharp.Reflection
open Xunit
open KassettenWechsler.Linkfire
open Core.Providers

let private links (spotify: string option) (apple: string option) (amazon: string option) (deezer: string option) : ProviderLinks =
    { ProviderLinks.SpotifyUrl = spotify
      ProviderLinks.AppleMusicUrl = apple
      ProviderLinks.AmazonMusicUrl = amazon
      ProviderLinks.DeezerUrl = deezer; ProviderLinks.YouTube = None }

[<Fact>]
let ``each provider is recognised by its exact host`` () =
    classify [ "https://open.spotify.com/album/s"; "https://music.apple.com/de/album/a"; "https://music.amazon.com/albums/m"; "https://www.deezer.com/album/d" ]
    |> should equal (links (Some "https://open.spotify.com/album/s") (Some "https://music.apple.com/de/album/a") (Some "https://music.amazon.com/albums/m") (Some "https://www.deezer.com/album/d"))

[<Fact>]
let ``alternative apple and amazon hosts are accepted`` () =
    classify [ "https://geo.music.apple.com/x"; "https://geo.itunes.apple.com/z"; "https://music.amazon.de/y" ]
    |> should equal (links None (Some "https://geo.music.apple.com/x") (Some "https://music.amazon.de/y") None)

[<Fact>]
let ``a host that merely starts with a provider host is not that provider`` () =
    classify [ "https://open.spotify.com.evil.example/x"; "https://music.apple.com.evil.example/y"; "https://www.deezer.com.evil.example/z" ]
    |> isEmpty
    |> should equal true

[<Fact>]
let ``a provider host used as a path or query of another host is not that provider`` () =
    classify [ "https://evil.example/open.spotify.com/album/s"; "https://evil.example/?u=https://www.deezer.com/album/d" ]
    |> isEmpty
    |> should equal true

[<Fact>]
let ``a non-https provider url is not classified`` () =
    classify [ "http://open.spotify.com/album/s" ] |> isEmpty |> should equal true

[<Fact>]
let ``napster and amazon.de shop links match no provider`` () =
    classify [ "https://www.napster.de/x"; "https://www.amazon.de/shop" ] |> isEmpty |> should equal true

[<Fact>]
let ``non-provider links do not hide a later provider link of the same provider`` () =
    classify [ "https://www.napster.de/x"; "https://open.spotify.com/album/s" ]
    |> should equal (links (Some "https://open.spotify.com/album/s") None None None)

[<Fact>]
let ``the first matching url wins per provider`` () =
    classify [ "https://open.spotify.com/album/first"; "https://open.spotify.com/album/second" ]
    |> should equal (links (Some "https://open.spotify.com/album/first") None None None)

[<Fact>]
let ``unknown hosts are not classified`` () =
    classify [ "https://tgrmd.de/product/play/1"; "https://www.bookbeat.com/x" ] |> isEmpty |> should equal true

[<Fact>]
let ``music.youtube.com links are classified in both browse and playlist form`` () =
    classify [ "https://music.youtube.com/browse/MPREb_abc" ] |> fun l -> l.YouTube |> Option.map _.Url |> should equal (Some "https://music.youtube.com/browse/MPREb_abc")
    classify [ "https://music.youtube.com/playlist?list=OLAK5uy_abc" ] |> fun l -> l.YouTube |> Option.map _.Url |> should equal (Some "https://music.youtube.com/playlist?list=OLAK5uy_abc")

[<Fact>]
let ``youtube lookalikes and non-https youtube urls are not classified`` () =
    classify [ "https://music.youtube.com.evil.net/browse/MPREb_abc"; "http://music.youtube.com/browse/MPREb_abc"; "https://www.youtube.com/browse/MPREb_abc" ]
    |> isEmpty
    |> should equal true

[<Fact>]
let ``an album link wins over a watch link listed before it`` () =
    let album = "https://music.youtube.com/playlist?list=OLAK5uy_abc"
    classify [ "https://music.youtube.com/watch?v=abc"; album ] |> fun l -> l.YouTube |> Option.map _.Url |> should equal (Some album)
    classify [ "https://music.youtube.com/watch?v=abc"; "https://music.youtube.com/browse/MPREb_abc" ] |> fun l -> l.YouTube |> Option.map _.Url |> should equal (Some "https://music.youtube.com/browse/MPREb_abc")

[<Fact>]
let ``without an album link the first youtube link is kept`` () =
    classify [ "https://music.youtube.com/watch?v=first"; "https://music.youtube.com/channel/UC1" ] |> fun l -> l.YouTube |> Option.map _.Url |> should equal (Some "https://music.youtube.com/watch?v=first")

// Guards for the single definition of the provider slots (provider_links_design.md §9).

/// Every slot set. Stops compiling when a field is added to ProviderLinks.
let private full : ProviderLinks =
    { SpotifyUrl = Some "https://open.spotify.com/album/s"
      AppleMusicUrl = Some "https://music.apple.com/de/album/a"
      AmazonMusicUrl = Some "https://music.amazon.com/albums/m"
      DeezerUrl = Some "https://www.deezer.com/album/d"
      YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_abc"; ListId = Some "OLAK5uy_abc" } }

let private keysReadingUrl (links: ProviderLinks) : string list =
    all |> List.filter (fun s -> (s.Url links).IsSome) |> List.map _.Key

[<Fact>]
let ``G2: every provider case has one table entry, in declaration order`` () =
    let cases =
        FSharpType.GetUnionCases typeof<Provider>
        |> Array.map (fun case -> FSharpValue.MakeUnion(case, [||]) :?> Provider)
        |> List.ofArray
    Expect.equal cases (all |> List.map _.Provider)

[<Fact>]
let ``G3: the table owns every slot and each entry reads and keeps only its own slot`` () =
    Expect.equal full (all |> List.fold (fun acc s -> s.Keep full acc) empty)
    for s in all do
        keysReadingUrl (s.Keep full empty) |> should equal [ s.Key ]

[<Fact>]
let ``G4: hosts are unique and each host classifies into its own slot`` () =
    let hosts = all |> List.collect _.Hosts
    hosts |> List.distinct |> should equal hosts
    for s in all do
        for host in s.Hosts do
            keysReadingUrl (classify [ $"https://%s{host}/x" ]) |> should equal [ s.Key ]
