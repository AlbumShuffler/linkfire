/// Names shared by every Logger.Emit call site and the log consumers: event names, field names and level names.
/// Renaming a value here renames it in the log output (ADR-62).
module Log

open System
open Ports

/// The value of a list-valued field (numbers, fields, kept): items joined by commas.
let listValue (items: seq<'a>) : string = String.Join(",", items)

/// The `ts` value of every log line: UTC to the second.
let timestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'"

let levelName (level: Level) : string =
    match level with
    | Debug -> "debug"
    | Info -> "info"
    | Warning -> "warning"

module Event =
    [<Literal>]
    let RunStart = "run.start"

    [<Literal>]
    let RunEnd = "run.end"

    [<Literal>]
    let RunFatal = "run.fatal"

    [<Literal>]
    let RunStop = "run.stop"

    [<Literal>]
    let ConfigError = "config.error"

    [<Literal>]
    let CataloguePage = "catalogue.page"

    [<Literal>]
    let DiscoverBlacklist = "discover.blacklist"

    [<Literal>]
    let DiscoverSkip = "discover.skip"

    [<Literal>]
    let DiscoverCrawlOk = "discover.crawl.ok"

    [<Literal>]
    let DiscoverCrawlFail = "discover.crawl.fail"

    [<Literal>]
    let DiscoverValidateFail = "discover.validate.fail"

    [<Literal>]
    let DiscoverEntry = "discover.entry"

    [<Literal>]
    let DiscoverReconcile = "discover.reconcile"

    [<Literal>]
    let DiscoverDelete = "discover.delete"

    [<Literal>]
    let DiscoveryDiff = "discovery.diff"

    [<Literal>]
    let DiscoverYouTubeFail = "discover.youtube_fail"

    [<Literal>]
    let DiscoverYouTubeSkip = "discover.youtube_skip"

    [<Literal>]
    let DiscoverYouTubeUnresolved = "discover.youtube_unresolved"

    [<Literal>]
    let ResolveQueue = "resolve.queue"

    [<Literal>]
    let ResolveProgress = "resolve.progress"

    [<Literal>]
    let ResolveNavigate = "resolve.navigate"

    [<Literal>]
    let RecordOk = "record.ok"

    [<Literal>]
    let RecordRetain = "record.retain"

    [<Literal>]
    let RecordFail = "record.fail"

    [<Literal>]
    let RecordLinkfireGone = "record.linkfire_gone"

    [<Literal>]
    let RecordYouTubeSkip = "record.youtube_skip"

    [<Literal>]
    let RecordYouTubeUnresolved = "record.youtube_unresolved"

    [<Literal>]
    let PushOk = "push.ok"

    [<Literal>]
    let PushSkip = "push.skip"

    [<Literal>]
    let PushConflict = "push.conflict"

    [<Literal>]
    let GitHubRequest = "github.request"

    [<Literal>]
    let BrowserInstall = "browser.install"

    [<Literal>]
    let YouTubeLookup = "youtube.lookup"

module Field =
    [<Literal>]
    let Ts = "ts"

    [<Literal>]
    let Level = "level"

    [<Literal>]
    let Event = "event"

    [<Literal>]
    let Command = "command"

    [<Literal>]
    let Outcome = "outcome"

    [<Literal>]
    let Exit = "exit"

    [<Literal>]
    let Reason = "reason"

    [<Literal>]
    let Exception = "exception"

    [<Literal>]
    let Message = "message"

    [<Literal>]
    let DisposeException = "dispose_exception"

    [<Literal>]
    let DisposeMessage = "dispose_message"

    [<Literal>]
    let Errors = "errors"

    [<Literal>]
    let Messages = "messages"

    [<Literal>]
    let Page = "page"

    [<Literal>]
    let Url = "url"

    [<Literal>]
    let Entries = "entries"

    [<Literal>]
    let ElapsedMs = "elapsed_ms"

    [<Literal>]
    let Number = "number"

    [<Literal>]
    let Numbers = "numbers"

    [<Literal>]
    let Title = "title"

    [<Literal>]
    let Case = "case"

    [<Literal>]
    let Kind = "kind"

    [<Literal>]
    let Status = "status"

    [<Literal>]
    let Detail = "detail"

    [<Literal>]
    let Stage = "stage"

    [<Literal>]
    let Target = "target"

    [<Literal>]
    let Fields = "fields"

    [<Literal>]
    let Kept = "kept"

    [<Literal>]
    let Done = "done"

    [<Literal>]
    let Total = "total"

    [<Literal>]
    let Count = "count"

    [<Literal>]
    let Fresh = "fresh"

    [<Literal>]
    let RecheckDays = "recheck_days"

    [<Literal>]
    let MaxRecords = "max_records"

    [<Literal>]
    let Deferred = "deferred"

    [<Literal>]
    let Version = "version"

    [<Literal>]
    let Commit = "commit"

    [<Literal>]
    let Method = "method"

    [<Literal>]
    let Path = "path"

    [<Literal>]
    let ExitCode = "exit_code"
