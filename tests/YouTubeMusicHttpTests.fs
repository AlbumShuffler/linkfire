module YouTubeMusicHttpTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports
open Adapters.Pacer

let private albumListId = "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE"

let private fixture () : string =
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "youtube", "yt_pl.html"))

/// Fake transport: answers with the given function and records every request it sees.
type private FakeHandler(respond: HttpRequestMessage -> Task<HttpResponseMessage>) =
    inherit HttpMessageHandler()
    let requests = ResizeArray<HttpRequestMessage>()
    member _.Requests = requests
    override _.SendAsync(request: HttpRequestMessage, _: CancellationToken) : Task<HttpResponseMessage> =
        requests.Add request
        respond request

let private reply (status: HttpStatusCode) (body: string) : HttpRequestMessage -> Task<HttpResponseMessage> =
    fun _ -> Task.FromResult(new HttpResponseMessage(status, Content = new StringContent(body)))

/// Produces `length` zero bytes on demand and adds every byte it hands out to the counter.
type private CountingStream(length: int64, counter: int64 ref) =
    inherit Stream()
    let mutable position = 0L
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = length
    override _.Position
        with get () = position
        and set (_: int64) = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(buffer: byte[], offset: int, count: int) : int =
        let n = int (min (int64 count) (length - position))
        Array.Fill(buffer, 0uy, offset, n)
        position <- position + int64 n
        counter.Value <- counter.Value + int64 n
        n
    override _.Seek(_: int64, _: SeekOrigin) : int64 = raise (NotSupportedException())
    override _.SetLength(_: int64) = raise (NotSupportedException())
    override _.Write(_: byte[], _: int, _: int) = raise (NotSupportedException())

/// A body that is streamed, not held in memory: HttpClient buffers it only when the caller asks for the full content.
type private StreamingContent(length: int64, counter: int64 ref) =
    inherit HttpContent()
    override _.SerializeToStreamAsync(target: Stream, _: TransportContext) : Task =
        task {
            use source = new CountingStream(length, counter)
            do! source.CopyToAsync target
        } :> Task
    override _.CreateContentReadStreamAsync() : Task<Stream> =
        Task.FromResult(new CountingStream(length, counter) :> Stream)
    override _.TryComputeLength(length: byref<int64>) : bool = false

let private lookupWith (respond: HttpRequestMessage -> Task<HttpResponseMessage>) : YouTubeMusicLookup * FakeHandler * ResizeArray<string * (string * LogValue) list> =
    let handler = new FakeHandler(respond)
    let client = new HttpClient(handler)
    let events = ResizeArray<string * (string * LogValue) list>()
    let logger : Logger = { Emit = fun _ event fields -> events.Add((event, fields)) }
    Adapters.YouTubeMusicHttp.create client (Adapters.Pacer.create 0) logger, handler, events

let private browse (respond: HttpRequestMessage -> Task<HttpResponseMessage>) =
    let lookup, handler, _ = lookupWith respond
    (lookup.BrowseIdOf 241 albumListId).GetAwaiter().GetResult(), handler

[<Fact>]
let ``a 200 page with the album browse id gives that id, one GET with a browser user agent`` () =
    let result, handler = browse (reply HttpStatusCode.OK (fixture ()))
    Expect.equal (Ok (BrowseId "MPREb_la82gzBUhXv")) (result)
    handler.Requests.Count |> should equal 1
    let request = handler.Requests.[0]
    request.Method |> should equal HttpMethod.Get
    request.RequestUri.ToString() |> should equal $"https://music.youtube.com/playlist?list={albumListId}"
    request.Headers.UserAgent.ToString().Contains("Mozilla/5.0") |> should equal true
    request.Headers.Contains "Cookie" |> should equal false

[<Fact>]
let ``a 200 page without a browse id is an unreadable page with the parser's message, not an error`` () =
    let result, _ = browse (reply HttpStatusCode.OK "<html><body>changed</body></html>")
    match result with
    | Ok (UnreadablePage detail) -> String.IsNullOrWhiteSpace detail |> should equal false
    | other -> failwith $"expected UnreadablePage, got %A{other}"

[<Fact>]
let ``a 200 page whose canonical link is undefined is an unreadable page`` () =
    let page = "<html><head><link rel=\"canonical\" href=\"undefined\"><title>undefined</title></head><body>MPREb_abc123</body></html>"
    match browse (reply HttpStatusCode.OK page) |> fst with
    | Ok (UnreadablePage _) -> ()
    | other -> failwith $"expected UnreadablePage, got %A{other}"

/// Answers as the handler would after following a redirect: the response names the request that was finally sent.
let private replyFrom (finalUrl: string) (status: HttpStatusCode) (body: string) : HttpRequestMessage -> Task<HttpResponseMessage> =
    fun _ ->
        Task.FromResult(
            new HttpResponseMessage(status, Content = new StringContent(body), RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalUrl)))

[<Fact>]
let ``a 200, 404 or 410 from another host after a redirect is a soft block that stops the run, not an unreadable page`` () =
    for status in [ HttpStatusCode.OK; HttpStatusCode.NotFound; HttpStatusCode.Gone ] do
        match browse (replyFrom "https://consent.youtube.com/m?continue=x" status (fixture ())) |> fst with
        | Error (YouTubeUnresolved detail) -> detail |> should equal "redirected to consent.youtube.com"
        | other -> failwith $"expected YouTubeUnresolved, got %A{other}"

[<Fact>]
let ``a block status from another host stays a block`` () =
    Expect.equal (Error (Blocked 429)) (browse (replyFrom "https://www.google.com/sorry/index" HttpStatusCode.TooManyRequests "") |> fst)

[<Fact>]
let ``a page answered by music.youtube.com itself is parsed`` () =
    Expect.equal
        (Ok (BrowseId "MPREb_la82gzBUhXv"))
        (browse (replyFrom $"https://music.youtube.com/playlist?list={albumListId}" HttpStatusCode.OK (fixture ())) |> fst)

[<Fact>]
let ``an unexpected status is still an error that stops the run`` () =
    match browse (reply HttpStatusCode.Found "") |> fst with
    | Error (YouTubeUnresolved detail) -> detail |> should haveSubstring "302"
    | other -> failwith $"expected YouTubeUnresolved, got %A{other}"

[<Fact>]
let ``404 is not found and leaves the field null without stopping`` () =
    Expect.equal (Ok PlaylistNotFound) (browse (reply HttpStatusCode.NotFound "") |> fst)

[<Fact>]
let ``410 is gone like a 404`` () =
    Expect.equal (Ok PlaylistNotFound) (browse (reply HttpStatusCode.Gone "") |> fst)

[<Fact>]
let ``401, 403 and 429 are blocked`` () =
    for status in [ HttpStatusCode.Unauthorized; HttpStatusCode.Forbidden; HttpStatusCode.TooManyRequests ] do
        Expect.equal (Error (Blocked (int status))) (browse (reply status "") |> fst)

[<Fact>]
let ``5xx is a server error and other 4xx a client error`` () =
    Expect.equal (Error (ServerError 500)) (browse (reply HttpStatusCode.InternalServerError "") |> fst)
    Expect.equal (Error (ClientError 400)) (browse (reply HttpStatusCode.BadRequest "") |> fst)

[<Fact>]
let ``a transport exception is a timeout that names the exception type`` () =
    let failing : HttpRequestMessage -> Task<HttpResponseMessage> =
        fun _ -> Task.FromException<HttpResponseMessage>(HttpRequestException("connection reset"))
    match fst (browse failing) with
    | Error (Timeout detail) -> detail |> should haveSubstring "HttpRequestException"
    | other -> failwith $"expected Timeout, got %A{other}"

[<Fact>]
let ``the lookup logs youtube.lookup with the episode number and status`` () =
    let lookup, _, events = lookupWith (reply HttpStatusCode.NotFound "")
    lookup.BrowseIdOf 241 albumListId |> fun t -> t.GetAwaiter().GetResult() |> ignore
    events |> Seq.map fst |> List.ofSeq |> should equal [ Log.Event.YouTubeLookup ]
    let _, fields = events.[0]
    fields |> List.filter (fun (key, _) -> key = Log.Field.Number || key = Log.Field.Status) |> should equal [ Log.Field.Number, I 241; Log.Field.Status, I 404 ]

[<Fact>]
let ``the lookup asks the pacer before each request, and the pacer runs before the request is sent`` () =
    let order = ResizeArray<string>()
    let pacer : Pacer = { Pace = fun () -> order.Add "pace"; Task.CompletedTask }
    let respond : HttpRequestMessage -> Task<HttpResponseMessage> =
        fun _ -> order.Add "request"; Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
    let client = new HttpClient(new FakeHandler(respond))
    let lookup = Adapters.YouTubeMusicHttp.create client pacer { Emit = fun _ _ _ -> () }
    lookup.BrowseIdOf 241 albumListId |> fun t -> t.GetAwaiter().GetResult() |> ignore
    lookup.BrowseIdOf 242 albumListId |> fun t -> t.GetAwaiter().GetResult() |> ignore
    List.ofSeq order |> should equal [ "pace"; "request"; "pace"; "request" ]

[<Fact>]
let ``the pacer delays every request but the first of the run`` () =
    let delays = ResizeArray<int>()
    let pacer = Adapters.Pacer.createWith (fun ms -> delays.Add ms; Task.CompletedTask) 60
    for _ in 1..3 do pacer.Pace().GetAwaiter().GetResult()
    List.ofSeq delays |> should equal [ 60; 60 ]

[<Fact>]
let ``a body larger than the cap is an unreadable page and is not parsed`` () =
    let oversized = new ByteArrayContent(Array.zeroCreate (Adapters.YouTubeMusicHttp.maxBodyBytes + 1))
    let respond : HttpRequestMessage -> Task<HttpResponseMessage> =
        fun _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = oversized))
    match fst (browse respond) with
    | Ok (UnreadablePage _) -> ()
    | other -> failwith $"expected UnreadablePage, got %A{other}"

[<Fact>]
let ``a body exactly at the cap is read and parsed`` () =
    let padding = String(' ', Adapters.YouTubeMusicHttp.maxBodyBytes - Text.Encoding.UTF8.GetByteCount(fixture ()))
    let body = padding + fixture ()
    Expect.equal (Ok (BrowseId "MPREb_la82gzBUhXv")) (fst (browse (reply HttpStatusCode.OK body)))

[<Fact>]
let ``a body over the cap is abandoned near the cap instead of being read in full`` () =
    let length = int64 Adapters.YouTubeMusicHttp.maxBodyBytes * 4L
    let counter = ref 0L
    let respond : HttpRequestMessage -> Task<HttpResponseMessage> =
        fun _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StreamingContent(length, counter)))
    match fst (browse respond) with
    | Ok (UnreadablePage _) -> ()
    | other -> failwith $"expected UnreadablePage, got %A{other}"
    let limit = int64 Adapters.YouTubeMusicHttp.maxBodyBytes + 1024L * 1024L
    (counter.Value > int64 Adapters.YouTubeMusicHttp.maxBodyBytes && counter.Value <= limit) |> should equal true

[<Fact>]
let ``the production handler sends no cookies`` () =
    use handler = Adapters.YouTubeMusicHttp.createHandler ()
    handler.UseCookies |> should equal false
