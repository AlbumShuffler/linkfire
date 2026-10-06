module Core.Validation

open System
open KassettenWechsler.Linkfire

let isHttpsUrl (url: string) : bool =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.Scheme = Uri.UriSchemeHttps
    | _ -> false

let private candidateErrors (c: CandidateRecord) : string list =
    let label = $"candidate %i{c.Number}"
    let urls =
        [ "linkfire_url", c.LinkfireUrl
          "spotify_url", c.SpotifyUrl
          "apple_music_url", c.AppleMusicUrl
          "amazon_music_url", c.AmazonMusicUrl
          "deezer_url", c.DeezerUrl ]
    let urlErrors =
        urls
        |> List.choose (fun (name, url) ->
            match url with
            | Some u when not (isHttpsUrl u) -> Some $"%s{label}: %s{name} is not an absolute https URL"
            | _ -> None)
    let youtubeErrors =
        match c.YoutubeMusicUrl with
        | Some u when not (Core.YouTubeMusic.isBrowseUrl u) -> [ $"%s{label}: youtube_music_url must be a browse URL https://music.youtube.com/browse/MPREb_..." ]
        | _ -> []
    let listIdErrors =
        match c.YoutubeListId with
        | Some id when not (Core.YouTubeMusic.isAlbumListId id) -> [ $"%s{label}: youtube_list_id must be an album list id OLAK5uy_..." ]
        | Some _ when c.YoutubeMusicUrl.IsNone -> [ $"%s{label}: youtube_list_id is set without youtube_music_url" ]
        | _ -> []
    let hasProviders = [ c.SpotifyUrl; c.AppleMusicUrl; c.AmazonMusicUrl; c.DeezerUrl; c.YoutubeMusicUrl ] |> List.exists Option.isSome
    let sourceErrors =
        match c.LinkfireUrl.IsSome, hasProviders with
        | true, true -> [ $"%s{label}: has both a Linkfire url and provider urls" ]
        | false, false -> [ $"%s{label}: has neither a Linkfire url nor provider urls" ]
        | _ -> []
    let shapeErrors =
        [ if c.Number <= 0 then $"%s{label}: number must be positive"
          if String.IsNullOrWhiteSpace c.Title then $"%s{label}: title is blank"
          if String.IsNullOrWhiteSpace c.Description then $"%s{label}: description is blank" ]
    shapeErrors @ urlErrors @ youtubeErrors @ listIdErrors @ sourceErrors

let emptyCatalogueMessage = "no candidates scraped: refusing an empty catalogue"

/// Validates the freshly scraped set. An empty set is rejected: it would otherwise delete every stored record.
let candidates (entries: CandidateRecord list) : Result<CandidateRecord list, string list> =
    if entries.IsEmpty then
        Error [ emptyCatalogueMessage ]
    else
        let duplicates =
            entries
            |> List.countBy _.Number
            |> List.filter (fun (_, count) -> count > 1)
            |> List.map (fun (number, _) -> $"duplicate number %i{number}")
        match (entries |> List.collect candidateErrors) @ duplicates with
        | [] -> Ok entries
        | errors -> Error errors
