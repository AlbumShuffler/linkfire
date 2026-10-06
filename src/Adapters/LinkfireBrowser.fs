module Adapters.LinkfireBrowser

open System
open System.Threading.Tasks
open Microsoft.Playwright
open KassettenWechsler.Linkfire
open Ports

let private serviceSelector = "span[data-test='music-service-item-button-label']"
let private timeoutMs = 30000f

let private extractLinks (html: string) : Result<ProviderLinks, ResolveError> =
    if Catalogue.LinkfireExtraction.serviceCount html = 0 then
        Error (Extraction "no services rendered")
    else
        let links = Core.Providers.classify (Catalogue.LinkfireExtraction.providerUrls html)
        if Core.Providers.isEmpty links then Error (Extraction "no usable provider links")
        else Ok links

/// Category stays Timeout for every browser failure during a page load (ADR-35). The detail names the stage and
/// the real exception type and message, so a Playwright timeout reads differently from a DNS or connection failure.
let private stageFailure (stage: string) (ex: exn) : ResolveError =
    Timeout $"%s{stage} failed (%s{ex.GetType().FullName}): %s{ex.Message}"

let private attempt (stage: string) (operation: unit -> Task<'a>) : Task<Result<'a, ResolveError>> =
    task {
        try
            let! value = operation ()
            return Ok value
        with ex -> return Error (stageFailure stage ex)
    }

let private installChromium () : int =
    Microsoft.Playwright.Program.Main([| "install"; "chromium" |])

/// One browser per Resolve run, launched on first use, closed by DisposeAsync. Navigations after the first
/// wait pauseMs. Chromium is installed by `install` on first browser use, once per session (ADR-28 superseded).
type Session(pauseMs: int, logger: Logger, install: unit -> int) =
    let mutable playwright : IPlaywright = null
    let mutable browser : IBrowser = null
    let mutable navigations = 0

    member private _.EnsureBrowser() : Task<Result<IBrowser, string>> =
        task {
            if not (isNull browser) then return Ok browser
            else
                try
                    let! exitCode = Task.Run(fun () -> install ())
                    logger.Emit Info "browser.install" [ "exit_code", I exitCode ]
                    if exitCode <> 0 then return Error $"playwright install chromium exited with code %d{exitCode}"
                    else
                        let! pw = Playwright.CreateAsync()
                        playwright <- pw
                        let! launched = pw.Chromium.LaunchAsync(BrowserTypeLaunchOptions(Headless = true))
                        browser <- launched
                        return Ok launched
                with ex -> return Error ex.Message
        }

    /// Returns the outcome and the HTTP status when the response arrived.
    member private _.Navigate(current: IBrowser, url: string) : Task<Result<ProviderLinks, ResolveError> * int option> =
        task {
            try
                use! context = current.NewContextAsync()
                use! page = context.NewPageAsync()
                let! navigated = attempt "goto" (fun () -> page.GotoAsync(url, PageGotoOptions(Timeout = timeoutMs)))
                match navigated with
                | Error error -> return (Error error, None)
                | Ok response ->
                    let status = if isNull response then 200 else response.Status
                    if status = 401 || status = 403 || status = 429 then return (Error (Blocked status), Some status)
                    elif status >= 500 then return (Error (ServerError status), Some status)
                    elif status >= 400 then return (Error (ClientError status), Some status)
                    else
                        let! waited = attempt "wait for selector" (fun () -> page.WaitForSelectorAsync(serviceSelector, PageWaitForSelectorOptions(Timeout = timeoutMs)))
                        match waited with
                        | Error error -> return (Error error, Some status)
                        | Ok _ ->
                            let! content = attempt "read content" (fun () -> page.ContentAsync())
                            match content with
                            | Error error -> return (Error error, Some status)
                            | Ok html -> return (extractLinks html, Some status)
            with ex -> return (Error (BrowserUnavailable ex.Message), None)
        }

    member private this.ResolveAsync(number: int, url: string) : Task<Result<ProviderLinks, ResolveError>> =
        task {
            match! this.EnsureBrowser() with
            | Error message -> return Error (BrowserUnavailable message)
            | Ok current ->
                if navigations > 0 then do! Task.Delay(pauseMs)
                navigations <- navigations + 1
                let stopwatch = System.Diagnostics.Stopwatch.StartNew()
                let! (result, status) = this.Navigate(current, url)
                let statusField = match status with Some code -> I code | None -> Null
                logger.Emit Debug "resolve.navigate"
                    [ "number", I number; "url", S url; "elapsed_ms", I (int stopwatch.ElapsedMilliseconds); "status", statusField ]
                return result
        }

    member this.Resolver : LinkfireResolver = { Resolve = fun number url -> this.ResolveAsync(number, url) }

    member private _.CloseAsync() : Task =
        task {
            if not (isNull browser) then
                do! browser.DisposeAsync().AsTask()
                browser <- null
            if not (isNull playwright) then
                playwright.Dispose()
                playwright <- null
        }

    interface IAsyncDisposable with
        member this.DisposeAsync() : ValueTask = ValueTask(this.CloseAsync())

let create (pauseMs: int) (logger: Logger) : Session = new Session(pauseMs, logger, installChromium)
