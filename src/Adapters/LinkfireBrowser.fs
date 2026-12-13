module Adapters.LinkfireBrowser

open System
open System.Threading.Tasks
open Microsoft.Playwright
open KassettenWechsler.Linkfire
open Ports
open Adapters.Pacer

let private timeoutMs = float32 Config.requestTimeout.TotalMilliseconds
let private chromiumInstallArgs = [| "install"; "chromium" |]

/// The page-load step that failed; its name opens the Timeout detail.
type private LoadStage =
    | Goto
    | WaitForSelector
    | ReadContent

let private stageName (stage: LoadStage) : string =
    match stage with
    | Goto -> "goto"
    | WaitForSelector -> "wait for selector"
    | ReadContent -> "read content"

let private extractLinks (html: string) : Result<LinkfirePage, ResolveError> =
    if Catalogue.LinkfireExtraction.serviceCount html = 0 then
        Error (Extraction "no services rendered")
    else
        let links = Core.Providers.classify (Catalogue.LinkfireExtraction.providerUrls html)
        if Core.Providers.isEmpty links then Error (Extraction "no usable provider links")
        else Ok (PageLinks links)

let private sameHost (requestedUrl: string) (finalUrl: string) : bool =
    match Uri.TryCreate(requestedUrl, UriKind.Absolute), Uri.TryCreate(finalUrl, UriKind.Absolute) with
    | (true, requested), (true, final) -> String.Equals(requested.Host, final.Host, StringComparison.OrdinalIgnoreCase)
    | _ -> false

/// What the navigation status decides: Some ends the page load, None means the page is to be read. A 404 or 410 from the
/// requested host is a gone page (ADR-74). From another host, after a redirect, it may be a block or WAF page, so it
/// stays a ClientError and stops the run. Every other error status stops the run.
let statusOutcome (requestedUrl: string) (finalUrl: string) (status: int) : Result<LinkfirePage, ResolveError> option =
    if Outcome.isGoneStatus status then
        if sameHost requestedUrl finalUrl then Some (Ok (PageGone status)) else Some (Error (ClientError status))
    else Outcome.statusError status |> Option.map Error

/// Category stays Timeout for every browser failure during a page load (ADR-35). The detail names the stage and
/// the real exception type and message, so a Playwright timeout reads differently from a DNS or connection failure.
let private stageFailure (stage: LoadStage) (ex: exn) : ResolveError =
    Timeout $"%s{stageName stage} failed (%s{ex.GetType().FullName}): %s{ex.Message}"

let private attempt (stage: LoadStage) (operation: unit -> Task<'a>) : Task<Result<'a, ResolveError>> =
    task {
        try
            let! value = operation ()
            return Ok value
        with ex -> return Error (stageFailure stage ex)
    }

let private installChromium () : int =
    Microsoft.Playwright.Program.Main chromiumInstallArgs

/// One browser per Resolve run, launched on first use, closed by DisposeAsync. Navigations after the first
/// wait pauseMs. Chromium is installed by `install` on first browser use, once per session (ADR-28 superseded).
type Session(pacer: Pacer, logger: Logger, install: unit -> int) =
    let mutable playwright : IPlaywright = null
    let mutable browser : IBrowser = null

    member private _.EnsureBrowser() : Task<Result<IBrowser, string>> =
        task {
            if not (isNull browser) then return Ok browser
            else
                try
                    let! exitCode = Task.Run(fun () -> install ())
                    logger.Emit Info Log.Event.BrowserInstall [ Log.Field.ExitCode, I exitCode ]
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
    member private _.Navigate(current: IBrowser, url: string) : Task<Result<LinkfirePage, ResolveError> * int option> =
        task {
            try
                use! context = current.NewContextAsync()
                use! page = context.NewPageAsync()
                let! navigated = attempt Goto (fun () -> page.GotoAsync(url, PageGotoOptions(Timeout = timeoutMs)))
                match navigated with
                | Error error -> return (Error error, None)
                | Ok response ->
                    let status, finalUrl = if isNull response then 200, url else response.Status, response.Url
                    match statusOutcome url finalUrl status with
                    | Some outcome -> return (outcome, Some status)
                    | None ->
                        let! waited = attempt WaitForSelector (fun () -> page.WaitForSelectorAsync(Catalogue.LinkfireExtraction.serviceSelector, PageWaitForSelectorOptions(Timeout = timeoutMs)))
                        match waited with
                        | Error error -> return (Error error, Some status)
                        | Ok _ ->
                            let! content = attempt ReadContent (fun () -> page.ContentAsync())
                            match content with
                            | Error error -> return (Error error, Some status)
                            | Ok html -> return (extractLinks html, Some status)
            with ex -> return (Error (BrowserUnavailable ex.Message), None)
        }

    member private this.ResolveAsync(number: int, url: string) : Task<Result<LinkfirePage, ResolveError>> =
        task {
            match! this.EnsureBrowser() with
            | Error message -> return Error (BrowserUnavailable message)
            | Ok current ->
                do! pacer.Pace()
                let stopwatch = System.Diagnostics.Stopwatch.StartNew()
                let! (result, status) = this.Navigate(current, url)
                let statusField = match status with Some code -> I code | None -> Null
                logger.Emit Debug Log.Event.ResolveNavigate
                    [ Log.Field.Number, I number; Log.Field.Target, S (Service.name Service.Linkfire); Log.Field.Url, S url
                      Log.Field.ElapsedMs, I (int stopwatch.ElapsedMilliseconds); Log.Field.Status, statusField ]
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

let create (pacer: Pacer) (logger: Logger) : Session = new Session(pacer, logger, installChromium)
