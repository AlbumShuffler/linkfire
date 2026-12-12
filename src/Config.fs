module Config

open System
open System.Globalization
open System.Text.RegularExpressions
open Ports

[<Literal>]
let private RedactedSecret = "Secret(<redacted>)"

/// A credential. Its text is only reachable through pattern matching; ToString never reveals it.
[<StructuredFormatDisplay(RedactedSecret)>]
type Secret =
    | Secret of string
    override _.ToString() = RedactedSecret

/// A validated owner/name pair. Only `parseRepo` creates one.
type RepoRef =
    | RepoRef of owner: string * name: string
    override this.ToString() =
        match this with
        | RepoRef (owner, name) -> $"%s{owner}/%s{name}"

type GitHubConfig = {
    Token : Secret
    Repo  : RepoRef
    Path  : string
    Ref   : string
}

type AppConfig = {
    GitHub          : GitHubConfig
    LogLevel        : Level
    LinkfirePauseMs : int
    BlacklistPath   : string
    RecheckDays     : int
    MaxRecords      : int
}

let private ownerPattern = Regex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant)
let private namePattern = Regex(@"^[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)

/// Names of the environment variables `load` reads.
module Env =
    [<Literal>]
    let GitHubToken = "GITHUB_TOKEN"

    [<Literal>]
    let GitHubRepo = "GITHUB_REPO"

    /// Not GITHUB_PATH: the GitHub Actions runner sets that name for its own use, and a workflow cannot override it.
    [<Literal>]
    let DataPath = "LINKFIRE_DATA_PATH"

    /// Not GITHUB_REF: the GitHub Actions runner sets that name to the ref of the run, and a workflow cannot override it.
    [<Literal>]
    let DataBranch = "LINKFIRE_DATA_BRANCH"

    [<Literal>]
    let LogLevel = "LOG_LEVEL"

    [<Literal>]
    let LinkfirePauseMs = "LINKFIRE_PAUSE_MS"

    [<Literal>]
    let BlacklistPath = "LINKFIRE_BLACKLIST_PATH"

    [<Literal>]
    let RecheckDays = "LINKFIRE_RECHECK_DAYS"

    [<Literal>]
    let MaxRecords = "LINKFIRE_MAX_RECORDS"

let private defaultPath = "data/records.json"
let private defaultBranch = "main"
/// Relative to the working directory: the repository root for local runs, or the release archive root, where the
/// data repository's workflows run the program (ADR-66, ADR-68).
let private defaultBlacklistPath = "config/blacklist.txt"
let private defaultLogLevel = Info
let private selectableLevels = [ Info; Debug ]

/// The HTTP and browser timeout of every external request (ADR-26).
let requestTimeout = TimeSpan.FromSeconds 30.0

let parseRepo (text: string) : Result<RepoRef, string> =
    match text.Split '/' with
    | [| owner; name |] when ownerPattern.IsMatch owner && namePattern.IsMatch name && name <> "." && name <> ".." ->
        Ok (RepoRef (owner, name))
    | _ -> Error $"%s{Env.GitHubRepo} must be 'owner/name'"

let private parseLogLevel (text: string) : Result<Level, string> =
    match selectableLevels |> List.tryFind (fun level -> Log.levelName level = text.ToLowerInvariant()) with
    | Some level -> Ok level
    | None -> Error $"%s{Env.LogLevel} must be '%s{Log.levelName Info}' or '%s{Log.levelName Debug}'"

let private defaultLinkfirePauseMs = 60000

let private parsePauseMs (text: string) : Result<int, string> =
    match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
    | true, value when value >= 0 -> Ok value
    | _ -> Error $"%s{Env.LinkfirePauseMs} must be a non-negative integer"

let private defaultRecheckDays = 7
let private maxRecheckDays = 365

/// Digits only: no sign, no decimals (ADR-69).
let private parseRecheckDays (text: string) : Result<int, string> =
    match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
    | true, value when value >= 0 && value <= maxRecheckDays -> Ok value
    | _ -> Error $"%s{Env.RecheckDays} must be an integer from 0 to %i{maxRecheckDays}"

let private defaultMaxRecords = 30
let private minMaxRecords = 1
let private maxMaxRecords = 500

/// Digits only: no sign, no decimals (ADR-71).
let private parseMaxRecords (text: string) : Result<int, string> =
    match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
    | true, value when value >= minMaxRecords && value <= maxMaxRecords -> Ok value
    | _ -> Error $"%s{Env.MaxRecords} must be an integer from %i{minMaxRecords} to %i{maxMaxRecords}"

let private errorsOf (result: Result<'a, string>) : string list =
    match result with
    | Ok _ -> []
    | Error e -> [ e ]

/// Pure: reads settings through the lookup function. Every problem is collected; nothing is read from the environment here.
/// LINKFIRE_PAUSE_MS, LINKFIRE_RECHECK_DAYS and LINKFIRE_MAX_RECORDS are validated for both commands: an invalid value is
/// an error, never a silent default.
let load (lookup: string -> string option) : Result<AppConfig, string list> =
    let setting (name: string) = lookup name |> Option.map _.Trim() |> Option.filter (fun v -> v <> "")
    let withDefault (name: string) (fallback: string) = setting name |> Option.defaultValue fallback
    let required (name: string) = setting name |> Option.map Ok |> Option.defaultValue (Error $"%s{name} is required")

    let token = required Env.GitHubToken |> Result.map Secret
    let repo = required Env.GitHubRepo |> Result.bind parseRepo
    let path = Ok (withDefault Env.DataPath defaultPath)
    let gitRef = Ok (withDefault Env.DataBranch defaultBranch)
    let level = parseLogLevel (withDefault Env.LogLevel (Log.levelName defaultLogLevel))
    let pause = parsePauseMs (withDefault Env.LinkfirePauseMs (string defaultLinkfirePauseMs))
    let blacklistPath = withDefault Env.BlacklistPath defaultBlacklistPath
    let recheck = parseRecheckDays (withDefault Env.RecheckDays (string defaultRecheckDays))
    let maxRecords = parseMaxRecords (withDefault Env.MaxRecords (string defaultMaxRecords))

    match token, repo, path, gitRef, level, pause, recheck, maxRecords with
    | Ok t, Ok r, Ok p, Ok g, Ok l, Ok ms, Ok days, Ok cap ->
        Ok { GitHub = { Token = t; Repo = r; Path = p; Ref = g }
             LogLevel = l
             LinkfirePauseMs = ms
             BlacklistPath = blacklistPath
             RecheckDays = days
             MaxRecords = cap }
    | _ ->
        Error (
            [ errorsOf token; errorsOf repo; errorsOf level; errorsOf pause; errorsOf recheck; errorsOf maxRecords ]
            |> List.concat)
