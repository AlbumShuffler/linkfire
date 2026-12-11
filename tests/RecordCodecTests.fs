module RecordCodecTests

open System
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Core.RecordCodec

let private stamp = DateTimeOffset(2026, 8, 1, 10, 15, 30, TimeSpan.Zero)

let private linkRecord : Record =
    { Number = 241
      Title = "TKKG Folge 241"
      Description = "Das Rätsel der Gruselvilla"
      LinkfireUrl = Some "https://linkfire.com/tkkg-241"
      Links = { SpotifyUrl = Some "https://open.spotify.com/album/s"; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = Some stamp }

let private directRecord : Record =
    { Number = 100
      Title = "Direkt"
      Description = "Text"
      LinkfireUrl = None
      Links = { SpotifyUrl = None; AppleMusicUrl = Some "https://music.apple.com/de/album/a"; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = None }

let private storedJson (number: int) (extra: string) : string =
    $"""[{{"number": {number}, "title": "T", "description": "D", "linkfire_url": null, "spotify_url": null, "apple_music_url": null, "amazon_music_url": null, "deezer_url": null, "youtube_music_url": null, "youtube_list_id": null, "last_checked": null{extra}}}]"""

let private errorsOf (result: Result<Record list, string list>) : string list =
    match result with
    | Error errors -> errors
    | Ok _ -> []

[<Fact>]
let ``encode then decode returns the same records`` () =
    Expect.equal (Ok [ linkRecord; directRecord ]) (decode (encode [ linkRecord; directRecord ]))

[<Fact>]
let ``a record with youtube_music_url and youtube_list_id round-trips`` () =
    let withYoutube = { linkRecord with Links.YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_la82gzBUhXv"; ListId = Some "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE" } }
    Expect.equal (Ok [ withYoutube ]) (decode (encode [ withYoutube ]))

[<Fact>]
let ``keys are snake_case and every key is written, nulls included`` () =
    let text = encode [ directRecord ]

    text.Contains("\"linkfire_url\": null") |> should equal true
    text.Contains("\"apple_music_url\": \"https://music.apple.com/de/album/a\"") |> should equal true
    text.Contains("\"amazon_music_url\": null") |> should equal true
    text.Contains("\"last_checked\": null") |> should equal true

[<Fact>]
let ``timestamps are written as utc yyyy-MM-ddTHH:mm:ssZ`` () =
    encode [ linkRecord ] |> fun text -> text.Contains("\"last_checked\": \"2026-08-01T10:15:30Z\"") |> should equal true

[<Fact>]
let ``output is indented by two spaces, uses LF and ends with a newline`` () =
    let text = encode [ directRecord ]

    text.StartsWith("[\n  {\n    \"number\": 100,\n") |> should equal true
    text.EndsWith("\n  }\n]\n") |> should equal true
    text.Contains("\r") |> should equal false

[<Fact>]
let ``non-ascii text is written as is`` () =
    (encode [ linkRecord ]).Contains("Das Rätsel der Gruselvilla") |> should equal true

[<Fact>]
let ``the example record from the specification decodes`` () =
    let json =
        """[{"number": 241, "title": "TKKG Folge 241", "description": "...", "linkfire_url": "https://linkfire.com/some-artist", "spotify_url": "https://open.spotify.com/artist/x", "apple_music_url": null, "amazon_music_url": null, "deezer_url": null, "youtube_music_url": null, "youtube_list_id": null, "last_checked": "2026-08-01T10:15:30Z"}]"""

    Expect.equal (Ok [ { linkRecord with Description = "..."; LinkfireUrl = Some "https://linkfire.com/some-artist"; Links.SpotifyUrl = Some "https://open.spotify.com/artist/x" } ]) (decode json)

[<Fact>]
let ``duplicate numbers are rejected`` () =
    decode (encode [ linkRecord; { linkRecord with Title = "anders" } ]) |> errorsOf |> should equal [ "duplicate number 241" ]

[<Fact>]
let ``a top-level object instead of an array is rejected`` () =
    decode "{}" |> errorsOf |> should haveLength 1

[<Fact>]
let ``invalid json is rejected`` () =
    decode "[" |> errorsOf |> should haveLength 1

[<Fact>]
let ``a bad url is rejected`` () =
    decode (storedJson 1 "" |> fun s -> s.Replace("\"spotify_url\": null", "\"spotify_url\": \"not a url\"")) |> errorsOf |> should haveLength 1

[<Fact>]
let ``an http url is rejected in every stored url field and the error names the field`` () =
    for field in [ "linkfire_url"; "spotify_url"; "apple_music_url"; "amazon_music_url"; "deezer_url" ] do
        let json = storedJson 1 "" |> fun s -> s.Replace($"\"%s{field}\": null", $"\"%s{field}\": \"http://example.com/x\"")
        let errors = decode json |> errorsOf
        errors |> should haveLength 1
        errors.Head.Contains $"record 0: %s{field} is not an absolute https URL" |> should equal true

[<Fact>]
let ``https urls are accepted in every stored url field`` () =
    let httpsUrls =
        [ "linkfire_url", "https://linkfire.com/x"
          "spotify_url", "https://open.spotify.com/a"
          "apple_music_url", "https://music.apple.com/a"
          "amazon_music_url", "https://music.amazon.com/a"
          "deezer_url", "https://www.deezer.com/a" ]
    let json =
        httpsUrls
        |> List.fold (fun (s: string) (field, url) -> s.Replace($"\"%s{field}\": null", $"\"%s{field}\": \"%s{url}\"")) (storedJson 1 "")
    decode json |> Result.isOk |> should equal true

[<Fact>]
let ``last_checked on a direct record is rejected`` () =
    decode (storedJson 1 "" |> fun s -> s.Replace("\"last_checked\": null", "\"last_checked\": \"2026-08-01T10:15:30Z\"")) |> errorsOf |> should haveLength 1

[<Fact>]
let ``a malformed last_checked timestamp is rejected`` () =
    let json = storedJson 1 "" |> fun s -> s.Replace("\"linkfire_url\": null", "\"linkfire_url\": \"https://linkfire.com/x\"").Replace("\"last_checked\": null", "\"last_checked\": \"2026-08-01 10:15:30\"")
    decode json |> errorsOf |> should haveLength 1

[<Fact>]
let ``a record with a non-positive number is rejected`` () =
    decode (storedJson 0 "") |> errorsOf |> should haveLength 1

/// The schema oracle: every stored key in output order, as new_spec.md §2 lists them. Update it with the spec.
let private fullFields : (string * string) list =
    [ "number", "1"
      "title", "\"T\""
      "description", "\"D\""
      "linkfire_url", "null"
      "spotify_url", "null"
      "apple_music_url", "null"
      "amazon_music_url", "null"
      "deezer_url", "null"
      "youtube_music_url", "null"
      "youtube_list_id", "null"
      "last_checked", "null" ]

let private recordArray (fields: (string * string) list) : string =
    let body = fields |> List.map (fun (key, value) -> $"\"%s{key}\": %s{value}") |> String.concat ", "
    $"[{{{body}}}]"

[<Fact>]
let ``explicit nulls decode to absent optional fields`` () =
    let expected : Record =
        { Number = 1
          Title = "T"
          Description = "D"
          LinkfireUrl = None
          Links = { SpotifyUrl = None; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
          LastChecked = None }

    Expect.equal (Ok [ expected ]) (decode (recordArray fullFields))

[<Fact>]
let ``a missing key is malformed, whichever key it is`` () =
    for (key, _) in fullFields do
        let json = recordArray (fullFields |> List.filter (fun (k, _) -> k <> key))
        Expect.equal (Error [ $"record 0: key '%s{key}' is missing" ]) (decode json)

[<Fact>]
let ``a null title or description is rejected`` () =
    for key in [ "title"; "description" ] do
        let json = recordArray (fullFields |> List.map (fun (k, v) -> if k = key then (k, "null") else (k, v)))
        decode json |> errorsOf |> should haveLength 1

[<Fact>]
let ``an empty array decodes to no records`` () =
    Expect.equal (Ok []) (decode "[]")

[<Fact>]
let ``youtube_music_url accepts the canonical browse form and is written after deezer_url`` () =
    let browse = "https://music.youtube.com/browse/MPREb_la82gzBUhXv"
    let json = storedJson 1 "" |> fun s -> s.Replace("\"youtube_music_url\": null", $"\"youtube_music_url\": \"%s{browse}\"")
    match decode json with
    | Ok [ record ] -> record.Links.YouTube |> Option.map _.Url |> should equal (Some browse)
    | other -> failwith $"expected one record, got %A{other}"
    let text = encode [ { linkRecord with Links.YouTube = Some { Url = browse; ListId = None } } ]
    (text.IndexOf "deezer_url" < text.IndexOf "youtube_music_url" && text.IndexOf "youtube_music_url" < text.IndexOf "last_checked") |> should equal true

[<Fact>]
let ``youtube_music_url must be the canonical browse form`` () =
    for value in [ "https://music.youtube.com/playlist?list=OLAK5uy_abc"; "http://music.youtube.com/browse/MPREb_abc"; "https://music.youtube.com/browse/PLabc"; "https://music.youtube.com/browse/MPREb_abc?si=1"; "https://www.youtube.com/browse/MPREb_abc" ] do
        let json = storedJson 1 "" |> fun s -> s.Replace("\"youtube_music_url\": null", $"\"youtube_music_url\": \"%s{value}\"")
        let errors = decode json |> errorsOf
        errors |> should equal [ "record 0: youtube_music_url must be a browse URL https://music.youtube.com/browse/MPREb_..." ]

[<Fact>]
let ``youtube_list_id must be an album list id and needs a youtube_music_url`` () =
    let browse = "https://music.youtube.com/browse/MPREb_la82gzBUhXv"
    let withFields (url: string) (listId: string) =
        storedJson 1 "" |> fun s -> s.Replace("\"youtube_music_url\": null", $"\"youtube_music_url\": %s{url}").Replace("\"youtube_list_id\": null", $"\"youtube_list_id\": %s{listId}")
    decode (withFields $"\"{browse}\"" "\"OLAK5uy_abc\"") |> errorsOf |> should be Empty
    decode (withFields $"\"{browse}\"" "\"PLabc\"") |> errorsOf |> should equal [ "record 0: youtube_list_id must be an album list id OLAK5uy_..." ]
    decode (withFields "null" "\"OLAK5uy_abc\"") |> errorsOf |> should equal [ "record 0: youtube_list_id is set without youtube_music_url" ]
    decode (withFields "null" "\"PLabc\"") |> errorsOf
    |> should equal [ "record 0: youtube_list_id must be an album list id OLAK5uy_..."; "record 0: youtube_list_id is set without youtube_music_url" ]

[<Fact>]
let ``a stored record without youtube_list_id is malformed`` () =
    let json = storedJson 1 "" |> fun s -> s.Replace("\"youtube_list_id\": null, ", "")
    decode json |> errorsOf |> should haveLength 1

/// The records behind fixtures/codec/records_pre_provider_links.json, which was written by the codec before the
/// provider links were consolidated. The fixture must stay byte-identical: it is the stored file format.
let private preChangeRecords : Record list =
    [ { Number = 1
        Title = "TKKG Folge 1 – „Die Jagd nach den Millionendieben“"
        Description = "Zitat \"innen\", Backslash \\ und <b>&amp;</b> 'Apostroph' – Umlaute äöüß 🎧"
        LinkfireUrl = Some "https://linkfire.com/tkkg-1"
        Links = { SpotifyUrl = Some "https://open.spotify.com/album/s1?si=a&utm=b"; AppleMusicUrl = Some "https://music.apple.com/de/album/a1"; AmazonMusicUrl = Some "https://music.amazon.de/albums/m1"; DeezerUrl = Some "https://www.deezer.com/album/d1"; YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_la82gzBUhXv"; ListId = Some "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE" } }
        LastChecked = Some (DateTimeOffset(2026, 8, 1, 12, 15, 30, TimeSpan.FromHours 2.0)) }
      { Number = 2
        Title = "Nie aufgelöst"
        Description = "Linkfire, noch ohne Links"
        LinkfireUrl = Some "https://linkfire.com/tkkg-2"
        Links = { SpotifyUrl = None; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
        LastChecked = None }
      { Number = 100
        Title = "Direkt"
        Description = "Direkt, YouTube ohne Listen-ID"
        LinkfireUrl = None
        Links = { SpotifyUrl = None; AppleMusicUrl = Some "https://geo.music.apple.com/de/album/a100"; AmazonMusicUrl = None; DeezerUrl = None; YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_abc-_9"; ListId = None } }
        LastChecked = None }
      { Number = 241
        Title = "TKKG Folge 241"
        Description = "Das Rätsel der Gruselvilla"
        LinkfireUrl = Some "https://linkfire.com/tkkg-241"
        Links = { SpotifyUrl = Some "https://open.spotify.com/album/s241"; AppleMusicUrl = None; AmazonMusicUrl = Some "https://music.amazon.com/albums/m241"; DeezerUrl = None; YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_241"; ListId = Some "OLAK5uy_241" } }
        LastChecked = Some (DateTimeOffset(2026, 10, 5, 23, 59, 59, TimeSpan.Zero)) } ]

[<Fact>]
let ``a file written by the pre-change codec decodes to the same records and re-encodes byte-identically`` () =
    let fixture = IO.File.ReadAllText(IO.Path.Combine(AppContext.BaseDirectory, "fixtures", "codec", "records_pre_provider_links.json"))
    Expect.equal (Ok preChangeRecords) (decode fixture)
    encode preChangeRecords |> should equal fixture
    Expect.equal (Ok fixture) (decode fixture |> Result.map encode)

[<Fact>]
let ``G1: stored keys are the encoded keys, in order, and match the schema oracle`` () =
    let everyFieldSet = preChangeRecords.Head
    use doc = Text.Json.JsonDocument.Parse(encode [ everyFieldSet ])
    let encodedKeys = doc.RootElement[0].EnumerateObject() |> Seq.map _.Name |> List.ofSeq
    encodedKeys |> should equal storedKeys
    encodedKeys |> should equal (fullFields |> List.map fst)
