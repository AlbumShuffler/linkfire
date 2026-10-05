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

let private apiBase = "https://api.github.com"

let private contentsUrl (config: GitHubConfig) : string =
    let (RepoRef (owner, name)) = config.Repo
    let encodedPath = config.Path.Split('/') |> Array.map Uri.EscapeDataString |> String.concat "/"
    $"%s{apiBase}/repos/%s{owner}/%s{name}/contents/%s{encodedPath}"

let private readStatusError (status: HttpStatusCode) : StoreError =
    match int status with
    | 404 -> NotFound
    | 401 | 403 -> Unauthorized
    | code -> Network $"HTTP %i{code}"

let private writeStatusError (status: HttpStatusCode) : StoreError =
    match int status with
    | 404 -> NotFound
    | 401 | 403 -> Unauthorized
    | 409 -> ShaConflict
    | code -> Network $"HTTP %i{code}"

let private jsonString (root: JsonElement) (name: string) : string option =
    match root.TryGetProperty name with
    | true, value when value.ValueKind = JsonValueKind.String -> Some (value.GetString())
    | _ -> None

/// The Contents API returns the file as base64 with line breaks; the blob sha is the base for the next write.
let private parseContents (body: string) : Result<Snapshot, StoreError> =
    try
        use document = JsonDocument.Parse body
        let root = document.RootElement
        match jsonString root "type", jsonString root "encoding", jsonString root "content", jsonString root "sha" with
        | Some "file", Some "base64", Some content, Some sha ->
            try
                let text = Encoding.UTF8.GetString(Convert.FromBase64String(content.Replace("\n", "").Replace("\r", "")))
                match Core.RecordCodec.decode text with
                | Error errors -> Error (Malformed (String.Join("; ", errors)))
                | Ok records ->
                    let snapshot : Snapshot = { Records = records; BaseSha = sha }
                    Ok snapshot
            with :? FormatException -> Error (Malformed "content is not valid base64")
        | _ -> Error (Malformed "response is not a base64 file")
    with :? JsonException -> Error (Malformed "response is not valid JSON")

let private commitSha (body: string) : Result<string, StoreError> =
    try
        use document = JsonDocument.Parse body
        match document.RootElement.TryGetProperty "commit" with
        | true, commit ->
            match jsonString commit "sha" with
            | Some sha -> Ok sha
            | None -> Error (Malformed "response has no commit sha")
        | _ -> Error (Malformed "response has no commit")
    with :? JsonException -> Error (Malformed "response is not valid JSON")

/// Sends one REST call and logs it at debug: method, path (no query string), status (null on transport failure).
/// The Authorization header and response bodies are never logged.
let private send (client: HttpClient) (log: Logger) (request: HttpRequestMessage) : Task<Result<HttpResponseMessage, exn>> =
    task {
        let stopwatch = System.Diagnostics.Stopwatch.StartNew()
        let logged (status: int option) =
            let statusField = match status with Some code -> I code | None -> Null
            log.Emit Debug "github.request"
                [ "method", S request.Method.Method; "path", S request.RequestUri.AbsolutePath
                  "status", statusField; "elapsed_ms", I (int stopwatch.ElapsedMilliseconds) ]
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
            use request = new HttpRequestMessage(HttpMethod.Get, $"%s{contentsUrl config}?ref=%s{Uri.EscapeDataString config.Ref}")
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
            httpRequest.Content <- new StringContent(payload, Encoding.UTF8, "application/json")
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
    client.Timeout <- TimeSpan.FromSeconds 30.0
    client.DefaultRequestHeaders.Accept.ParseAdd "application/vnd.github+json"
    client.DefaultRequestHeaders.UserAgent.ParseAdd "lnkto"
    client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28")
    let (Secret token) = config.Token
    client.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Bearer", token)
    client

/// The handler is owned by the caller, who disposes it on every exit path. Tests pass a fake handler.
let create (config: GitHubConfig) (handler: HttpMessageHandler) (log: Logger) : GitHubStore =
    let client = createClient config handler
    { Read = fun () -> read client log config
      Write = fun request -> write client log config request }
