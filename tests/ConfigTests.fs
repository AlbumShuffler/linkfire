module ConfigTests

open FsUnit.Xunit
open Xunit
open Ports
open Config

let private env (pairs: (string * string) list) : string -> string option =
    let map = Map.ofList pairs
    fun name -> Map.tryFind name map

let private valid = [ "GITHUB_TOKEN", "ghp_super_secret"; "GITHUB_REPO", "owner/records" ]

let private expectOk (result: Result<AppConfig, string list>) : AppConfig =
    match result with
    | Ok config -> config
    | Error errors -> failwith $"expected Ok but got %A{errors}"

let private errorsOf (result: Result<AppConfig, string list>) : string list =
    match result with
    | Error errors -> errors
    | Ok _ -> []

[<Fact>]
let ``defaults are applied`` () =
    let config = load (env valid) |> expectOk

    config.GitHub.Path |> should equal "data/records.json"
    config.GitHub.Ref |> should equal "main"
    config.GitHub.Repo.ToString() |> should equal "owner/records"
    config.LogLevel |> should equal Info
    config.LinkfirePauseMs |> should equal 60000
    config.BlacklistPath |> should equal "config/blacklist.txt"
    config.RecheckDays |> should equal 7
    config.MaxRecords |> should equal 30

[<Fact>]
let ``blacklist path is read from LINKFIRE_BLACKLIST_PATH`` () =
    let config = load (env (valid @ [ "LINKFIRE_BLACKLIST_PATH", "/etc/linkfire/blacklist.txt" ])) |> expectOk

    config.BlacklistPath |> should equal "/etc/linkfire/blacklist.txt"

[<Fact>]
let ``data path and branch are read from their own variables`` () =
    let config = load (env (valid @ [ "LINKFIRE_DATA_PATH", "records.json"; "LINKFIRE_DATA_BRANCH", "store" ])) |> expectOk

    config.GitHub.Path |> should equal "records.json"
    config.GitHub.Ref |> should equal "store"

[<Fact>]
let ``GITHUB_PATH and GITHUB_REF as set by the Actions runner are ignored`` () =
    let runner = [ "GITHUB_PATH", "/home/runner/work/_temp/_runner_file_commands/add_path_1"; "GITHUB_REF", "refs/heads/main" ]

    let config = load (env (valid @ runner)) |> expectOk

    config.GitHub.Path |> should equal "data/records.json"
    config.GitHub.Ref |> should equal "main"

[<Fact>]
let ``a missing token is reported`` () =
    load (env [ "GITHUB_REPO", "owner/records" ]) |> errorsOf |> should equal [ "GITHUB_TOKEN is required" ]

[<Fact>]
let ``all problems are collected at once`` () =
    load (env []) |> errorsOf |> should haveLength 2

[<Fact>]
let ``a malformed repository is reported`` () =
    for repo in [ "owner"; "a/b/c"; "own er/records"; "owner/.."; "/records" ] do
        load (env [ "GITHUB_TOKEN", "t"; "GITHUB_REPO", repo ]) |> errorsOf |> should haveLength 1

[<Fact>]
let ``log level accepts info and debug only`` () =
    load (env (valid @ [ "LOG_LEVEL", "debug" ])) |> expectOk |> _.LogLevel |> should equal Debug
    load (env (valid @ [ "LOG_LEVEL", "trace" ])) |> errorsOf |> should haveLength 1

[<Fact>]
let ``pause must be a non-negative integer`` () =
    load (env (valid @ [ "LINKFIRE_PAUSE_MS", "soon" ])) |> errorsOf |> should haveLength 1
    load (env (valid @ [ "LINKFIRE_PAUSE_MS", "-1" ])) |> errorsOf |> should haveLength 1

let private recheckDaysOf (text: string) : Result<AppConfig, string list> = load (env (valid @ [ "LINKFIRE_RECHECK_DAYS", text ]))

[<Fact>]
let ``recheck days accepts whole days from 0 to 365, trimmed, and an empty value means the default`` () =
    recheckDaysOf "0" |> expectOk |> _.RecheckDays |> should equal 0
    recheckDaysOf "365" |> expectOk |> _.RecheckDays |> should equal 365
    recheckDaysOf " 3 " |> expectOk |> _.RecheckDays |> should equal 3
    recheckDaysOf "" |> expectOk |> _.RecheckDays |> should equal 7

[<Fact>]
let ``recheck days outside the range or not plain digits is one error`` () =
    for text in [ "366"; "-1"; "+7"; "7.5"; "seven" ] do
        recheckDaysOf text |> errorsOf |> should equal [ "LINKFIRE_RECHECK_DAYS must be an integer from 0 to 365" ]

let private maxRecordsOf (text: string) : Result<AppConfig, string list> = load (env (valid @ [ "LINKFIRE_MAX_RECORDS", text ]))

[<Fact>]
let ``max records accepts whole numbers from 1 to 500, trimmed, and an empty value means the default`` () =
    maxRecordsOf "1" |> expectOk |> _.MaxRecords |> should equal 1
    maxRecordsOf "500" |> expectOk |> _.MaxRecords |> should equal 500
    maxRecordsOf " 12 " |> expectOk |> _.MaxRecords |> should equal 12
    maxRecordsOf "" |> expectOk |> _.MaxRecords |> should equal 30

[<Fact>]
let ``max records outside the range or not plain digits is one error`` () =
    for text in [ "0"; "501"; "-1"; "+5"; "5.5"; "many" ] do
        maxRecordsOf text |> errorsOf |> should equal [ "LINKFIRE_MAX_RECORDS must be an integer from 1 to 500" ]

[<Fact>]
let ``a bad max records is reported together with the other errors`` () =
    load (env (valid @ [ "LINKFIRE_MAX_RECORDS", "0"; "LINKFIRE_RECHECK_DAYS", "seven"; "LINKFIRE_PAUSE_MS", "soon" ]))
    |> errorsOf
    |> should haveLength 3

[<Fact>]
let ``a bad recheck days and a bad pause are both reported`` () =
    load (env (valid @ [ "LINKFIRE_RECHECK_DAYS", "seven"; "LINKFIRE_PAUSE_MS", "soon" ])) |> errorsOf |> should haveLength 2

[<Fact>]
let ``the token is redacted when printed`` () =
    let config = load (env valid) |> expectOk

    Assert.DoesNotContain("ghp_super_secret", config.GitHub.Token.ToString())
    Assert.DoesNotContain("ghp_super_secret", sprintf "%A" config.GitHub)
    Assert.DoesNotContain("ghp_super_secret", sprintf "%O" config.GitHub.Token)

[<Fact>]
let ``parseRepo accepts owner and name only`` () =
    Expect.equal (Ok "owner/records") (parseRepo "owner/records" |> Result.map string)
    parseRepo "owner/records/extra" |> Result.isError |> should equal true
