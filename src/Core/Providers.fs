module Core.Providers

open System
open KassettenWechsler.Linkfire

[<RequireQualifiedAccess>]
type Provider =
    | Spotify
    | AppleMusic
    | AmazonMusic
    | Deezer
    | YouTubeMusic

/// Stored JSON keys of the provider slots. Literals, so RecordDto attributes can use them.
module Keys =
    [<Literal>]
    let SpotifyUrl = "spotify_url"

    [<Literal>]
    let AppleMusicUrl = "apple_music_url"

    [<Literal>]
    let AmazonMusicUrl = "amazon_music_url"

    [<Literal>]
    let DeezerUrl = "deezer_url"

    [<Literal>]
    let YoutubeMusicUrl = "youtube_music_url"

    [<Literal>]
    let YoutubeListId = "youtube_list_id"

/// The stored-form check on a slot's URL: an absolute https URL (ADR-41), or the YouTube Music browse form (ADR-51).
[<RequireQualifiedAccess>]
type UrlRule =
    | Https
    | YouTubeBrowse

/// One provider slot. Key is the stored key of the URL and its name in logs and messages. ExtraKeys are further stored
/// keys the slot owns, in output order. Keep copies the whole slot (a URL with its list id) from source into target.
[<NoEquality; NoComparison>]
type ProviderSpec = {
    Provider  : Provider
    Key       : string
    ExtraKeys : string list
    Hosts     : string list
    Rule      : UrlRule
    Url       : ProviderLinks -> string option
    Keep      : ProviderLinks -> ProviderLinks -> ProviderLinks
}

/// The provider table. Hosts are exact https hosts (ADR-31, ADR-44).
let spec (provider: Provider) : ProviderSpec =
    match provider with
    | Provider.Spotify ->
        { Provider = provider; Key = Keys.SpotifyUrl; ExtraKeys = []; Hosts = [ "open.spotify.com" ]; Rule = UrlRule.Https
          Url = _.SpotifyUrl; Keep = fun source target -> { target with SpotifyUrl = source.SpotifyUrl } }
    | Provider.AppleMusic ->
        { Provider = provider; Key = Keys.AppleMusicUrl; ExtraKeys = []; Hosts = [ "music.apple.com"; "geo.music.apple.com"; "geo.itunes.apple.com" ]
          Rule = UrlRule.Https; Url = _.AppleMusicUrl; Keep = fun source target -> { target with AppleMusicUrl = source.AppleMusicUrl } }
    | Provider.AmazonMusic ->
        { Provider = provider; Key = Keys.AmazonMusicUrl; ExtraKeys = []; Hosts = [ "music.amazon.com"; "music.amazon.de" ]; Rule = UrlRule.Https
          Url = _.AmazonMusicUrl; Keep = fun source target -> { target with AmazonMusicUrl = source.AmazonMusicUrl } }
    | Provider.Deezer ->
        { Provider = provider; Key = Keys.DeezerUrl; ExtraKeys = []; Hosts = [ "www.deezer.com" ]; Rule = UrlRule.Https
          Url = _.DeezerUrl; Keep = fun source target -> { target with DeezerUrl = source.DeezerUrl } }
    | Provider.YouTubeMusic ->
        { Provider = provider; Key = Keys.YoutubeMusicUrl; ExtraKeys = [ Keys.YoutubeListId ]; Hosts = [ Core.YouTubeMusic.Host ]
          Rule = UrlRule.YouTubeBrowse; Url = fun links -> links.YouTube |> Option.map _.Url
          Keep = fun source target -> { target with YouTube = source.YouTube } }

/// Every provider, in stored key order.
let all : ProviderSpec list =
    [ Provider.Spotify; Provider.AppleMusic; Provider.AmazonMusic; Provider.Deezer; Provider.YouTubeMusic ] |> List.map spec

let empty : ProviderLinks =
    { SpotifyUrl = None
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      YouTube = None }

let isEmpty (links: ProviderLinks) : bool = links = empty

let private providerByHost : Map<string, Provider> =
    all |> List.collect (fun s -> s.Hosts |> List.map (fun host -> host, s.Provider)) |> Map.ofList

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
        let candidates = urls |> List.filter (fun url -> providerOf url = Some Provider.YouTubeMusic)
        match List.tryFind isAlbumForm candidates with
        | Some album -> Some album
        | None -> List.tryHead candidates
    { ProviderLinks.SpotifyUrl = first Provider.Spotify
      ProviderLinks.AppleMusicUrl = first Provider.AppleMusic
      ProviderLinks.AmazonMusicUrl = first Provider.AmazonMusic
      ProviderLinks.DeezerUrl = first Provider.Deezer
      ProviderLinks.YouTube = youtube |> Option.map (fun url -> { YouTubeLink.Url = url; ListId = None }) }
