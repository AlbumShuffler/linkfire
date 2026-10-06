module Adapters.YouTubeMusicHttp

open System
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Text
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Adapters.Pacer

let private userAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36"

let private playlistUrl (listId: string) : string = $"https://music.youtube.com/playlist?list=%s{listId}"

/// Largest playlist page accepted. A bigger body is a changed page, not a page to parse.
let maxBodyBytes = 5 * 1024 * 1024

/// Reads the body up to maxBodyBytes. None when the body is larger. The caller must have requested headers only
/// (HttpCompletionOption.ResponseHeadersRead), otherwise HttpClient has already buffered the whole body.
let private readBounded (content: HttpContent) : Task<string option> =
    task {
        use! stream = content.ReadAsStreamAsync()
        use buffer = new MemoryStream()
        let chunk : byte[] = Array.zeroCreate 81920
        let total = ref 0
        let finished = ref false
        let tooLarge = ref false
        while not finished.Value && not tooLarge.Value do
            let! read = stream.ReadAsync(chunk, 0, chunk.Length)
            if read = 0 then finished.Value <- true
            else
                total.Value <- total.Value + read
                if total.Value > maxBodyBytes then tooLarge.Value <- true
                else buffer.Write(chunk, 0, read)
        return if tooLarge.Value then None else Some (Encoding.UTF8.GetString(buffer.ToArray()))
    }

let private parseBody (listId: string) (html: string) : Result<string option, ResolveError> =
    Catalogue.YouTubeMusicPage.browseIdOf listId html
    |> Result.map Some
    |> Result.mapError YouTubeUnresolved

/// One GET, no cookies (the client is built without a cookie container), redirects followed by the handler.
/// Returns the port result and the HTTP status when a response arrived. The body is parsed here and never logged.
let private fetch (client: HttpClient) (listId: string) : Task<Result<string option, ResolveError> * int option> =
    task {
        try
            use request = new HttpRequestMessage(HttpMethod.Get, playlistUrl listId)
            request.Headers.UserAgent.ParseAdd userAgent
            use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            let status = int response.StatusCode
            let! result =
                task {
                    if response.IsSuccessStatusCode then
                        match! readBounded response.Content with
                        | Some html -> return parseBody listId html
                        | None -> return Error (YouTubeUnresolved $"response larger than %i{maxBodyBytes} bytes")
                    elif status = 404 then return Ok None
                    elif status = 401 || status = 403 || status = 429 then return Error (Blocked status)
                    elif status >= 500 then return Error (ServerError status)
                    elif status >= 400 then return Error (ClientError status)
                    else return Error (YouTubeUnresolved $"unexpected HTTP status %i{status}")
                }
            return result, Some status
        with ex ->
            return Error (Timeout $"youtube fetch failed (%s{ex.GetType().FullName})"), None
    }

/// No cookie container: the production client sends no cookies (ADR-26, design §6.3).
let createHandler () : SocketsHttpHandler = new SocketsHttpHandler(UseCookies = false)

/// The 30 s timeout of ADR-26.
let createClient (handler: HttpMessageHandler) : HttpClient = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 30.0)

/// Paced by the shared pacer. The client must have a 30 s timeout and no cookie handling (ADR-26, design §6.3).
let create (client: HttpClient) (pacer: Pacer) (logger: Logger) : YouTubeMusicLookup =
    { BrowseIdOf = fun number listId ->
        task {
            do! pacer.Pace()
            let stopwatch = Stopwatch.StartNew()
            let! (result, status) = fetch client listId
            let statusField = match status with Some code -> I code | None -> Null
            logger.Emit Debug "youtube.lookup"
                [ "number", I number; "elapsed_ms", I (int stopwatch.ElapsedMilliseconds); "status", statusField ]
            return result
        } }
