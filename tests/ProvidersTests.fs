module ProvidersTests

open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Core.Providers

let private links (spotify: string option) (apple: string option) (amazon: string option) (deezer: string option) : ProviderLinks =
    { ProviderLinks.SpotifyUrl = spotify
      ProviderLinks.AppleMusicUrl = apple
      ProviderLinks.AmazonMusicUrl = amazon
      ProviderLinks.DeezerUrl = deezer }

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
