/// The Linkfire adapter's navigation against a local site: real Chromium, no external host (ADR-74).
module IntegrationTests.BrowserTests

open System
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading.Tasks
open Xunit
open KassettenWechsler.Linkfire
open Ports
open IntegrationTests.LiveSupport

let private freePort () : int =
    let probe = new TcpListener(IPAddress.Loopback, 0)
    probe.Start()
    let port = (probe.LocalEndpoint :?> IPEndPoint).Port
    probe.Stop()
    port

/// Serves the routes the test navigates to on 127.0.0.1 and localhost, so a redirect can change the host.
type private LocalSite(port: int) =
    let listener = new HttpListener()
    do
        listener.Prefixes.Add $"http://127.0.0.1:%i{port}/"
        listener.Prefixes.Add $"http://localhost:%i{port}/"
        listener.Start()

    let respond (context: HttpListenerContext) =
        let response = context.Response
        match context.Request.Url.AbsolutePath with
        | "/gone" -> response.StatusCode <- 404
        | "/gone-410" -> response.StatusCode <- 410
        | "/redirect-same-host" ->
            response.StatusCode <- 302
            response.RedirectLocation <- $"http://127.0.0.1:%i{port}/gone"
        | "/redirect-other-host" ->
            response.StatusCode <- 302
            response.RedirectLocation <- $"http://localhost:%i{port}/gone"
        | "/blocked" -> response.StatusCode <- 403
        | _ -> response.StatusCode <- 500
        let body = Encoding.UTF8.GetBytes "<html><body>local test page</body></html>"
        response.ContentType <- "text/html"
        response.ContentLength64 <- int64 body.Length
        response.OutputStream.Write(body, 0, body.Length)
        response.Close()

    let serving =
        Task.Run(fun () ->
            while listener.IsListening do
                try respond (listener.GetContext())
                with _ -> ())

    member _.Url(path: string) : string = $"http://127.0.0.1:%i{port}%s{path}"

    interface IDisposable with
        member _.Dispose() =
            listener.Stop()
            listener.Close()
            serving.Wait(TimeSpan.FromSeconds 5.0) |> ignore

let private silentLogger : Logger = { Emit = fun _ _ _ -> () }

[<Fact>]
let ``navigation maps gone pages by host and keeps blocks`` () : Task =
    task {
        requireBrowser ()
        use site = new LocalSite(freePort ())
        let session = Adapters.LinkfireBrowser.create (Adapters.Pacer.create 0) silentLogger
        try
            let resolve (path: string) = within 60000 path (session.Resolver.Resolve 1 (site.Url path))
            let! direct = resolve "/gone"
            let! direct410 = resolve "/gone-410"
            let! sameHost = resolve "/redirect-same-host"
            let! otherHost = resolve "/redirect-other-host"
            let! blocked = resolve "/blocked"
            Assert.Equal<Result<LinkfirePage, ResolveError>>(Ok (PageGone 404), direct)
            Assert.Equal<Result<LinkfirePage, ResolveError>>(Ok (PageGone 410), direct410)
            Assert.Equal<Result<LinkfirePage, ResolveError>>(Ok (PageGone 404), sameHost)
            Assert.Equal<Result<LinkfirePage, ResolveError>>(Error (ClientError 404), otherHost)
            Assert.Equal<Result<LinkfirePage, ResolveError>>(Error (Blocked 403), blocked)
        finally
            (session :> IAsyncDisposable).DisposeAsync().AsTask().Wait()
    }
