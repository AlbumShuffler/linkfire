module Core.RecordCodec

open System
open System.Globalization
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Serialization
open KassettenWechsler.Linkfire

let private timestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'"

[<CLIMutable>]
type RecordDto = {
    [<JsonPropertyName "number">] Number: int
    [<JsonPropertyName "title">] Title: string
    [<JsonPropertyName "description">] Description: string
    [<JsonPropertyName "linkfire_url">] LinkfireUrl: string
    [<JsonPropertyName "spotify_url">] SpotifyUrl: string
    [<JsonPropertyName "apple_music_url">] AppleMusicUrl: string
    [<JsonPropertyName "amazon_music_url">] AmazonMusicUrl: string
    [<JsonPropertyName "deezer_url">] DeezerUrl: string
    [<JsonPropertyName "youtube_music_url">] YoutubeMusicUrl: string
    [<JsonPropertyName "youtube_list_id">] YoutubeListId: string
    [<JsonPropertyName "last_checked">] LastChecked: string
}

let private options =
    let o = JsonSerializerOptions(WriteIndented = true)
    o.Encoder <- JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    o

let private formatTimestamp (t: DateTimeOffset) : string =
    t.ToUniversalTime().ToString(timestampFormat, CultureInfo.InvariantCulture)

let private toDto (r: Record) : RecordDto =
    { Number = r.Number
      Title = r.Title
      Description = r.Description
      LinkfireUrl = Option.toObj r.LinkfireUrl
      SpotifyUrl = Option.toObj r.SpotifyUrl
      AppleMusicUrl = Option.toObj r.AppleMusicUrl
      AmazonMusicUrl = Option.toObj r.AmazonMusicUrl
      DeezerUrl = Option.toObj r.DeezerUrl
      YoutubeMusicUrl = Option.toObj r.YoutubeMusicUrl
      YoutubeListId = Option.toObj r.YoutubeListId
      LastChecked = r.LastChecked |> Option.map formatTimestamp |> Option.toObj }

let private parseTimestamp (text: string) : DateTimeOffset option =
    match DateTimeOffset.TryParseExact(text, timestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal) with
    | true, t -> Some t
    | _ -> None

let private optionalUrl (value: string) : string option = Option.ofObj value

let private recordErrors (index: int) (dto: RecordDto) : string list * Record option =
    let label = $"record %i{index}"
    let errors =
        [ if dto.Number <= 0 then $"%s{label}: number must be positive"
          if String.IsNullOrWhiteSpace dto.Title then $"%s{label}: title is blank"
          if String.IsNullOrWhiteSpace dto.Description then $"%s{label}: description is blank"
          for (name, url) in [ "linkfire_url", dto.LinkfireUrl; "spotify_url", dto.SpotifyUrl; "apple_music_url", dto.AppleMusicUrl; "amazon_music_url", dto.AmazonMusicUrl; "deezer_url", dto.DeezerUrl ] do
              if not (isNull url) && not (Core.Validation.isHttpsUrl url) then $"%s{label}: %s{name} is not an absolute https URL"
          if not (isNull dto.YoutubeMusicUrl) && not (Core.YouTubeMusic.isBrowseUrl dto.YoutubeMusicUrl) then $"%s{label}: youtube_music_url must be a browse URL https://music.youtube.com/browse/MPREb_..."
          if not (isNull dto.YoutubeListId) && not (Core.YouTubeMusic.isAlbumListId dto.YoutubeListId) then $"%s{label}: youtube_list_id must be an album list id OLAK5uy_..."
          if not (isNull dto.YoutubeListId) && isNull dto.YoutubeMusicUrl then $"%s{label}: youtube_list_id is set without youtube_music_url" ]
    let lastChecked = Option.ofObj dto.LastChecked |> Option.map parseTimestamp
    let timestampErrors =
        match lastChecked with
        | Some None -> [ $"%s{label}: last_checked is not a yyyy-MM-ddTHH:mm:ssZ timestamp" ]
        | Some (Some _) when isNull dto.LinkfireUrl -> [ $"%s{label}: last_checked is set on a direct-sourced record" ]
        | _ -> []
    match errors @ timestampErrors with
    | [] ->
        let record : Record =
            { Number = dto.Number
              Title = dto.Title
              Description = dto.Description
              LinkfireUrl = optionalUrl dto.LinkfireUrl
              SpotifyUrl = optionalUrl dto.SpotifyUrl
              AppleMusicUrl = optionalUrl dto.AppleMusicUrl
              AmazonMusicUrl = optionalUrl dto.AmazonMusicUrl
              DeezerUrl = optionalUrl dto.DeezerUrl
              YoutubeMusicUrl = optionalUrl dto.YoutubeMusicUrl
              YoutubeListId = Option.ofObj dto.YoutubeListId
              LastChecked = lastChecked |> Option.flatten }
        [], Some record
    | errors -> errors, None

let private requiredKeys =
    [ "number"; "title"; "description"; "linkfire_url"; "spotify_url"; "apple_music_url"; "amazon_music_url"; "deezer_url"; "youtube_music_url"; "youtube_list_id"; "last_checked" ]

/// A stored record must carry every key, nullable ones included as explicit null. Non-object elements are left to deserialisation.
let private missingKeys (index: int) (element: JsonElement) : string list =
    if element.ValueKind <> JsonValueKind.Object then []
    else
        requiredKeys
        |> List.filter (fun key -> not (fst (element.TryGetProperty key)))
        |> List.map (fun key -> $"record %i{index}: key '%s{key}' is missing")

let private parseDtos (text: string) : Result<RecordDto[], string list> =
    try
        use doc = JsonDocument.Parse text
        let root = doc.RootElement
        if root.ValueKind <> JsonValueKind.Array then Error [ "records file is not a JSON array" ]
        else
            match root.EnumerateArray() |> Seq.mapi missingKeys |> Seq.concat |> List.ofSeq with
            | [] -> Ok (JsonSerializer.Deserialize<RecordDto[]>(text, options))
            | errors -> Error errors
    with :? JsonException as ex -> Error [ $"records file is not valid JSON: %s{ex.Message}" ]

/// Parses the stored JSON array. Every record must have all keys, and is checked against the stored-record invariants.
let decode (text: string) : Result<Record list, string list> =
    match parseDtos text with
    | Error e -> Error e
    | Ok dtos ->
        let results =
            dtos
            |> Array.mapi (fun i dto ->
                if obj.ReferenceEquals(dto, null) then [ $"record %i{i}: is null" ], None
                else recordErrors i dto)
            |> Array.toList
        let records = results |> List.choose snd
        let errors = (results |> List.collect fst) @ (records |> List.countBy _.Number |> List.filter (fun (_, n) -> n > 1) |> List.map (fun (n, _) -> $"duplicate number %i{n}"))
        if errors.IsEmpty then Ok records else Error errors

/// Serialises the records in the given order: a JSON array, 2-space indent, all keys present, LF, trailing newline.
let encode (records: Record list) : string =
    let json = JsonSerializer.Serialize(records |> List.map toDto, options)
    json.Replace("\r\n", "\n") + "\n"
