module Core.Resolution

open System
open KassettenWechsler.Linkfire

type ResolveKind =
    | Resolved
    | Retained of keptFields: string list

/// Linkfire-sourced records in resolution order: never resolved first, then oldest, ties by Number.
let queue (records: Record list) : (Record * string) list =
    records
    |> List.choose (fun r -> r.LinkfireUrl |> Option.map (fun url -> r, url))
    |> List.sortBy (fun (r, _) -> r.LastChecked, r.Number)

let presentFields (links: ProviderLinks) : string list =
    [ if links.SpotifyUrl.IsSome then "spotify_url"
      if links.AppleMusicUrl.IsSome then "apple_music_url"
      if links.AmazonMusicUrl.IsSome then "amazon_music_url"
      if links.DeezerUrl.IsSome then "deezer_url"
      if links.YoutubeMusicUrl.IsSome then "youtube_music_url" ]

let private keepIfMissing (name: string) (extracted: string option) (existing: string option) : string option * string list =
    match extracted, existing with
    | None, Some old -> Some old, [ name ]
    | _ -> extracted, []

/// Null-preservation: a field that extracted as None keeps its existing non-null value.
/// Any kept field makes the result Retained; the record is resolved either way and gets LastChecked = now.
let applyResolved (now: DateTimeOffset) (record: Record) (links: ProviderLinks) : Record * ResolveKind =
    let spotify, k1 = keepIfMissing "spotify_url" links.SpotifyUrl record.SpotifyUrl
    let apple, k2 = keepIfMissing "apple_music_url" links.AppleMusicUrl record.AppleMusicUrl
    let amazon, k3 = keepIfMissing "amazon_music_url" links.AmazonMusicUrl record.AmazonMusicUrl
    let deezer, k4 = keepIfMissing "deezer_url" links.DeezerUrl record.DeezerUrl
    let youtube, k5 = keepIfMissing "youtube_music_url" links.YoutubeMusicUrl record.YoutubeMusicUrl
    // The list id belongs to the URL: a kept URL keeps the list id it was derived from.
    let youtubeListId = match links.YoutubeMusicUrl with Some _ -> links.YoutubeListId | None -> record.YoutubeListId
    let updated =
        { record with
            SpotifyUrl = spotify
            AppleMusicUrl = apple
            AmazonMusicUrl = amazon
            DeezerUrl = deezer
            YoutubeMusicUrl = youtube
            YoutubeListId = youtubeListId
            LastChecked = Some now }
    let kept = k1 @ k2 @ k3 @ k4 @ k5
    updated, (if kept.IsEmpty then Resolved else Retained kept)

/// Replaces the resolved records in place; every other record keeps its position and exact values.
let merge (original: Record list) (resolved: Record list) : Record list =
    let byNumber = resolved |> List.map (fun r -> r.Number, r) |> Map.ofList
    original |> List.map (fun r -> defaultArg (Map.tryFind r.Number byNumber) r)
