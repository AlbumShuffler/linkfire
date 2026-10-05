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

/// One browser per Resolve run, launched on first use, closed by DisposeAsync. Navigations after the first
/// wait pauseMs. Playwright binaries are installed at deploy time, not here.
type Session(pauseMs: int) =
    let mutable playwright : IPlaywright = null
    let mutable browser : IBrowser = null
    let mutable navigations = 0

    member private _.EnsureBrowser() : Task<Result<IBrowser, string>> =
        task {
            if not (isNull browser) then return Ok browser
            else
                try
                    let! pw = Playwright.CreateAsync()
                    playwright <- pw
                    let! launched = pw.Chromium.LaunchAsync(BrowserTypeLaunchOptions(Headless = true))
                    browser <- launched
                    return Ok launched
                with ex -> return Error ex.Message
        }

    member private _.Navigate(current: IBrowser, url: string) : Task<Result<ProviderLinks, ResolveError>> =
        task {
            try
                use! context = current.NewContextAsync()
                use! page = context.NewPageAsync()
                try
                    let! response = page.GotoAsync(url, PageGotoOptions(Timeout = timeoutMs))
                    let status = if isNull response then 200 else response.Status
                    if status = 401 || status = 403 || status = 429 then return Error (Blocked status)
                    elif status >= 500 then return Error (ServerError status)
                    elif status >= 400 then return Error (ClientError status)
                    else
                        let! _ = page.WaitForSelectorAsync(serviceSelector, PageWaitForSelectorOptions(Timeout = timeoutMs))
                        let! html = page.ContentAsync()
                        return extractLinks html
                with _ -> return Error Timeout
            with ex -> return Error (BrowserUnavailable ex.Message)
        }

    member private this.ResolveAsync(url: string) : Task<Result<ProviderLinks, ResolveError>> =
        task {
            match! this.EnsureBrowser() with
            | Error message -> return Error (BrowserUnavailable message)
            | Ok current ->
                if navigations > 0 then do! Task.Delay(pauseMs)
                navigations <- navigations + 1
                return! this.Navigate(current, url)
        }

    member this.Resolver : LinkfireResolver = { Resolve = fun url -> this.ResolveAsync url }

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

let create (pauseMs: int) : Session = new Session(pauseMs)
