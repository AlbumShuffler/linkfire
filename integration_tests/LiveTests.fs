module IntegrationTests.LiveTests

open System
open System.Net.Http
open System.Threading.Tasks
open Xunit
open KassettenWechsler.Linkfire
open Ports
open IntegrationTests.LiveSupport

let private crawlTimeoutMs = 180000
let private resolveTimeoutMs = 60000

/// Pages the shared crawl attempted, in order.
let private crawledPages = ResizeArray<Catalogue.TkkgCatalogue.PageReport>()

/// The repository's config/blacklist.txt, the file the workflows use, found by walking up from the test binaries.
let private shippedBlacklistPath () : string =
    let rec up (dir: IO.DirectoryInfo) =
        if isNull dir then failwith "config/blacklist.txt not found above the test binaries"
        else
            let candidate = IO.Path.Combine(dir.FullName, "config", "blacklist.txt")
            if IO.File.Exists candidate then candidate else up dir.Parent
    up (IO.DirectoryInfo AppContext.BaseDirectory)

/// One crawl per test run, shared by both tests so tkkg.de is fetched once. Forced only after requireLive.
let private crawlOnce : Lazy<Task<Result<CandidateRecord list, string list>>> =
    lazy (
        task {
            match! Program.loadBlacklist (shippedBlacklistPath ()) with
            | Error message -> return Error [ message ]
            | Ok blacklist ->
                use client = new HttpClient(Timeout = TimeSpan.FromSeconds 30.0)
                return! Catalogue.TkkgCatalogue.crawlObserved blacklist (fun () -> DateTimeOffset.UtcNow) crawledPages.Add (Adapters.TkkgHttp.fetchPage client)
        })

let private crawlErrorText (errors: string list) : string =
    let joined = String.concat "; " errors
    $"catalogue crawl failed: %s{joined}"

let private silentLogger : Logger = { Emit = fun _ _ _ -> () }

let private resolveOnce (number: int) (url: string) : Task<Result<LinkfirePage, ResolveError>> =
    task {
        let session = Adapters.LinkfireBrowser.create (Adapters.Pacer.create 0) silentLogger
        let! attempt =
            task {
                try
                    let! resolved = within resolveTimeoutMs "Linkfire resolve" (session.Resolver.Resolve number url)
                    return Ok resolved
                with ex -> return Error ex
            }
        do! (session :> IAsyncDisposable).DisposeAsync().AsTask()
        match attempt with
        | Ok resolved -> return resolved
        | Error ex -> return raise ex
    }

[<Fact>]
let ``tkkg catalogue crawl returns a structurally valid catalogue`` () : Task =
    task {
        requireLive ()
        let! result = within crawlTimeoutMs "catalogue crawl" crawlOnce.Value
        match result with
        | Error errors -> failwith (crawlErrorText errors)
        | Ok entries ->
            Assert.NotEmpty entries
            let violations =
                entries
                |> List.collect (fun (e: CandidateRecord) ->
                    [ if String.IsNullOrWhiteSpace e.Title then $"entry %i{e.Number}: blank title"
                      if String.IsNullOrWhiteSpace e.Description then $"entry %i{e.Number}: blank description"
                      if e.Number < 1 || e.Number > 9999 then $"entry %i{e.Number}: number outside 1..9999"
                      if e.LinkfireUrl.IsNone && Core.Providers.isEmpty e.Links then
                          $"entry %i{e.Number}: no Linkfire or provider link" ])
            Assert.True(violations.IsEmpty, String.concat "; " violations)
            // A crawl that stops after one page would make discover delete every record from the later pages.
            let pagesWithEntries = crawledPages |> Seq.filter (fun p -> p.Entries > 0) |> Seq.length
            Assert.True(pagesWithEntries >= 2, $"only %i{pagesWithEntries} catalogue page(s) had entries; the crawl stopped early")
    }

[<Fact>]
let ``linkfire page resolves to at least one recognised provider link`` () : Task =
    task {
        requireLive ()
        let! result = within crawlTimeoutMs "catalogue crawl" crawlOnce.Value
        let entry =
            match result with
            | Error errors -> failwith (crawlErrorText errors)
            | Ok entries ->
                match entries |> List.tryFind (fun e -> e.LinkfireUrl.IsSome) with
                | Some e -> e
                | None -> failwith "catalogue crawl returned no Linkfire-sourced entry"
        let url = entry.LinkfireUrl.Value

        let! resolved = resolveOnce entry.Number url
        match resolved with
        | Error error ->
            let detail = Outcome.resolveErrorDetail error |> Option.defaultValue ""
            failwith $"Linkfire resolve failed for %s{url}: %s{Outcome.resolveErrorText error} %s{detail}"
        | Ok (PageGone status) -> failwith $"Linkfire page %s{url} is gone (HTTP %i{status})"
        | Ok (PageLinks links) ->
            let urls = Core.Providers.all |> List.choose (fun s -> s.Url links)
            Assert.NotEmpty urls
            let unrecognised = urls |> List.filter (fun u -> Core.Providers.isEmpty (Core.Providers.classify [ u ]))
            let unrecognisedText = String.concat ", " unrecognised
            Assert.True(unrecognised.IsEmpty, $"unrecognised provider URL(s) from %s{url}: %s{unrecognisedText}")
    }
