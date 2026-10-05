module Core.Validation

open System
open KassettenWechsler.Linkfire

let isHttpUrl (url: string) : bool =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri -> uri.Scheme = "http" || uri.Scheme = "https"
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
            | Some u when not (isHttpUrl u) -> Some $"%s{label}: %s{name} is not an absolute http(s) URL"
            | _ -> None)
    let hasProviders = [ c.SpotifyUrl; c.AppleMusicUrl; c.AmazonMusicUrl; c.DeezerUrl ] |> List.exists Option.isSome
    let sourceErrors =
        match c.LinkfireUrl.IsSome, hasProviders with
        | true, true -> [ $"%s{label}: has both a Linkfire url and provider urls" ]
        | false, false -> [ $"%s{label}: has neither a Linkfire url nor provider urls" ]
        | _ -> []
    let shapeErrors =
        [ if c.Number <= 0 then $"%s{label}: number must be positive"
          if String.IsNullOrWhiteSpace c.Title then $"%s{label}: title is blank"
          if String.IsNullOrWhiteSpace c.Description then $"%s{label}: description is blank" ]
    shapeErrors @ urlErrors @ sourceErrors

/// Validates the freshly scraped set. An empty set is rejected: it would otherwise delete every stored record.
let candidates (entries: CandidateRecord list) : Result<CandidateRecord list, string list> =
    if entries.IsEmpty then
        Error [ "no candidates scraped: refusing an empty catalogue" ]
    else
        let duplicates =
            entries
            |> List.countBy _.Number
            |> List.filter (fun (_, count) -> count > 1)
            |> List.map (fun (number, _) -> $"duplicate number %i{number}")
        match (entries |> List.collect candidateErrors) @ duplicates with
        | [] -> Ok entries
        | errors -> Error errors
