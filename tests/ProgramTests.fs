module ProgramTests

open System
open System.Threading.Tasks
open FsUnit.Xunit
open Microsoft.FSharp.Reflection
open Xunit
open Ports
open Outcome
open TestSupport
open Program

let private usage = "usage: KassettenWechsler.Linkfire discover | resolve"

let private allCommands : Command list =
    FSharpType.GetUnionCases typeof<Command>
    |> Array.map (fun case -> FSharpValue.MakeUnion(case, [||]) :?> Command)
    |> List.ofArray

[<Fact>]
let ``command text parses case-sensitively to exactly discover and resolve`` () =
    Expect.equal (Ok Command.Discover) (Command.tryParse "discover")
    Expect.equal (Ok Command.Resolve) (Command.tryParse "resolve")
    for text in [ "Resolve"; "DISCOVER"; ""; " resolve"; "frobnicate" ] do
        Command.tryParse text |> Result.isError |> should equal true

[<Fact>]
let ``an unknown command error names the command`` () =
    Expect.equal (Error "unknown command 'frobnicate'") (Command.tryParse "frobnicate")

[<Fact>]
let ``each command's log name round-trips through the parser`` () =
    Command.name Command.Discover |> should equal "discover"
    Command.name Command.Resolve |> should equal "resolve"
    List.isEmpty allCommands |> should equal false
    for command in allCommands do
        Expect.equal (Ok command) (Command.tryParse (Command.name command))

[<Fact>]
let ``an unknown command is printed with the usage line`` () =
    Expect.equal (Error [ "unknown command 'frobnicate'"; usage ]) (parseArgs [| "frobnicate" |])

[<Fact>]
let ``no argument or more than one argument prints only the usage line`` () =
    Expect.equal (Error [ usage ]) (parseArgs [||])
    Expect.equal (Error [ usage ]) (parseArgs [| "discover"; "resolve" |])
    Expect.equal (Ok Command.Resolve) (parseArgs [| "resolve" |])


// The catch-all, driven through the real Resolve body with a session that needs no browser.

type private FakeSession(dispose: unit -> ValueTask) =
    member val Disposed = false with get, set
    interface IAsyncDisposable with
        member this.DisposeAsync() =
            this.Disposed <- true
            dispose ()

let private disposesCleanly () = ValueTask.CompletedTask

let private noResolver : LinkfireResolver =
    { Resolve = fun _ _ -> failwith "Linkfire must not be called in this test" }

let private emptyStore : GitHubStore =
    (fakeStore (Ok { Records = []; BaseSha = "base-1" }) (fun _ -> Ok "unused")).Store

let private runGuardedResolve (store: GitHubStore) (openSession: unit -> FakeSession) : int * LogEntry list =
    let logger, events = collectingLogger ()
    let code = (guarded logger (fun () -> runResolve openSession (fun _ -> noResolver) { RecheckDays = 7; MaxRecords = 30 } store noYouTube logger)).Result
    code, events () |> List.filter (fun e -> e.Event = Log.Event.RunEnd || e.Event = Log.Event.RunFatal)

let private fatal (ex: exn) : LogEntry =
    { Lvl = Warning; Event = Log.Event.RunFatal; Fields = [ Log.Field.Exception, S (ex.GetType().Name); Log.Field.Message, S ex.Message ] }

let private failingDisposals (failure: exn) : (unit -> ValueTask) list =
    let faultedNow () = ValueTask(Task.FromException failure)
    let faultedLater () =
        ValueTask(task {
            do! Task.Yield()
            raise failure
        } :> Task)
    let throwsNow () : ValueTask = raise failure
    [ faultedNow; faultedLater; throwsNow ]

[<Fact>]
let ``run.start carries the command and a non-empty version`` () =
    let logger, events = collectingLogger ()

    logRunStart logger Command.Resolve

    let start = events () |> List.exactlyOne
    start.Event |> should equal Log.Event.RunStart
    start.Fields |> List.contains (Log.Field.Command, S "resolve") |> should equal true
    match start.Fields |> List.tryFind (fun (name, _) -> name = Log.Field.Version) with
    | Some (_, S text) -> String.IsNullOrWhiteSpace text |> should equal false
    | other -> failwith $"expected a version string, got %A{other}"
    version |> should not' (equal "unknown")

[<Fact>]
let ``a normal run disposes the session and logs run.end with the outcome's exit code`` () =
    let session = new FakeSession(disposesCleanly)

    let code, ends = runGuardedResolve emptyStore (fun () -> session)

    code |> should equal 0
    session.Disposed |> should equal true
    ends |> should equal [ { Lvl = Info; Event = Log.Event.RunEnd; Fields = [ Log.Field.Outcome, S "clean_noop"; Log.Field.Exit, I 0 ] } ]

[<Fact>]
let ``a session whose disposal fails after the pipeline returned keeps the outcome and logs run.end as a warning`` () =
    let failure = InvalidOperationException "browser close failed"
    for dispose in failingDisposals failure do
        let session = new FakeSession(dispose)

        let code, ends = runGuardedResolve emptyStore (fun () -> session)

        code |> should equal 0
        session.Disposed |> should equal true
        ends |> should equal [
            { Lvl = Warning
              Event = Log.Event.RunEnd
              Fields =
                [ Log.Field.Outcome, S "clean_noop"
                  Log.Field.Exit, I 0
                  Log.Field.DisposeException, S "InvalidOperationException"
                  Log.Field.DisposeMessage, S "browser close failed" ] } ]

[<Fact>]
let ``a session that cannot be opened ends the run as run.fatal with exit 1`` () =
    let failure = InvalidOperationException "browser launch failed"

    let code, ends = runGuardedResolve emptyStore (fun () -> raise failure)

    code |> should equal 1
    ends |> should equal [ fatal failure ]

[<Fact>]
let ``a pipeline exception still disposes the session and ends the run as run.fatal with exit 1`` () =
    let failure = InvalidOperationException "store exploded"
    let throwingStore : GitHubStore = { emptyStore with Read = fun () -> raise failure }
    let session = new FakeSession(disposesCleanly)

    let code, ends = runGuardedResolve throwingStore (fun () -> session)

    code |> should equal 1
    session.Disposed |> should equal true
    ends |> should equal [ fatal failure ]

[<Fact>]
let ``a pipeline exception stays primary when disposal also fails, and the disposal failure is added to the same run.fatal`` () =
    let failure = InvalidOperationException "store exploded"
    let disposeFailure = TimeoutException "browser close failed"
    let throwingStore : GitHubStore = { emptyStore with Read = fun () -> raise failure }
    for dispose in failingDisposals disposeFailure do
        let session = new FakeSession(dispose)

        let code, ends = runGuardedResolve throwingStore (fun () -> session)

        code |> should equal 1
        session.Disposed |> should equal true
        ends |> should equal [
            { Lvl = Warning
              Event = Log.Event.RunFatal
              Fields =
                [ Log.Field.Exception, S "InvalidOperationException"
                  Log.Field.Message, S "store exploded"
                  Log.Field.DisposeException, S "TimeoutException"
                  Log.Field.DisposeMessage, S "browser close failed" ] } ]


// guarded's run.end path, driven by a body that returns a canned result.

let private runGuardedWith (ended: Result<RunOutcome * exn option, Fatal>) : int * LogEntry list =
    let logger, events = collectingLogger ()
    let code = (guarded logger (fun () -> Task.FromResult ended)).Result
    code, events ()

/// Every outcome, its exit code and its run.end fields, written out rather than computed so the contract is pinned.
let private endings : (RunOutcome * int * (string * LogValue) list) list =
    [ Pushed "commit-1", 0, [ Log.Field.Outcome, S "pushed"; Log.Field.Exit, I 0 ]
      CleanNoOp, 0, [ Log.Field.Outcome, S "clean_noop"; Log.Field.Exit, I 0 ]
      InfraFailure "records file not found", 1, [ Log.Field.Outcome, S "infra_failure"; Log.Field.Exit, I 1; Log.Field.Reason, S "records file not found" ]
      StoppedPushed ("commit-2", Blocked 429), 2, [ Log.Field.Outcome, S "stopped_pushed"; Log.Field.Exit, I 2 ]
      StoppedFirst (Timeout "navigation timed out"), 3, [ Log.Field.Outcome, S "stopped_first"; Log.Field.Exit, I 3 ] ]

[<Fact>]
let ``the run.end cases cover every outcome`` () =
    let caseName (outcome: RunOutcome) = (fst (FSharpValue.GetUnionFields(outcome, typeof<RunOutcome>))).Name
    let covered = endings |> List.map (fun (outcome, _, _) -> caseName outcome) |> Set.ofList
    let all = FSharpType.GetUnionCases typeof<RunOutcome> |> Array.map _.Name |> Set.ofArray
    Expect.equal all covered

[<Fact>]
let ``each outcome exits with its own code and logs one run.end at info`` () =
    for outcome, code, fields in endings do
        Expect.equal (code, [ { Lvl = Info; Event = Log.Event.RunEnd; Fields = fields } ]) (runGuardedWith (Ok (outcome, None)))

[<Fact>]
let ``a disposal failure after an outcome keeps the outcome's exit code and adds the disposal to a warning run.end`` () =
    let dispose : exn = TimeoutException "browser close failed"
    let disposeFields = [ Log.Field.DisposeException, S "TimeoutException"; Log.Field.DisposeMessage, S "browser close failed" ]
    for outcome, code, fields in endings do
        Expect.equal
            (code, [ { Lvl = Warning; Event = Log.Event.RunEnd; Fields = fields @ disposeFields } ])
            (runGuardedWith (Ok (outcome, Some dispose)))

[<Fact>]
let ``loadBlacklist reads and parses the file`` () =
    let path = IO.Path.GetTempFileName()
    try
        IO.File.WriteAllText(path, "# comment\nDie Weihnachtsgeiseln\n")
        Expect.equal (Ok (set [ "Die Weihnachtsgeiseln" ])) (loadBlacklist path).Result
    finally IO.File.Delete path

[<Fact>]
let ``a missing blacklist file is an error that names the path, not an empty blacklist`` () =
    let path = IO.Path.Combine(IO.Path.GetTempPath(), $"missing-blacklist-%s{Guid.NewGuid().ToString()}.txt")
    match (loadBlacklist path).Result with
    | Error message -> message |> should startWith $"blacklist %s{path} could not be read: "
    | Ok _ -> failwith "a missing blacklist file must be an error"
