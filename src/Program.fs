module Program

open System
open System.IO
open System.Reflection
open System.Net.Http
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Outcome

[<RequireQualifiedAccess>]
type Command =
    | Discover
    | Resolve

[<RequireQualifiedAccess>]
module Command =
    [<Literal>]
    let private DiscoverName = "discover"

    [<Literal>]
    let private ResolveName = "resolve"

    let name (command: Command) : string =
        match command with
        | Command.Discover -> DiscoverName
        | Command.Resolve -> ResolveName

    /// Case-sensitive. The only place command text becomes a Command.
    let tryParse (text: string) : Result<Command, string> =
        match text with
        | DiscoverName -> Ok Command.Discover
        | ResolveName -> Ok Command.Resolve
        | other -> Error $"unknown command '%s{other}'"

    let usage = $"usage: KassettenWechsler.Linkfire %s{DiscoverName} | %s{ResolveName}"

/// The command, or the lines to print on stderr before exiting 1.
let parseArgs (argv: string array) : Result<Command, string list> =
    match argv with
    | [| text |] -> Command.tryParse text |> Result.mapError (fun message -> [ message; Command.usage ])
    | _ -> Error [ Command.usage ]

let private clock : Clock = { UtcNow = fun () -> DateTimeOffset.UtcNow }

/// The informational version of this build, as set by `-p:Version` in the release workflow. The SDK appends `+<commit>`
/// when it knows the commit; it is kept, because it names the exact build.
let version : string =
    match typeof<Command>.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
    | null -> "unknown"
    | attribute when String.IsNullOrWhiteSpace attribute.InformationalVersion -> "unknown"
    | attribute -> attribute.InformationalVersion

let logRunStart (logger: Logger) (command: Command) : unit =
    logger.Emit Info Log.Event.RunStart [ Log.Field.Command, S (Command.name command); Log.Field.Version, S version ]

let private lookupEnv (name: string) : string option =
    match Environment.GetEnvironmentVariable name with
    | null -> None
    | value -> Some value

let private attempt (body: unit -> Task<'a>) : Task<Result<'a, exn>> =
    task {
        try
            let! value = body ()
            return Ok value
        with ex -> return Error ex
    }

/// The body failed. A disposal failure after a body that succeeded is not Fatal: it travels with the body's value.
type Fatal = { Cause: exn; DisposeError: exn option }

let private disposeFields (disposeError: exn option) : (string * LogValue) list =
    match disposeError with
    | Some dispose -> [ Log.Field.DisposeException, S (dispose.GetType().Name); Log.Field.DisposeMessage, S dispose.Message ]
    | None -> []

let private logFatal (logger: Logger) (fatal: Fatal) : int =
    logger.Emit Warning Log.Event.RunFatal ([ Log.Field.Exception, S (fatal.Cause.GetType().Name); Log.Field.Message, S fatal.Cause.Message ] @ disposeFields fatal.DisposeError)
    1

/// The only catch-all (§6.2). `body` builds the adapters, runs the pipeline and disposes the adapters. An exception from
/// any of them, or a Fatal it returns, is logged as run.fatal and exits 1. An outcome keeps its exit code even when the
/// browser close failed afterwards, because exit 1 promises that nothing was written; run.end is then a Warning.
let guarded (logger: Logger) (body: unit -> Task<Result<RunOutcome * exn option, Fatal>>) : Task<int> =
    task {
        let! attempted = attempt body
        match attempted with
        | Ok (Ok (outcome, disposeError)) ->
            let code = exitCode outcome
            let reason =
                match outcome with
                | InfraFailure message -> [ Log.Field.Reason, S message ]
                | _ -> []
            let level =
                match disposeError with
                | Some _ -> Warning
                | None -> Info
            logger.Emit level Log.Event.RunEnd ([ Log.Field.Outcome, S (name outcome); Log.Field.Exit, I code ] @ reason @ disposeFields disposeError)
            return code
        | Ok (Error fatal) -> return logFatal logger fatal
        | Error cause -> return logFatal logger { Cause = cause; DisposeError = None }
    }

/// Reads and parses the blacklist file. A missing or unreadable file is an error, never an empty blacklist: crawling
/// without it would fail on the specials' duplicate numbers or keep episodes that were meant to be left out (ADR-66).
let loadBlacklist (path: string) : Task<Result<Set<string>, string>> =
    task {
        try
            let! content = File.ReadAllTextAsync path
            return Ok (Catalogue.TkkgCatalogue.parseBlacklist content)
        with ex -> return Error $"blacklist %s{path} could not be read: %s{ex.Message}"
    }

/// The blacklist is read before anything is fetched.
let private runDiscover (blacklistPath: string) (store: GitHubStore) (youtube: YouTubeMusicLookup) (logger: Logger) : Task<RunOutcome> =
    task {
        match! loadBlacklist blacklistPath with
        | Error message -> return InfraFailure message
        | Ok blacklist ->
            logger.Emit Info Log.Event.DiscoverBlacklist [ Log.Field.Path, S blacklistPath; Log.Field.Count, I blacklist.Count ]
            use http = new HttpClient(Timeout = Config.requestTimeout)
            let ports : DiscoverPorts = { FetchPage = Adapters.TkkgHttp.fetchPage http; Store = store; YouTube = youtube; Clock = clock; Log = logger }
            return! Pipelines.Discover.run blacklist ports
    }

/// Not `use`: in `task`, FSharp.Core drops a DisposeAsync that faults (only a synchronous throw escapes), which would hide
/// a failed browser close. This awaits the disposal on every path and reports its failure next to the body's result,
/// never in place of it.
let private usingAsync (resource: #IAsyncDisposable) (body: unit -> Task<'a>) : Task<Result<'a * exn option, Fatal>> =
    task {
        let! result = attempt body
        let! disposal = attempt (fun () -> task { do! resource.DisposeAsync() })
        let disposeError =
            match disposal with
            | Ok () -> None
            | Error dispose -> Some dispose
        return
            match result with
            | Ok value -> Ok (value, disposeError)
            | Error cause -> Error { Cause = cause; DisposeError = disposeError }
    }

/// Generic over the session so tests can pass one whose disposal fails; the program passes a LinkfireBrowser.Session.
let runResolve<'session when 'session :> IAsyncDisposable>
    (openSession: unit -> 'session) (resolverOf: 'session -> LinkfireResolver) (settings: Pipelines.Resolve.Settings)
    (store: GitHubStore) (youtube: YouTubeMusicLookup) (logger: Logger) : Task<Result<RunOutcome * exn option, Fatal>> =
    task {
        let session = openSession ()
        return!
            usingAsync session (fun () ->
                let ports : ResolvePorts = { Store = store; Resolver = resolverOf session; YouTube = youtube; Clock = clock; Log = logger }
                Pipelines.Resolve.run settings ports)
    }

let private runCommand (command: Command) (config: Config.AppConfig) (logger: Logger) () : Task<Result<RunOutcome * exn option, Fatal>> =
    task {
        use handler = new SocketsHttpHandler()
        let store = Adapters.GitHubStore.create config.GitHub (handler :> HttpMessageHandler) logger
        use youtubeHandler = Adapters.YouTubeMusicHttp.createHandler ()
        use youtubeClient = Adapters.YouTubeMusicHttp.createClient youtubeHandler
        let pacer = Adapters.Pacer.create config.LinkfirePauseMs
        let youtube = Adapters.YouTubeMusicHttp.create youtubeClient pacer logger
        match command with
        | Command.Discover ->
            let! outcome = runDiscover config.BlacklistPath store youtube logger
            return Ok (outcome, None)
        | Command.Resolve ->
            let settings : Pipelines.Resolve.Settings = { RecheckDays = config.RecheckDays; MaxRecords = config.MaxRecords }
            return! runResolve (fun () -> Adapters.LinkfireBrowser.create pacer logger) _.Resolver settings store youtube logger
    }

let private run (command: Command) : Task<int> =
    task {
        match Config.load lookupEnv with
        | Error errors ->
            let logger = Adapters.ConsoleLogger.create Info
            logger.Emit Warning Log.Event.ConfigError [ Log.Field.Errors, S (joinErrors errors) ]
            return 1
        | Ok config ->
            let logger = Adapters.ConsoleLogger.create config.LogLevel
            logRunStart logger command
            return! guarded logger (runCommand command config logger)
    }

[<EntryPoint>]
let main argv =
    match parseArgs argv with
    | Ok command -> (run command).GetAwaiter().GetResult()
    | Error lines ->
        lines |> List.iter (eprintfn "%s")
        1
