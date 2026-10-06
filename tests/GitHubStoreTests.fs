module GitHubStoreTests

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Config
open Ports

type private FakeHandler(respond: HttpRequestMessage -> HttpResponseMessage) =
    inherit HttpMessageHandler()
    let requests = ResizeArray<HttpRequestMessage * string>()

    member _.Requests : (HttpRequestMessage * string) list = List.ofSeq requests

    override _.SendAsync(request: HttpRequestMessage, _cancellationToken: CancellationToken) : Task<HttpResponseMessage> =
        let body = if isNull request.Content then "" else request.Content.ReadAsStringAsync().Result
        requests.Add((request, body))
        Task.FromResult(respond request)

let private config : GitHubConfig =
    { Token = Secret "tok-123"
      Repo = RepoRef ("owner", "records")
      Path = "data/records.json"
      Ref = "main" }

let private record241 : Record =
    { Number = 241
      Title = "TKKG Folge 241"
      Description = "Das Rätsel"
      LinkfireUrl = Some "https://linkfire.com/tkkg-241"
      SpotifyUrl = None
      AppleMusicUrl = None
      AmazonMusicUrl = None
      DeezerUrl = None
      YoutubeMusicUrl = None; YoutubeListId = None
      LastChecked = None }

let private respondWith (status: HttpStatusCode) (body: string) : HttpRequestMessage -> HttpResponseMessage =
    fun _ -> new HttpResponseMessage(status, Content = new StringContent(body))

let private contentsBody (text: string) (sha: string) : string =
    let base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes text)
    let wrapped = base64 + "\n"
    JsonSerializer.Serialize(dict [ "type", "file"; "encoding", "base64"; "sha", sha; "content", wrapped ])

let private silent : Logger = { Emit = fun _ _ _ -> () }

let private storeFor (handler: HttpMessageHandler) : GitHubStore = Adapters.GitHubStore.create config handler silent

let private readResult (handler: HttpMessageHandler) : Result<Snapshot, StoreError> =
    ((storeFor handler).Read ()).Result

let private writeResult (handler: HttpMessageHandler) : Result<string, StoreError> =
    let request : WriteRequest = { BaseSha = "base-1"; Records = [ record241 ]; Message = "discovery: 1 added, 0 updated, 0 removed" }
    ((storeFor handler).Write request).Result

[<Fact>]
let ``read returns the decoded records and the blob sha as base`` () =
    let handler = new FakeHandler(respondWith HttpStatusCode.OK (contentsBody (Core.RecordCodec.encode [ record241 ]) "blob-1"))

    let result = readResult handler

    let expected : Snapshot = { Records = [ record241 ]; BaseSha = "blob-1" }
    Expect.equal (Ok expected : Result<Snapshot, StoreError>) (result)
    let request, _ = handler.Requests.Head
    request.RequestUri.ToString() |> should equal "https://api.github.com/repos/owner/records/contents/data/records.json?ref=main"
    request.Headers.Authorization.ToString() |> should equal "Bearer tok-123"

[<Fact>]
let ``read maps missing files and auth failures`` () =
    Expect.equal (Error NotFound) (readResult (new FakeHandler(respondWith HttpStatusCode.NotFound "")))
    Expect.equal (Error Unauthorized) (readResult (new FakeHandler(respondWith HttpStatusCode.Unauthorized "")))
    Expect.equal (Error Unauthorized) (readResult (new FakeHandler(respondWith HttpStatusCode.Forbidden "")))

[<Fact>]
let ``read maps other statuses to a network error with the status only`` () =
    Expect.equal (Error (Network "HTTP 500")) (readResult (new FakeHandler(respondWith HttpStatusCode.InternalServerError "secret body")))

[<Fact>]
let ``read reports malformed content`` () =
    let notJson = JsonSerializer.Serialize(dict [ "type", "file"; "encoding", "base64"; "sha", "s"; "content", "!!!" ])
    let notRecords = contentsBody "[{}]" "s"

    let isMalformed (result: Result<Snapshot, StoreError>) =
        match result with
        | Error (Malformed _) -> true
        | _ -> false

    readResult (new FakeHandler(respondWith HttpStatusCode.OK notJson)) |> isMalformed |> should equal true
    readResult (new FakeHandler(respondWith HttpStatusCode.OK notRecords)) |> isMalformed |> should equal true
    readResult (new FakeHandler(respondWith HttpStatusCode.OK "not json")) |> isMalformed |> should equal true

[<Fact>]
let ``write sends the base sha, branch, message and encoded records`` () =
    let handler = new FakeHandler(respondWith HttpStatusCode.OK """{"commit":{"sha":"commit-9"}}""")

    Expect.equal (Ok "commit-9") (writeResult handler)

    let request, body = handler.Requests.Head
    request.Method |> should equal HttpMethod.Put
    use document = JsonDocument.Parse body
    let root = document.RootElement
    root.GetProperty("sha").GetString() |> should equal "base-1"
    root.GetProperty("branch").GetString() |> should equal "main"
    root.GetProperty("message").GetString() |> should equal "discovery: 1 added, 0 updated, 0 removed"
    let content = Encoding.UTF8.GetString(Convert.FromBase64String(root.GetProperty("content").GetString()))
    content |> should equal (Core.RecordCodec.encode [ record241 ])
    body.Contains("tok-123") |> should equal false

[<Fact>]
let ``a 409 on write is a sha conflict`` () =
    Expect.equal (Error ShaConflict) (writeResult (new FakeHandler(respondWith HttpStatusCode.Conflict "")))

[<Fact>]
let ``other write failures are network errors`` () =
    Expect.equal (Error (Network "HTTP 500")) (writeResult (new FakeHandler(respondWith HttpStatusCode.InternalServerError "")))

[<Fact>]
let ``each REST call is logged at debug with method, path and status but no query or token`` () =
    let entries = ResizeArray<string * (string * LogValue) list>()
    let logger : Logger = { Emit = fun _ event fields -> entries.Add((event, fields)) }
    let handler = new FakeHandler(respondWith HttpStatusCode.OK (contentsBody (Core.RecordCodec.encode [ record241 ]) "blob-1"))
    (Adapters.GitHubStore.create config handler logger).Read().Result |> ignore

    let event = entries |> Seq.find (fun (name, _) -> name = "github.request") |> snd
    event |> List.contains ("method", S "GET") |> should equal true
    event |> List.contains ("path", S "/repos/owner/records/contents/data/records.json") |> should equal true
    event |> List.contains ("status", I 200) |> should equal true
    (sprintf "%A" entries).Contains "tok-123" |> should equal false
    (sprintf "%A" entries).Contains "?ref" |> should equal false

