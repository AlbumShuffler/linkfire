module LogNamesTests

open System.Reflection
open FsUnit.Xunit
open Xunit
open Ports
open Outcome

/// Every [<Literal>] of a nested module of Log, as (F# name, value). Reflection in tests only.
let private literalsOf (nestedModule: string) : Set<string * string> =
    typeof<Level>.Assembly.GetType($"Log+%s{nestedModule}", throwOnError = true)
        .GetFields(BindingFlags.Public ||| BindingFlags.Static)
    |> Array.filter _.IsLiteral
    |> Array.map (fun field -> field.Name, string (field.GetRawConstantValue()))
    |> Set.ofArray

[<Fact>]
let ``log event names are pinned`` () =
    literalsOf "Event"
    |> should equal (
        set [ "RunStart", "run.start"
              "RunEnd", "run.end"
              "RunFatal", "run.fatal"
              "RunStop", "run.stop"
              "ConfigError", "config.error"
              "CataloguePage", "catalogue.page"
              "DiscoverBlacklist", "discover.blacklist"
              "DiscoverSkip", "discover.skip"
              "DiscoverCrawlOk", "discover.crawl.ok"
              "DiscoverCrawlFail", "discover.crawl.fail"
              "DiscoverValidateFail", "discover.validate.fail"
              "DiscoverEntry", "discover.entry"
              "DiscoverReconcile", "discover.reconcile"
              "DiscoverDelete", "discover.delete"
              "DiscoveryDiff", "discovery.diff"
              "DiscoverYouTubeFail", "discover.youtube_fail"
              "DiscoverYouTubeSkip", "discover.youtube_skip"
              "DiscoverYouTubeUnresolved", "discover.youtube_unresolved"
              "ResolveQueue", "resolve.queue"
              "ResolveProgress", "resolve.progress"
              "ResolveNavigate", "resolve.navigate"
              "RecordOk", "record.ok"
              "RecordRetain", "record.retain"
              "RecordFail", "record.fail"
              "RecordLinkfireGone", "record.linkfire_gone"
              "RecordYouTubeSkip", "record.youtube_skip"
              "RecordYouTubeUnresolved", "record.youtube_unresolved"
              "PushOk", "push.ok"
              "PushSkip", "push.skip"
              "PushConflict", "push.conflict"
              "GitHubRequest", "github.request"
              "BrowserInstall", "browser.install"
              "YouTubeLookup", "youtube.lookup" ])

[<Fact>]
let ``log field names are pinned`` () =
    literalsOf "Field"
    |> should equal (
        set [ "Ts", "ts"
              "Level", "level"
              "Event", "event"
              "Command", "command"
              "Outcome", "outcome"
              "Exit", "exit"
              "Reason", "reason"
              "Exception", "exception"
              "Message", "message"
              "DisposeException", "dispose_exception"
              "DisposeMessage", "dispose_message"
              "Errors", "errors"
              "Messages", "messages"
              "Page", "page"
              "Url", "url"
              "Entries", "entries"
              "ElapsedMs", "elapsed_ms"
              "Number", "number"
              "Numbers", "numbers"
              "Title", "title"
              "Case", "case"
              "Kind", "kind"
              "Status", "status"
              "Detail", "detail"
              "Stage", "stage"
              "Target", "target"
              "Fields", "fields"
              "Kept", "kept"
              "Done", "done"
              "Total", "total"
              "Count", "count"
              "Fresh", "fresh"
              "RecheckDays", "recheck_days"
              "MaxRecords", "max_records"
              "Deferred", "deferred"
              "Version", "version"
              "Commit", "commit"
              "Method", "method"
              "Path", "path"
              "ExitCode", "exit_code" ])

[<Fact>]
let ``merge case field names are pinned`` () =
    Core.Reconcile.allCases |> List.map Pipelines.Discover.caseField
    |> should equal
        [ "inserted"; "deleted"; "reset_for_reresolution"; "switched_to_direct"; "switched_to_linkfire"
          "direct_updated"; "metadata_updated"; "unchanged" ]

[<Fact>]
let ``logged tag values are pinned`` () =
    [ Debug; Info; Warning ] |> List.map Log.levelName |> should equal [ "debug"; "info"; "warning" ]
    [ Service.Linkfire; Service.YouTube ] |> List.map Service.name |> should equal [ "linkfire"; "youtube" ]
    [ NoChanges; QueueEmpty ] |> List.map skipReasonName |> should equal [ "no changes"; "queue empty" ]
    Core.YouTubeMusic.dropReasonName Core.YouTubeMusic.UnsupportedForm |> should equal "unsupported_form"
    [ Catalogue.TkkgCatalogue.Blacklisted; Catalogue.TkkgCatalogue.NoEpisodeNumber ]
    |> List.map Catalogue.TkkgCatalogue.entrySkipReasonName
    |> should equal [ "blacklisted"; "no_episode_number" ]
    Pipelines.YouTubeStep.NotFoundReason |> should equal "not_found"
    Pipelines.YouTubeStep.UnreadablePageReason |> should equal "unreadable_page"
    Log.timestampFormat |> should equal "yyyy-MM-dd'T'HH:mm:ss'Z'"

[<Fact>]
let ``environment variable names are pinned`` () =
    [ Config.Env.GitHubToken; Config.Env.GitHubRepo; Config.Env.DataPath; Config.Env.DataBranch
      Config.Env.LogLevel; Config.Env.LinkfirePauseMs; Config.Env.BlacklistPath; Config.Env.RecheckDays
      Config.Env.MaxRecords ]
    |> should equal [ "GITHUB_TOKEN"; "GITHUB_REPO"; "LINKFIRE_DATA_PATH"; "LINKFIRE_DATA_BRANCH"; "LOG_LEVEL"; "LINKFIRE_PAUSE_MS"
                      "LINKFIRE_BLACKLIST_PATH"; "LINKFIRE_RECHECK_DAYS"; "LINKFIRE_MAX_RECORDS" ]
