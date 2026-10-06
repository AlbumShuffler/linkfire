module Program

open System
open System.Net.Http
open System.Threading.Tasks
open KassettenWechsler.Linkfire
open Ports
open Outcome

let private usage = "usage: KassettenWechsler.Linkfire discover | resolve"

let private clock : Clock = { UtcNow = fun () -> DateTimeOffset.UtcNow }

let private lookupEnv (name: string) : string option =
    match Environment.GetEnvironmentVariable name with
    | null -> None
    | value -> Some value

let private runDiscover (store: GitHubStore) (youtube: YouTubeMusicLookup) (logger: Logger) : Task<Result<RunOutcome, exn>> =
    task {
        use http = new HttpClient(Timeout = TimeSpan.FromSeconds 30.0)
        let ports : DiscoverPorts = { FetchPage = Adapters.TkkgHttp.fetchPage http; Store = store; YouTube = youtube; Clock = clock; Log = logger }
        try
            let! outcome = Pipelines.Discover.run ports
            return Ok outcome
        with ex -> return Error ex
    }

let private runResolve (store: GitHubStore) (pacer: Adapters.Pacer.Pacer) (youtube: YouTubeMusicLookup) (logger: Logger) : Task<Result<RunOutcome, exn>> =
    task {
        let session = Adapters.LinkfireBrowser.create pacer logger
        let! result =
            task {
                try
                    let ports : ResolvePorts = { Store = store; Resolver = session.Resolver; YouTube = youtube; Clock = clock; Log = logger }
                    let! outcome = Pipelines.Resolve.run ports
                    return Ok outcome
                with ex -> return Error ex
            }
        do! (session :> IAsyncDisposable).DisposeAsync().AsTask()
        return result
    }

let private run (command: string) : Task<int> =
    task {
        match Config.load command lookupEnv with
        | Error errors ->
            let logger = Adapters.ConsoleLogger.create Info
            logger.Emit Warning "config.error" [ "errors", S (String.Join("; ", errors)) ]
            return 1
        | Ok config ->
            let logger = Adapters.ConsoleLogger.create config.LogLevel
            logger.Emit Info "run.start" [ "command", S command ]
            use handler = new SocketsHttpHandler()
            let store = Adapters.GitHubStore.create config.GitHub (handler :> HttpMessageHandler) logger
            use youtubeHandler = Adapters.YouTubeMusicHttp.createHandler ()
            use youtubeClient = Adapters.YouTubeMusicHttp.createClient youtubeHandler
            let pacer = Adapters.Pacer.create config.LinkfirePauseMs
            let youtube = Adapters.YouTubeMusicHttp.create youtubeClient pacer logger
            let! result =
                if command = "discover" then runDiscover store youtube logger
                else runResolve store pacer youtube logger
            match result with
            | Ok outcome ->
                let code = exitCode outcome
                let reason =
                    match outcome with
                    | InfraFailure message -> [ "reason", S message ]
                    | _ -> []
                logger.Emit Info "run.end" ([ "outcome", S (name outcome); "exit", I code ] @ reason)
                return code
            | Error ex ->
                logger.Emit Warning "run.fatal" [ "exception", S (ex.GetType().Name); "message", S ex.Message ]
                return 1
    }

[<EntryPoint>]
let main argv =
    match argv with
    | [| "discover" |] -> (run "discover").GetAwaiter().GetResult()
    | [| "resolve" |] -> (run "resolve").GetAwaiter().GetResult()
    | _ ->
        eprintfn "%s" usage
        1
