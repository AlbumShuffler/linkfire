module Core.RecordCodec

open System
open System.Globalization
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Serialization
open KassettenWechsler.Linkfire

/// UTC to the second.
let timestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'"

/// timestampFormat as people write it, for error messages.
let private timestampFormatText = timestampFormat.Replace("'", "")

[<CLIMutable>]
type RecordDto = {
    [<JsonPropertyName(RecordKeys.Number)>] Number: int
    [<JsonPropertyName(RecordKeys.Title)>] Title: string
    [<JsonPropertyName(RecordKeys.Description)>] Description: string
    [<JsonPropertyName(RecordKeys.LinkfireUrl)>] LinkfireUrl: string
    [<JsonPropertyName(Providers.Keys.SpotifyUrl)>] SpotifyUrl: string
    [<JsonPropertyName(Providers.Keys.AppleMusicUrl)>] AppleMusicUrl: string
    [<JsonPropertyName(Providers.Keys.AmazonMusicUrl)>] AmazonMusicUrl: string
    [<JsonPropertyName(Providers.Keys.DeezerUrl)>] DeezerUrl: string
    [<JsonPropertyName(Providers.Keys.YoutubeMusicUrl)>] YoutubeMusicUrl: string
    [<JsonPropertyName(Providers.Keys.YoutubeListId)>] YoutubeListId: string
    [<JsonPropertyName(RecordKeys.LastChecked)>] LastChecked: string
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
      SpotifyUrl = Option.toObj r.Links.SpotifyUrl
      AppleMusicUrl = Option.toObj r.Links.AppleMusicUrl
      AmazonMusicUrl = Option.toObj r.Links.AmazonMusicUrl
      DeezerUrl = Option.toObj r.Links.DeezerUrl
      YoutubeMusicUrl = r.Links.YouTube |> Option.map _.Url |> Option.toObj
      YoutubeListId = r.Links.YouTube |> Option.bind _.ListId |> Option.toObj
      LastChecked = r.LastChecked |> Option.map formatTimestamp |> Option.toObj }

let private parseTimestamp (text: string) : DateTimeOffset option =
    match DateTimeOffset.TryParseExact(text, timestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal) with
    | true, t -> Some t
    | _ -> None

let private optionalUrl (value: string) : string option = Option.ofObj value

/// Total over any DTO: a list id without a URL is dropped here and reported by recordErrors.
let private linksOfDto (dto: RecordDto) : ProviderLinks =
    { SpotifyUrl = optionalUrl dto.SpotifyUrl
      AppleMusicUrl = optionalUrl dto.AppleMusicUrl
      AmazonMusicUrl = optionalUrl dto.AmazonMusicUrl
      DeezerUrl = optionalUrl dto.DeezerUrl
      YouTube = optionalUrl dto.YoutubeMusicUrl |> Option.map (fun url -> { Url = url; ListId = Option.ofObj dto.YoutubeListId }) }

let private recordErrors (index: int) (dto: RecordDto) : string list * Record option =
    let label = $"record %i{index}"
    let links = linksOfDto dto
    // The only check for a list id without a URL: the model cannot hold one, only the flat JSON can.
    let orphanErrors =
        if not (isNull dto.YoutubeListId) && isNull dto.YoutubeMusicUrl then
            Core.Validation.listIdErrors label (Some dto.YoutubeListId)
            @ [ $"%s{label}: %s{Providers.Keys.YoutubeListId} is set without %s{Providers.Keys.YoutubeMusicUrl}" ]
        else []
    let errors =
        Core.Validation.shapeErrors label dto.Number dto.Title dto.Description
        @ Core.Validation.httpsUrlErrors label RecordKeys.LinkfireUrl (optionalUrl dto.LinkfireUrl)
        @ Core.Validation.linkErrors label links
        @ orphanErrors
    let lastChecked = Option.ofObj dto.LastChecked |> Option.map parseTimestamp
    let timestampErrors =
        match lastChecked with
        | Some None -> [ $"%s{label}: %s{RecordKeys.LastChecked} is not a %s{timestampFormatText} timestamp" ]
        | Some (Some _) when isNull dto.LinkfireUrl -> [ $"%s{label}: %s{RecordKeys.LastChecked} is set on a direct-sourced record" ]
        | _ -> []
    match errors @ timestampErrors with
    | [] ->
        let record : Record =
            { Number = dto.Number
              Title = dto.Title
              Description = dto.Description
              LinkfireUrl = optionalUrl dto.LinkfireUrl
              Links = links
              LastChecked = lastChecked |> Option.flatten }
        [], Some record
    | errors -> errors, None

/// Every key of a stored record, in output order. RecordDto declares the same keys in the same order (guard test G1).
let storedKeys : string list =
    [ RecordKeys.Number; RecordKeys.Title; RecordKeys.Description; RecordKeys.LinkfireUrl ]
    @ (Providers.all |> List.collect (fun s -> s.Key :: s.ExtraKeys))
    @ [ RecordKeys.LastChecked ]

/// A stored record must carry every key, nullable ones included as explicit null. Non-object elements are left to deserialisation.
let private missingKeys (index: int) (element: JsonElement) : string list =
    if element.ValueKind <> JsonValueKind.Object then []
    else
        storedKeys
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
        let errors = (results |> List.collect fst) @ Core.Validation.duplicateNumberErrors (records |> List.map _.Number)
        if errors.IsEmpty then Ok records else Error errors

/// Serialises the records in the given order: a JSON array, 2-space indent, all keys present, LF, trailing newline.
let encode (records: Record list) : string =
    let json = JsonSerializer.Serialize(records |> List.map toDto, options)
    json.Replace("\r\n", "\n") + "\n"
