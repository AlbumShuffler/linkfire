module Adapters.GitHubStore

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Config
open Ports
open Outcome

let private apiBase = "https://api.github.com"
let private acceptMediaType = "application/vnd.github+json"
let private payloadMediaType = "application/json"
let private userAgent = "lnkto"
let private apiVersionHeader = "X-GitHub-Api-Version"
let private apiVersion = "2022-11-28"
let private authScheme = "Bearer"

/// Contents API response keys and the values a readable file carries.
[<Literal>]
let private TypeKey = "type"

[<Literal>]
let private EncodingKey = "encoding"

[<Literal>]
let private ContentKey = "content"

[<Literal>]
let private ShaKey = "sha"

[<Literal>]
let private CommitKey = "commit"

[<Literal>]
let private FileType = "file"

[<Literal>]
let private Base64Encoding = "base64"

let private contentsUrl (config: GitHubConfig) : string =
    let (RepoRef (owner, name)) = config.Repo
    let encodedPath = config.Path.Split('/') |> Array.map Uri.EscapeDataString |> String.concat "/"
    $"%s{apiBase}/repos/%s{owner}/%s{name}/contents/%s{encodedPath}"

let private readUrl (config: GitHubConfig) : string =
    $"%s{contentsUrl config}?ref=%s{Uri.EscapeDataString config.Ref}"

let private readStatusError (status: HttpStatusCode) : StoreError =
    match int status with
    | 404 -> NotFound
    | 401 | 403 -> Unauthorized
    | code -> Network $"HTTP %i{code}"

let private writeStatusError (status: HttpStatusCode) : StoreError =
    match int status with
    | 409 -> ShaConflict
    | _ -> readStatusError status

let private invalidJson = Malformed "response is not valid JSON"

let private jsonString (root: JsonElement) (name: string) : string option =
    match root.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> Some (value.GetString())
    | _ -> None

/// The Contents API returns the file as base64 with line breaks; the blob sha is the base for the next write.
let private parseContents (body: string) : Result<Snapshot, StoreError> =
    try
        use document = JsonDocument.Parse body
        let root = document.RootElement
        match jsonString root TypeKey, jsonString root EncodingKey, jsonString root ContentKey, jsonString root ShaKey with
        | Some FileType, Some Base64Encoding, Some content, Some sha ->
            try
                let text = Encoding.UTF8.GetString(Convert.FromBase64String(content.Replace("\n", "").Replace("\r", "")))
                match Core.RecordCodec.decode text with
                | Error errors -> Error (Malformed (joinErrors errors))
                | Ok records ->
                    let snapshot : Snapshot = { Records = records; BaseSha = sha }
                    Ok snapshot
            with :? FormatException -> Error (Malformed "content is not valid base64")
        | _ -> Error (Malformed "response is not a base64 file")
    with :? JsonException -> Error invalidJson

let private commitSha (body: string) : Result<string, StoreError> =
    try
        use document = JsonDocument.Parse body
        match document.RootElement.TryGetProperty CommitKey with
        | true, commit ->
            match jsonString commit ShaKey with
            | Some sha -> Ok sha
            | None -> Error (Malformed "response has no commit sha")
        | _ -> Error (Malformed "response has no commit")
    with :? JsonException -> Error invalidJson

/// Sends one REST call and logs it at debug: method, path (no query string), status (null on transport failure).
/// The Authorization header and response bodies are never logged.
let private send (client: HttpClient) (log: Logger) (request: HttpRequestMessage) : Task<Result<HttpResponseMessage, exn>> =
    task {
        let stopwatch = System.Diagnostics.Stopwatch.StartNew()
        let logged (status: int option) =
            let statusField = match status with Some code -> I code | None -> Null
            log.Emit Debug Log.Event.GitHubRequest
                [ Log.Field.Method, S request.Method.Method; Log.Field.Path, S request.RequestUri.AbsolutePath
                  Log.Field.Status, statusField; Log.Field.ElapsedMs, I (int stopwatch.ElapsedMilliseconds) ]
        try
            let! response = client.SendAsync request
            logged (Some (int response.StatusCode))
            return Ok response
        with ex ->
            logged None
            return Error ex
    }

let private read (client: HttpClient) (log: Logger) (config: GitHubConfig) : Task<Result<Snapshot, StoreError>> =
    task {
        try
            use request = new HttpRequestMessage(HttpMethod.Get, readUrl config)
            match! send client log request with
            | Error ex -> return Error (Network (ex.GetType().Name))
            | Ok sent ->
                use response = sent
                if not response.IsSuccessStatusCode then
                    return Error (readStatusError response.StatusCode)
                else
                    let! body = response.Content.ReadAsStringAsync()
                    return parseContents body
        with ex -> return Error (Network (ex.GetType().Name))
    }

let private write (client: HttpClient) (log: Logger) (config: GitHubConfig) (request: WriteRequest) : Task<Result<string, StoreError>> =
    task {
        try
            let content = Convert.ToBase64String(Encoding.UTF8.GetBytes(Core.RecordCodec.encode request.Records))
            let payload =
                JsonSerializer.Serialize(
                    {| message = request.Message
                       content = content
                       sha = request.BaseSha
                       branch = config.Ref |})
            use httpRequest = new HttpRequestMessage(HttpMethod.Put, contentsUrl config)
            httpRequest.Content <- new StringContent(payload, Encoding.UTF8, payloadMediaType)
            match! send client log httpRequest with
            | Error ex -> return Error (Network (ex.GetType().Name))
            | Ok sent ->
                use response = sent
                if not response.IsSuccessStatusCode then
                    return Error (writeStatusError response.StatusCode)
                else
                    let! body = response.Content.ReadAsStringAsync()
                    return commitSha body
        with ex -> return Error (Network (ex.GetType().Name))
    }

let private createClient (config: GitHubConfig) (handler: HttpMessageHandler) : HttpClient =
    let client = new HttpClient(handler, disposeHandler = false)
    client.Timeout <- requestTimeout
    client.DefaultRequestHeaders.Accept.ParseAdd acceptMediaType
    client.DefaultRequestHeaders.UserAgent.ParseAdd userAgent
    client.DefaultRequestHeaders.Add(apiVersionHeader, apiVersion)
    let (Secret token) = config.Token
    client.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue(authScheme, token)
    client

/// The handler is owned by the caller, who disposes it on every exit path. Tests pass a fake handler.
let create (config: GitHubConfig) (handler: HttpMessageHandler) (log: Logger) : GitHubStore =
    let client = createClient config handler
    { Read = fun () -> read client log config
      Write = fun request -> write client log config request }
