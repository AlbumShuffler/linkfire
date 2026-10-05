module Config

open System
open System.Globalization
open System.Text.RegularExpressions
open Ports

/// A credential. Its text is only reachable through pattern matching; ToString never reveals it.
[<StructuredFormatDisplay("Secret(<redacted>)")>]
type Secret =
    | Secret of string
    override _.ToString() = "Secret(<redacted>)"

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
}

let private ownerPattern = Regex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant)
let private namePattern = Regex(@"^[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)

let parseRepo (text: string) : Result<RepoRef, string> =
    match text.Split '/' with
    | [| owner; name |] when ownerPattern.IsMatch owner && namePattern.IsMatch name && name <> "." && name <> ".." ->
        Ok (RepoRef (owner, name))
    | _ -> Error "GITHUB_REPO must be 'owner/name'"

let private parseLogLevel (text: string) : Result<Level, string> =
    match text.ToLowerInvariant() with
    | "info" -> Ok Info
    | "debug" -> Ok Debug
    | _ -> Error "LOG_LEVEL must be 'info' or 'debug'"

let private defaultLinkfirePauseMs = 60000

let private parsePauseMs (text: string) : Result<int, string> =
    match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
    | true, value when value >= 0 -> Ok value
    | _ -> Error "LINKFIRE_PAUSE_MS must be a non-negative integer"

let private errorsOf (result: Result<'a, string>) : string list =
    match result with
    | Ok _ -> []
    | Error e -> [ e ]

/// Pure: reads settings through the lookup function. Every problem is collected; nothing is read from the environment here.
/// LINKFIRE_PAUSE_MS is only validated for `resolve`.
let load (command: string) (lookup: string -> string option) : Result<AppConfig, string list> =
    let setting (name: string) = lookup name |> Option.map _.Trim() |> Option.filter (fun v -> v <> "")
    let withDefault (name: string) (fallback: string) = setting name |> Option.defaultValue fallback

    let token = match setting "GITHUB_TOKEN" with Some t -> Ok (Secret t) | None -> Error "GITHUB_TOKEN is required"
    let repo = match setting "GITHUB_REPO" with Some r -> parseRepo r | None -> Error "GITHUB_REPO is required"
    let path = Ok (withDefault "GITHUB_PATH" "data/records.json")
    let gitRef = Ok (withDefault "GITHUB_REF" "main")
    let level = parseLogLevel (withDefault "LOG_LEVEL" "info")
    let pause =
        if command = "resolve" then parsePauseMs (withDefault "LINKFIRE_PAUSE_MS" (string defaultLinkfirePauseMs))
        else Ok defaultLinkfirePauseMs
    let commandCheck = if command = "discover" || command = "resolve" then Ok () else Error $"unknown command '%s{command}'"

    match token, repo, path, gitRef, level, pause, commandCheck with
    | Ok t, Ok r, Ok p, Ok g, Ok l, Ok ms, Ok () ->
        Ok { GitHub = { Token = t; Repo = r; Path = p; Ref = g }
             LogLevel = l
             LinkfirePauseMs = ms }
    | _ ->
        Error (
            [ errorsOf token; errorsOf repo; errorsOf level; errorsOf pause; errorsOf commandCheck ]
            |> List.concat)
