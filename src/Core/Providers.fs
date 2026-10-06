module Core.Providers

open System
open KassettenWechsler.Linkfire

[<RequireQualifiedAccess>]
type private Provider =
    | Spotify
    | AppleMusic
    | AmazonMusic
    | Deezer
    | YoutubeMusic

let private providerByHost : Map<string, Provider> =
    Map.ofList
        [ "open.spotify.com", Provider.Spotify
          "music.apple.com", Provider.AppleMusic
          "geo.music.apple.com", Provider.AppleMusic
          "geo.itunes.apple.com", Provider.AppleMusic
          "music.amazon.com", Provider.AmazonMusic
          "music.amazon.de", Provider.AmazonMusic
          "www.deezer.com", Provider.Deezer
          "music.youtube.com", Provider.YoutubeMusic ]

/// Exact host match on an https URL. Any other host, scheme or subdomain matches no provider.
let private providerOf (url: string) : Provider option =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri when uri.Scheme = Uri.UriSchemeHttps -> Map.tryFind uri.Host providerByHost
    | _ -> None

let private isAlbumForm (url: string) : bool =
    match Core.YouTubeMusic.normalise url with
    | Core.YouTubeMusic.Dropped _ -> false
    | _ -> true

/// Sorts URLs into provider slots. The first matching URL wins per provider; non-provider URLs are dropped.
/// For YouTube Music an album-form link (browse or album playlist) wins over other music.youtube.com links, so a
/// watch link listed first does not hide the album link.
let classify (urls: string list) : ProviderLinks =
    let first (provider: Provider) = urls |> List.tryFind (fun url -> providerOf url = Some provider)
    let youtube =
        let candidates = urls |> List.filter (fun url -> providerOf url = Some Provider.YoutubeMusic)
        match List.tryFind isAlbumForm candidates with
        | Some album -> Some album
        | None -> List.tryHead candidates
    { ProviderLinks.SpotifyUrl = first Provider.Spotify
      ProviderLinks.AppleMusicUrl = first Provider.AppleMusic
      ProviderLinks.AmazonMusicUrl = first Provider.AmazonMusic
      ProviderLinks.DeezerUrl = first Provider.Deezer
      ProviderLinks.YoutubeMusicUrl = youtube
      ProviderLinks.YoutubeListId = None }

let isEmpty (links: ProviderLinks) : bool =
    links.SpotifyUrl.IsNone && links.AppleMusicUrl.IsNone && links.AmazonMusicUrl.IsNone && links.DeezerUrl.IsNone && links.YoutubeMusicUrl.IsNone
