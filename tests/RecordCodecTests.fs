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
      SpotifyUrl = Some "https://open.spotify.com/album/s"
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      YoutubeMusicUrl = None; YoutubeListId = None
      LastChecked = Some stamp }

let private directRecord : Record =
    { Number = 100
      Title = "Direkt"
      Description = "Text"
      LinkfireUrl = None
      SpotifyUrl = None
      AppleMusicUrl = Some "https://music.apple.com/de/album/a"
      AmazonMusicUrl = None
      DeezerUrl = None
      YoutubeMusicUrl = None; YoutubeListId = None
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
    let withYoutube = { linkRecord with YoutubeMusicUrl = Some "https://music.youtube.com/browse/MPREb_la82gzBUhXv"; YoutubeListId = Some "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE" }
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

    Expect.equal (Ok [ { linkRecord with Description = "..."; LinkfireUrl = Some "https://linkfire.com/some-artist"; SpotifyUrl = Some "https://open.spotify.com/artist/x" } ]) (decode json)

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
          SpotifyUrl = None
          AppleMusicUrl = None
          AmazonMusicUrl = None
          DeezerUrl = None
          YoutubeMusicUrl = None; YoutubeListId = None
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
    | Ok [ record ] -> record.YoutubeMusicUrl |> should equal (Some browse)
    | other -> failwith $"expected one record, got %A{other}"
    let text = encode [ { linkRecord with YoutubeMusicUrl = Some browse } ]
    (text.IndexOf "deezer_url" < text.IndexOf "youtube_music_url" && text.IndexOf "youtube_music_url" < text.IndexOf "last_checked") |> should equal true

[<Fact>]
let ``youtube_music_url must be the canonical browse form`` () =
    for value in [ "https://music.youtube.com/playlist?list=OLAK5uy_abc"; "http://music.youtube.com/browse/MPREb_abc"; "https://music.youtube.com/browse/PLabc"; "https://music.youtube.com/browse/MPREb_abc?si=1"; "https://www.youtube.com/browse/MPREb_abc" ] do
        let json = storedJson 1 "" |> fun s -> s.Replace("\"youtube_music_url\": null", $"\"youtube_music_url\": \"%s{value}\"")
        let errors = decode json |> errorsOf
        errors |> should haveLength 1
        errors.Head.Contains "record 0: youtube_music_url must be a browse URL" |> should equal true

[<Fact>]
let ``youtube_list_id must be an album list id and needs a youtube_music_url`` () =
    let browse = "https://music.youtube.com/browse/MPREb_la82gzBUhXv"
    let withFields (url: string) (listId: string) =
        storedJson 1 "" |> fun s -> s.Replace("\"youtube_music_url\": null", $"\"youtube_music_url\": %s{url}").Replace("\"youtube_list_id\": null", $"\"youtube_list_id\": %s{listId}")
    decode (withFields $"\"{browse}\"" "\"OLAK5uy_abc\"") |> errorsOf |> should be Empty
    decode (withFields $"\"{browse}\"" "\"PLabc\"") |> errorsOf |> should haveLength 1
    decode (withFields "null" "\"OLAK5uy_abc\"") |> errorsOf |> should haveLength 1

[<Fact>]
let ``a stored record without youtube_list_id is malformed`` () =
    let json = storedJson 1 "" |> fun s -> s.Replace("\"youtube_list_id\": null, ", "")
    decode json |> errorsOf |> should haveLength 1
