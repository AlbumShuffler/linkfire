# lnkto — Implementation Architecture

**Version:** 0.1 (draft for implementer)
**Status:** Contract for implementation. Supersedes the open items in `new_architecture.md` v0.1 §9 and the stale parts listed in §15.
**Depends on:** `new_spec.md` v0.1 (functional rules), `new_architecture.md` v0.1 (principles, topology).
**Stack:** F# on .NET 10 (`net10.0`), project `KassettenWechsler.Linkfire`, Playwright (Resolve only), HtmlAgilityPack, System.Text.Json, xUnit + FsUnit.

**Legend:** `[Accepted]` = decided by the user. `[Proposed]` = my decision, implementer follows it unless the user objects. `[Open]` = needs the user (see §14).

---

## 1. Scope and rules for the implementer

- Two commands, one binary: `discover` (weekly) and `resolve` (hourly). One-shot process, no in-app scheduler, no in-app retry. `[Accepted]`
- Deployment: the private data repository runs both commands from GitHub Actions, using a released build of this repository (ADR-67, ADR-68). This repository only builds and releases. `[Accepted]`
- The only state is one JSON file in a GitHub repo, read and written via the Contents API with a base-SHA guard. `[Accepted]`
- Core functions are pure and total: no exceptions, no I/O, no `let!`. Effects are injected as port records (§4). `[Accepted]`
- Errors are values. Exceptions are caught at adapter boundaries and converted to typed errors. `[Accepted]`
- Do not add a selector/config DSL, a database, a cache, a lock file, or a retry loop. `[Proposed]`

---

## 2. Module layout and compile order

Project file: `src/KassettenWechsler.Linkfire.fsproj`. Tests: `tests/KassettenWechsler.Linkfire.Tests.fsproj`. Never use the name `AlbumShuffler`. `[Accepted]`

Compile order (top to bottom; a file may only use files above it):

| # | File | Module / namespace | Single responsibility | May depend on | Kind |
|---|------|--------------------|-----------------------|---------------|------|
| 1 | `Model.fs` (existing) | `namespace KassettenWechsler.Linkfire` | Domain types: `YouTubeLink`, `ProviderLinks`, `Record`, `CandidateRecord` (§3.1). Types only | — | types only |
| 1a | `Core/RecordKeys.fs` | `namespace KassettenWechsler.Linkfire`, module `RecordKeys` | Stored JSON keys of the non-provider record fields, as literals (ADR-62) | — | pure |
| 2 | `Core/YouTubeMusic.fs` | `Core.YouTubeMusic` | YouTube Music origin (`Host`, `browseUrl`, `playlistUrl`), id prefixes and patterns, `normalise`, `DropReason` (ADR-60) | — | pure |
| 3 | `Core/Providers.fs` | `Core.Providers` | The provider table (ADR-58): `Provider`, `Keys`, `UrlRule`, `ProviderSpec`, `spec`, `all`; `empty`, `isEmpty`, `classify : string list -> ProviderLinks` (exact https host match; ADR-31, ADR-44) | Model, Core.YouTubeMusic | pure |
| 4 | `Core/Validation.fs` | `Core.Validation` | `isHttpsUrl`, `linkErrors` (shared with the codec, ADR-59), `httpsUrlErrors`, `listIdErrors`, `shapeErrors`, `duplicateNumberErrors` (rule helpers the codec reuses so each message exists once), `candidates : CandidateRecord list -> Result<CandidateRecord list, string list>` | Model, Core.Providers, Core.YouTubeMusic | pure |
| 5 | `Core/RecordCodec.fs` | `Core.RecordCodec` | JSON text ⇄ `Record list` (explicit DTO, snake_case keys), `storedKeys` | Model, Core.Providers, Core.Validation, Core.YouTubeMusic | pure |
| 6 | `Core/Reconcile.fs` | `Core.Reconcile` | Discovery merge (§9) | Model, Core.Providers | pure |
| 7 | `Core/Resolution.fs` | `Core.Resolution` | Resolve queue: the due filter (re-check window, ADR-69), the order and the per-run cap (ADR-71); null-preservation merge; write-back merge | Model, Core.Providers | pure |
| 8 | `Catalogue/TkkgCatalogue.fs` (existing, ported) | `Catalogue.TkkgCatalogue` | TKKG page parsing and crawl (§5.2) | Model, Core.Providers, Core.Validation | pure (fetch injected) |
| 9 | `Catalogue/LinkfireExtraction.fs` | `Catalogue.LinkfireExtraction` | Rendered Linkfire HTML → provider URL list (§5.3); `serviceSelector` used by the browser adapter | Core.Providers | pure |
| 10 | `Catalogue/YouTubeMusicPage.fs` | `Catalogue.YouTubeMusicPage` | `browseIdOf`: playlist page HTML → browse ID (ADR-46) | Core.YouTubeMusic | pure |
| 11 | `Ports.fs` (replaces `Effects.fs`) | `Ports` | Effect port records and error types (§4); `Service` and its log name. No implementations. | Model | types only |
| 12 | `Log.fs` | `Log` | Log event names (`Log.Event`), field names (`Log.Field`), `levelName`, `listValue`, `timestampFormat` (the `ts` format); every `Logger.Emit` call uses them (ADR-62) | Ports | pure |
| 13 | `Outcome.fs` | `Outcome` | `RunOutcome` and `exitCode` (§6.3), `SkipReason`, `joinErrors`, `ResolveError` texts and `statusError` (HTTP status → `ResolveError`, shared by the Linkfire and YouTube Music adapters) | Ports | pure |
| 14 | `Config.fs` (existing placeholder) | `Config` | Config types, `Env` variable names, `requestTimeout` (ADR-26) and `load` over a lookup function (§5.1) | Ports (for `Level`), Log | pure |
| 15 | `Pipelines/YouTubeStep.fs` | `Pipelines.YouTubeStep` | `derive`: the one YouTube derivation path for Discover and Resolve (ADR-53, ADR-57); `Derivation` (`Derived`, `Skipped`, `NotFound`, `Unreadable`); `NotFoundReason`, `UnreadablePageReason` (ADR-73) | Model, Ports, Core.YouTubeMusic | orchestration |
| 16 | `Pipelines/Discover.fs` | `Pipelines.Discover` | `run : Set<string> -> DiscoverPorts -> Task<RunOutcome>` (§7; the blacklist, ADR-66); `caseField` (log name of a merge case, public so the names test can pin it) | Model, Core.*, Catalogue.TkkgCatalogue, Ports, Log, Outcome, Pipelines.YouTubeStep | orchestration |
| 17 | `Pipelines/Resolve.fs` | `Pipelines.Resolve` | `Settings { RecheckDays; MaxRecords }`; `run : Settings -> ResolvePorts -> Task<RunOutcome>` (§8; the re-check window in days, ADR-69, and the per-run cap, ADR-71) | Model, Core.*, Ports, Log, Outcome, Pipelines.YouTubeStep | orchestration |
| 18 | `Adapters/Pacer.fs` | `Adapters.Pacer` | Shared pause before each external request except the first (ADR-49) | — | effect |
| 19 | `Adapters/GitHubStore.fs` | `Adapters.GitHubStore` | `GitHubStore` port over REST Contents API | Ports, Log, Outcome, Config, Core.RecordCodec | effect |
| 20 | `Adapters/TkkgHttp.fs` | `Adapters.TkkgHttp` | `CatalogueFetch` port over HttpClient | Catalogue.TkkgCatalogue (`pageUrl`) | effect |
| 21 | `Adapters/LinkfireBrowser.fs` | `Adapters.LinkfireBrowser` | `LinkfireResolver` port over Playwright (navigate, wait, status, HTML) | Ports, Log, Config, Adapters.Pacer, Catalogue.LinkfireExtraction | effect |
| 22 | `Adapters/YouTubeMusicHttp.fs` | `Adapters.YouTubeMusicHttp` | `YouTubeMusicLookup` port over HttpClient (§11) | Ports, Log, Config, Adapters.Pacer, Catalogue.YouTubeMusicPage, Core.YouTubeMusic | effect |
| 23 | `Adapters/ConsoleLogger.fs` | `Adapters.ConsoleLogger` | `Logger` port → JSON lines on stdout | Ports, Log | effect |
| 24 | `Program.fs` | `Program` | Argument parsing, composition root, exit code | everything | edge |

Rules:
- `Pipelines.*` never reference `Adapters.*`, `Config`, `System.IO`, `Console`, or `HttpClient`. They receive ports as arguments.
- Only `Program.fs` and `Adapters.*` may read environment variables, touch the network, or write to stdout.
- Delete `Core/Scraping.fs` (placeholder). Remove `appsettings.json` and its `<Content>` item (the `wait_time_after_blocked` setting is obsolete; the scheduler handles waiting). `[Proposed]`
- Drop unused package references from the fsproj (e.g. Spectre.Console). `[Proposed]`
- Use the `taskResult` CE (FsToolkit.ErrorHandling.TaskResult) in pipelines and adapters if available; otherwise plain `task`/`Result`. `[Proposed]`

---

## 3. Domain model

### 3.1 Persisted record (`Model.fs`) `[Accepted]` shape, names `[Proposed]`

Replaces `LinkfireRecord`. Field names follow the ported `CandidateRecord` (PascalCase), not the camelCase of `new_architecture.md`. The provider links are nested in one `ProviderLinks` value, and the YouTube URL and its list id are one value (ADR-57, user decision OQ-P1). The stored JSON stays flat (ADR-59).

```fsharp
namespace KassettenWechsler.Linkfire

open System

/// The YouTube Music slot. Url is the classified link until YouTubeStep.derive replaces it with the browse form
/// https://music.youtube.com/browse/MPREb_... (ADR-43, ADR-51); ListId is the OLAK5uy_... list id it was derived from (ADR-55).
type YouTubeLink = { Url: string; ListId: string option }

type ProviderLinks = {
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
    YouTube        : YouTubeLink option
}

/// Stored record. Primary key: Number (unique). Sourced state is derived: LinkfireUrl.IsSome.
type Record = {
    Number         : int                    // primary key
    Title          : string
    Description    : string
    LinkfireUrl    : string option          // Some = Linkfire-sourced; None = direct-sourced
    Links          : ProviderLinks
    LastChecked    : DateTimeOffset option  // meaningful only when LinkfireUrl is Some; always None otherwise
}

/// Scraped entry before merge. LinkfireUrl and the provider links are mutually exclusive.
type CandidateRecord = { Number: int; Title: string; Description: string; LinkfireUrl: string option; Links: ProviderLinks }
```

Invariants (checked by `Core.Validation` for candidates, by `Core.RecordCodec.decode` for stored records):
- `Number` unique within a set; `Number > 0`.
- `Title`, `Description` non-blank.
- Every URL is an absolute `https` URI (ADR-41). `Links.YouTube.Url`, when stored, is the browse form only (ADR-51). `ListId` is stored with it and is the reuse key (ADR-55). A list id without a URL cannot be represented; only the codec rejects it in the flat JSON (ADR-57).
- Candidate: exactly one of {`LinkfireUrl` set, at least one provider URL set}.
- Record: `LinkfireUrl = None` ⇒ `LastChecked = None`.

### 3.2 Reconciliation and run types

```fsharp
// Core/Reconcile.fs
type MergeCase =
    | Inserted | Deleted
    | ResetForReresolution | SwitchedToDirect | SwitchedToLinkfire | DirectUpdated
    | MetadataUpdated | Unchanged

type Reconciliation = { Records: Record list; Cases: Map<MergeCase, int> }   // Records sorted by Number

// Core/Resolution.fs
type ResolveKind = Resolved | Retained of keptFields: string list   // Retained: some field kept its old non-null value

/// ADR-69. Due: Linkfire-sourced records to resolve, in resolution order, each with its Linkfire URL.
/// Fresh: Linkfire-sourced records left out because they were checked within the window (direct records are not counted).
/// Deferred (ADR-71): due records left for later runs by the per-run cap; 0 until `capped` is applied.
type ResolveQueue = { Due: (Record * string) list; Fresh: int; Deferred: int }

val isDue : now: DateTimeOffset -> recheck: TimeSpan -> lastChecked: DateTimeOffset option -> bool
    // None -> true; Some t -> now - t >= recheck   (subtraction only, so no stored timestamp can overflow)
val queue : now: DateTimeOffset -> recheck: TimeSpan -> records: Record list -> ResolveQueue
    // Due sorted by (LastChecked, Number): None first, then oldest, ties by Number
val capped : maxRecords: int -> ResolveQueue -> ResolveQueue
    // ADR-71: keeps the first maxRecords of Due; the rest are added to Deferred
```

`RunOutcome` (in `Outcome.fs`) is in §6.3.

---

## 4. Ports (effect boundaries)

Ports are F# record-of-functions, defined in `Ports.fs`, implemented in `Adapters/*`. Every effect returns `Task<Result<_, _>>` (or `Result` for synchronous logging). Adapters never throw across a port. `[Proposed]`

```fsharp
module Ports

open System
open System.Threading.Tasks
open KassettenWechsler.Linkfire

type Snapshot = { Records: Record list; BaseSha: string }

type StoreError =
    | NotFound                       // file missing at path/ref
    | ShaConflict                    // base SHA no longer current on write
    | Unauthorized                   // 401/403 from GitHub
    | Network of string              // transport failure, timeout, unexpected status (no body, no headers)
    | Malformed of string            // bad base64, bad JSON, invariant violated

type WriteRequest = { BaseSha: string; Records: Record list; Message: string }

type GitHubStore = {
    Read  : unit -> Task<Result<Snapshot, StoreError>>
    Write : WriteRequest -> Task<Result<string, StoreError>>   // Ok commitSha
}

/// Page index (0-based) -> raw HTML of the TKKG listing page, or an error text. No retries.
type CatalogueFetch = int -> Task<Result<string, string>>

type ResolveError =
    | Blocked of status: int         // 401, 403, 429
    | Timeout of detail: string      // stage, exception type and message (ADR-37)
    | ServerError of status: int     // 5xx
    | ClientError of status: int     // other 4xx
    | Extraction of string           // page loaded but no services / no usable links
    | BrowserUnavailable of string   // Playwright could not launch; infrastructure, not a record problem
    | YouTubeUnresolved of detail: string   // YouTube Music answered with an unexpected HTTP status (an unreadable page is not an error, ADR-73)

/// What one Linkfire page gave; PageGone never stops a run (ADR-74).
type LinkfirePage =
    | PageLinks of ProviderLinks
    | PageGone of status: int            // HTTP 404 or 410

type LinkfireResolver = {
    Resolve : int -> string -> Task<Result<LinkfirePage, ResolveError>>   // episode number, linkfire URL
}

/// What YouTube Music answered for one album; never a reason to stop the run (ADR-73).
type BrowseLookup =
    | BrowseId of string                  // MPREb_...
    | PlaylistNotFound                    // HTTP 404
    | UnreadablePage of detail: string    // 2xx, but no single browse ID for an album playlist, or a body over maxBodyBytes

type YouTubeMusicLookup = {
    BrowseIdOf : int -> string -> Task<Result<BrowseLookup, ResolveError>>   // episode number, album list id (OLAK5uy_...); Error = failed request, stops the run
}

type Level = Debug | Info | Warning
type LogValue = S of string | I of int | B of bool | Null
type Logger = { Emit : Level -> string -> (string * LogValue) list -> unit }   // level, event name, fields

type Clock = { UtcNow : unit -> DateTimeOffset }

type DiscoverPorts = { FetchPage : CatalogueFetch; Store : GitHubStore; YouTube : YouTubeMusicLookup; Clock : Clock; Log : Logger }
type ResolvePorts  = { Store : GitHubStore; Resolver : LinkfireResolver; YouTube : YouTubeMusicLookup; Clock : Clock; Log : Logger }
```

Notes:
- `Warning`, not `Error`: `Error` shadows the `Result.Error` case in any file that opens `Ports`. `[Proposed]`
- Discover's `Clock` is used only for `elapsed_ms` in `catalogue.page`. Discover never writes timestamps (new records get `LastChecked = None`). `[Proposed]` (ADR-38)

Where implementations live and how tests substitute them:

| Port | Implementation | Test substitute |
|------|----------------|-----------------|
| `GitHubStore` | `Adapters/GitHubStore.fs` (HttpClient, Contents API) | in-memory record: `Read` returns a fixed `Snapshot`; `Write` appends to a list and returns a fake SHA; or returns `ShaConflict` |
| `CatalogueFetch` | `Adapters/TkkgHttp.fs` | `fun i -> Task.FromResult(Ok fixtureHtml.[i])` |
| `LinkfireResolver` | `Adapters/LinkfireBrowser.fs` (Playwright) | `Dictionary<string, Result<...>>` lookup, or a sequence of results |
| `Logger` | `Adapters/ConsoleLogger.fs` | collecting list of `(Level, event, fields)` |
| `Clock` | `{ UtcNow = fun () -> DateTimeOffset.UtcNow }` in `Program.fs` | fixed `DateTimeOffset` |

---

## 5. Configuration and site-specific knowledge

### 5.1 Environment variables vs. files `[Proposed]`

No configuration files. All runtime settings come from environment variables, parsed by the pure `Config.load : lookup:(string -> string option) -> Result<AppConfig, string list>`.

| Variable | Required | Default | Used by | Notes |
|----------|----------|---------|---------|-------|
| `GITHUB_TOKEN` | yes | — | both | Wrapped in `Secret`; redacted in `ToString`; unwrapped only in `GitHubStore`. In the data repository's workflows it is that repository's own `GITHUB_TOKEN` (ADR-67); for local runs a fine-grained token with Contents read and write |
| `GITHUB_REPO` | yes | — | both | `owner/name`; validated. The workflows pass `${{ github.repository }}` (ADR-67) |
| `LINKFIRE_DATA_PATH` | no | `data/records.json` | both | path of the records file (renamed by ADR-65, kept by ADR-67) |
| `LINKFIRE_DATA_BRANCH` | no | `main` | both | branch for read and write (renamed by ADR-65, kept by ADR-67) |
| `LOG_LEVEL` | no | `info` | both | `info` or `debug` |
| `LINKFIRE_BLACKLIST_PATH` | no | `config/blacklist.txt` | discover | blacklist file, relative to the working directory; read by `Program.loadBlacklist` before the crawl; missing or unreadable → `InfraFailure` (exit 1) (ADR-66). The release archive ships the file at this path and the workflows run from the archive root, so they do not set the variable (ADR-68) |
| `LINKFIRE_PAUSE_MS` | no | `60000` | resolve, discover | shared pacer: pause before each external request except the first of the run (each Linkfire navigation; each YouTube Music playlist fetch). For `discover` only YouTube fetches are paced. An invalid value is an error for both commands (ADR-49, ADR-54) |
| `LINKFIRE_RECHECK_DAYS` | no | `7` | resolve (validated for both) | re-check window N in days: a Linkfire-sourced record is queued only when `last_checked` is null or at least N days old. Integer `0`–`365` (decimal digits only, no sign); `0` queues every record with a past `last_checked` on every run. Any other value is a config error, exit 1, for both commands, like `LINKFIRE_PAUSE_MS` (ADR-54). Message: `LINKFIRE_RECHECK_DAYS must be an integer from 0 to 365` (ADR-69) |
| `LINKFIRE_MAX_RECORDS` | no | `30` | resolve (validated for both) | per-run cap: `resolve` resolves at most this many due records, from the head of the queue; the rest stay due for the next runs. Reaching the cap is a normal end, exit 0. Integer `1`–`500` (decimal digits only, no sign); any other value is a config error, exit 1, for both commands. Message: `LINKFIRE_MAX_RECORDS must be an integer from 1 to 500`. Keep it at 50 or below while the resolve job timeout is 180 min (ADR-71) |

Config errors are collected and returned as `Error [...]`; `Program` maps them to exit 1 before any effect runs.

### 5.2 TKKG catalogue: hardcoded `[Proposed]`, decision and reasoning

**Decision:** TKKG URL, list markers, XPaths/selectors, and the Linkfire-button rule stay hardcoded in `Catalogue/TkkgCatalogue.fs` (as ported). Not in a config file.

Reasoning:
- One consumer, one site. A selector config would need a DSL (`FieldSpec`) that nobody else uses, and the parser's behaviour is pinned by fixture tests anyway. A config file would not be reviewed as carefully as code.
- Selectors change rarely, and a change needs a fixture update, so a code change is the right place.
- `new_architecture.md` §1 ("selectors in config") and §3.2 are superseded for the catalogue. `[Accepted]` via this decision.

Hardcoded constants (unchanged from the port unless marked):
- Page URL: `https://www.tkkg.de/produkte/hoerspiele?page=N`, N from `firstPage` = 1 (ADR-64). Exposed as `pageUrl : int -> string` so the adapter uses the same string.
- Markers: `LIST START` / `LIST END` HTML comments.
- Entry: `div[starts-with(@id,'detail')]`; title `.//h3`; number `.//h4` (first 3-digit group); description `.//h5[normalize-space(text())='Inhalt']/following-sibling::p[1]`.
- Linkfire button: `.//span[normalize-space(.)='Jetzt anhören']`; its parent anchor's `href`. Note the `.//` prefix: the original retriever used `//span` (whole document), which is a bug; the port's scoped version is correct. `[Accepted]` (matches §7 of new_spec via decision 7)
- Provider hosts: moved to `Core/Providers.fs` so Resolve can share them (§5.3). No ignore list (ADR-31).
- Text normalisation: `WebUtility.HtmlDecode` then `Trim()`. `Trim` is new. `[Proposed]`

Pagination (decision 6, amended by ADR-64): fetch `?page=1`, `?page=2`, … The site numbers its pages from 1 and serves `?page=0` as a copy of `?page=1`. Stop when a page has no entries and no skipped entries (end). A page with errors is a failure. A page whose entries all have numbers already seen and whose skipped entries all have titles already seen stops the crawl. Any error or duplicate number fails the whole crawl.

Skipped entries (ADR-39, ADR-63, ADR-66): an entry is skipped, logged as `discover.skip` and never stored when its title is in the blacklist file (`reason` = `blacklisted`) or when it has a title but no episode number (`reason` = `no_episode_number`). An entry without a title, or with more than one number heading, is still an error.

Retries: **remove** the 5×5 s retry loop from the ported `fetchPageHttp`. The non-goal in `new_spec.md` §5 rules out in-process retry; the weekly scheduler re-runs on failure. `[Accepted]`; confirmed by the user, retries may return in a later version.

### 5.3 Linkfire page: hardcoded, extraction is pure `[Proposed]`

Selectors from the original retriever (`tools/src/data_retriever/Retrievers/Linkfire.fs`):
- Wait for at least one service item: `span[data-test='music-service-item-button-label']`.
- For each item: `./ancestor::div[contains(@class,'music-service-list__content')][1]//img`, attribute `longdesc` is the provider URL. Blank values are skipped.

Split of responsibility:
- `LinkfireBrowser` (effect): navigate, read HTTP status, wait for the item selector (timeout 30 s), return the rendered HTML string and status.
- `Catalogue.LinkfireExtraction.providerUrls : html:string -> string list` (pure, HtmlAgilityPack): the XPath above.
- `Core.Providers.classify` turns URLs into `ProviderLinks`.
- Zero service items after a successful wait → `Extraction "no services rendered"` (stop the run; a changed page should not silently null out data).

---

## 6. Command dispatch and exit codes (`Program.fs`)

### 6.1 Argument parsing
- `discover` → Discover wiring. `resolve` → Resolve wiring. Command text is case-sensitive. An unknown command → the line `unknown command '<text>'`, then the usage line, on stderr, exit 1. No argument or more than one → the usage line only, exit 1. `[Proposed]`

### 6.2 Wiring per command
```
Program.main argv
  1. command  = parse argv
  2. config   = Config.load lookup   (lookup wraps Environment.GetEnvironmentVariable)   // Error → log config.error, exit 1
  3. clock    = { UtcNow = fun () -> DateTimeOffset.UtcNow }
  4. logger   = ConsoleLogger.create config.LogLevel
  5. store    = GitHubStore.create config.GitHub   (HttpClient with Bearer token, 30 s timeout)
  6. discover → Pipelines.Discover.run blacklist { FetchPage = TkkgHttp.fetchPage; Store = store; Clock = clock; Log = logger }
     resolve  → let session = LinkfireBrowser.create pacer logger  (lazy browser: no install, no launch until the first due record)
                Pipelines.Resolve.run { RecheckDays = config.RecheckDays; MaxRecords = config.MaxRecords } { Store = store; Resolver = session.Resolver; Clock = clock; Log = logger }
                then await session.DisposeAsync(), on every path
  7. outcome → log run.end; exit Outcome.exitCode outcome
```
- Catch-all (`guarded`) around steps 5 and 6: the adapters are built, the pipeline runs and the adapters are disposed inside it, so an unexpected exception from any of them logs `run.fatal` (exception type and message only) and exits 1. A failed browser close after the pipeline returned is not one of them (next point). This is the only catch-all in the program.
- The browser is disposed on every path, including exceptions and stops, and the disposal is awaited. A failed disposal never replaces the pipeline's result; it is added to the terminal event as `dispose_exception` and `dispose_message`. If the pipeline returned an outcome, the run keeps that outcome and its exit code and logs `run.end` at warning: a commit may already be pushed, and exit 1 promises no repository change (spec §6). If the pipeline threw, its exception stays the reported one in `run.fatal`, exit 1. `[Proposed]`
- Discover never constructs the Linkfire resolver. `[Accepted]` (decision 1/6)

### 6.3 Outcome and exit codes

```fsharp
module Outcome
type RunOutcome =
    | Pushed of commit: string                              // write succeeded
    | CleanNoOp                                             // nothing to write; no commit
    | StoppedPushed of commit: string * reason: ResolveError   // partial write succeeded, then stopped
    | StoppedFirst of reason: ResolveError                  // stopped on first record; nothing written
    | InfraFailure of message: string                       // nothing written

let exitCode = function
    | Pushed _ | CleanNoOp     -> 0
    | InfraFailure _           -> 1
    | StoppedPushed _          -> 2
    | StoppedFirst _           -> 3
```

| Command | Possible outcomes | Exit codes |
|---------|-------------------|------------|
| `discover` | `Pushed`, `CleanNoOp`, `InfraFailure` | 0, 1 only (all-or-nothing, decision 3) `[Accepted]` |
| `resolve` | all five | 0, 1, 2, 3 `[Accepted]` |

Rule for exit 2: only when the partial commit **succeeded**. If the partial write fails (e.g. `ShaConflict`), the outcome is `InfraFailure` → exit 1. `[Proposed]`

---

## 7. Discover pipeline `[Accepted]` flow, stage details `[Proposed]`

`Pipelines.Discover.run : blacklist: Set<string> -> DiscoverPorts -> Task<RunOutcome>` (ADR-66)

| # | Stage | Input | Output | Failure → outcome | Store touched? |
|---|-------|-------|--------|-------------------|----------------|
| D1 | Crawl | `FetchPage` | `CandidateRecord list` | any fetch/parse/duplicate error → `InfraFailure` (all errors joined) | no |
| D2 | Validate | candidates | validated candidates | `Core.Validation` errors, incl. **empty list** → `InfraFailure`. The empty list is refused before D3 (no read); the rest of validation runs after D3a, so the browse-form check sees derived values | no |
| D3 | Read | `Store.Read` | `Snapshot` | `NotFound`, `Unauthorized`, `Network`, `Malformed` → `InfraFailure` | read only |
| D3a | YouTube derive | candidates + stored records | candidates with browse URL or none | YouTube error → `InfraFailure` (ADR-53) | no |
| D4 | Reconcile | records + candidates | `Reconciliation` (pure) | — | no |
| D5 | Decide | `Cases` | write or skip | all cases except `Unchanged` are zero → `CleanNoOp` (no write) `[Proposed]` | no |
| D6 | Write | records, `BaseSha`, message | commit SHA | `ShaConflict` etc. → `InfraFailure`; nothing changed | write |
| D7 | Return | — | `Pushed commit` | — | — |

- Empty candidate list is a validation error, not a valid empty catalogue. Otherwise an empty scrape deletes every record. `[Proposed]`
- Commit message: `discovery: N added, M updated, K removed`, where N = `Inserted`, K = `Deleted`, M = `ResetForReresolution + SwitchedToDirect + SwitchedToLinkfire + DirectUpdated + MetadataUpdated`. When K > 0, the body is the line `removed:` followed by `- <number>: <title>` per deleted record (title as stored), ascending by number. `[Accepted]` format from spec §3.4.
- Records written sorted by `Number` ascending. `[Proposed]`
- Discover never calls Linkfire and never sets `LastChecked`. `[Accepted]`

---

## 8. Resolve pipeline `[Accepted]` flow, stage details `[Proposed]`

`Pipelines.Resolve.run : Settings -> ResolvePorts -> Task<RunOutcome>`, `Settings = { RecheckDays: int; MaxRecords: int }` (ADR-69, ADR-71; like Discover's blacklist, a parameter, not a port and not `Config`)

| # | Stage | Input | Output | Failure → outcome |
|---|-------|-------|--------|-------------------|
| R1 | Read | `Store.Read` | `Snapshot` | as D3 → `InfraFailure` |
| R2 | Queue (pure) | records, `now = Clock.UtcNow()` (read once), `TimeSpan.FromDays RecheckDays`, `MaxRecords` | `Core.Resolution.queue`: Linkfire-sourced and due (ADR-69), `LastChecked` nulls first, then ascending, ties by `Number`; plus the count of fresh records. Then `capped MaxRecords`: the first `MaxRecords` due records, the rest counted as deferred (ADR-71). Log `resolve.queue` | no due record → `push.skip` (`queue empty`), `CleanNoOp`; browser never installed or launched (ADR-18, ADR-70) |
| R3 | Resolve loop | queue | `resolved: Record list` (in queue order), stop reason | per record: `Ok (PageGone status)` → links unchanged, `LastChecked = now`, log `record.linkfire_gone`, continue (ADR-74). `Ok (PageLinks links)` → YouTube step (`Pipelines.YouTubeStep.derive`), then `Core.Resolution.applyResolved (clock.UtcNow()) record links`, log `record.ok` or `record.retain`. `Error BrowserUnavailable` → `InfraFailure`. Any other `Error` (Linkfire or YouTube) → log `record.fail` with `stage` and `run.stop`, stop the loop. |
| R4 | Merge (pure) | original records + resolved | records in original order | — |
| R5 | Decide | count of visited records (resolved or gone), stopped? | | none visited and stopped → `StoppedFirst` (no write) |
| R6 | Write | records, `BaseSha`, message `resolution: N resolved, M retained`, plus `, K gone` when K > 0 (ADR-74) | commit SHA | `ShaConflict` etc. → `InfraFailure`; nothing written |
| R7 | Return | | `Pushed` if not stopped (including a run that reached the cap, ADR-71), `StoppedPushed` if stopped after ≥1 visited record (a gone page's `LastChecked` bump is written too, ADR-74) | — |

- Stop on every `ResolveError` (spec §4.1 step 5: block, timeout, 4xx, 5xx, comparable failure). `[Accepted]` A Linkfire 404 or 410 is not an error but `PageGone` (ADR-74).
- The cap is not a stop: the loop simply has no more records. A run that reaches it ends as `Pushed`, exit 0 (ADR-71).
- YouTube step after a successful Linkfire call (ADR-47, ADR-48, ADR-53): normalise the raw YouTube link, reuse a stored browse URL without a request when its `youtube_list_id` equals the current list id (ADR-55), or call `YouTube.BrowseIdOf`. A failed YouTube request (an `Error`) stops the run with the record unresolved; `record.fail` carries `stage = youtube`. A 404 or an unreadable page is not an error: the record is resolved without a new YouTube link (a 404 clears a stored pair; an unreadable page clears a stored pair for another list id and keeps a stored link without a list id, which makes the record `Retained`) and `record.youtube_unresolved` is logged (ADR-73). A 2xx, 404 or 410 answered by another host after a redirect is a soft block and stops the run (`YouTubeUnresolved "redirected to <host>"`).
- Null-preservation: a field extracted as `None` keeps its existing non-null value. A record with any kept field is `Retained`; it still gets `LastChecked = now`. `[Accepted]` (spec §4.2)
- `LastChecked` is set per record at the moment it resolved, using the injected clock. `[Proposed]`
- A record that is not resolved in this run keeps its exact previous values. `[Accepted]`

---

## 9. Reconciliation (Discovery merge) `[Accepted]` rules, `[Proposed]` API

Location: `Core/Reconcile.fs`. Pure, total for valid inputs.

```fsharp
module Core.Reconcile
/// Precondition: unique Numbers in both inputs (ensured by Core.Validation and RecordCodec).
val reconcileOne : existing: Record option -> candidate: CandidateRecord option -> MergeCase * Record option   // None = delete
val reconcile    : existing: Record list  -> candidates: CandidateRecord list    -> Reconciliation
```

`reconcile` = union of keys, `reconcileOne` per key, drop deletions, sort by `Number`, count cases. No I/O, no clock (new records get `LastChecked = None`).

Precedence (first match wins; title/description always taken from the candidate when a candidate exists):

| Pri | Condition (`e` existing, `c` candidate) | MergeCase | Resulting record |
|-----|------------------------------------------|-----------|------------------|
| 1 | no `e`, `c` present | `Inserted` | from `c`; `LastChecked = None`; provider fields from `c` if direct, else `None` |
| 2 | `e` present, no `c` | `Deleted` | removed |
| 3 | `e.LinkfireUrl = Some a`, `c.LinkfireUrl = Some b`, `a <> b` | `ResetForReresolution` | `LinkfireUrl = b`; all provider links `None` (`Links = Providers.empty`); `LastChecked = None` |
| 4 | `e.LinkfireUrl = Some _`, `c.LinkfireUrl = None` | `SwitchedToDirect` | `LinkfireUrl = None`; provider fields from `c`; `LastChecked = None` |
| 5 | `e.LinkfireUrl = None`, `c.LinkfireUrl = Some b` | `SwitchedToLinkfire` | `LinkfireUrl = b`; provider fields `None`; `LastChecked = None` |
| 6 | both direct, provider fields differ from `c` | `DirectUpdated` | provider fields from `c` |
| 7 | title or description differ | `MetadataUpdated` | links and `LastChecked` kept |
| 8 | otherwise | `Unchanged` | `e` as is |

Cases 1–2 are the only ones that change the key set. A Linkfire-sourced record with the same URL and changed metadata is case 7, so its resolved links and `LastChecked` survive (spec §3.3).

---

## 10. Logging `[Proposed]`

- One JSON object per line on stdout. Fields: `ts` (UTC, `yyyy-MM-ddTHH:mm:ssZ`), `level`, `event`, then the event's fields. Level filter from `LOG_LEVEL`.
- Event names:

| Event | Level | Command | Fields |
|-------|-------|---------|--------|
| `run.start` | info | both | `command`, `version` (the build's informational version: the release's `-p:Version`, plus `+<commit>` when the SDK knows the commit) |
| `config.error` | warning | both | `errors` (list of strings) |
| `catalogue.page` | debug | discover | `page` (index), `url`, `entries` (count), `errors` (count), `elapsed_ms` |
| `discover.crawl.ok` | info | discover | `entries` (count) |
| `discover.crawl.fail` | warning | discover | `errors` (count), `messages` (error strings joined with "; ") |
| `discover.blacklist` | info | discover | `path`, `count` (titles in the blacklist file) (ADR-66) |
| `discover.skip` | info | discover | `number` (int or null), `title`, `reason` (`blacklisted`, ADR-39, or `no_episode_number`, ADR-63) |
| `discover.entry` | debug | discover | `number`, `title` |
| `discover.validate.fail` | warning | discover | `errors` (list of strings) |
| `discover.reconcile` | debug | discover | `number`, `case` (one per number, `MergeCase` name in snake_case) |
| `discovery.diff` | info | discover | one int per `MergeCase` |
| `discover.delete` | info | discover | `numbers` (comma-joined deleted Numbers); emitted only when something was deleted |
| `resolve.queue` | info | resolve | `count` (due records this run will visit, at most `max_records`), `deferred` (due records left for later runs by the cap, ADR-71), `fresh` (Linkfire-sourced records left out because they were checked within the window), `recheck_days` (ADR-69), `max_records` (ADR-71) |
| `browser.install` | info | resolve | `exit_code` of the lazy Chromium install (ADR-40); emitted only when the first due record needs the browser, so its absence marks a run that never touched Chromium (ADR-70) |
| `resolve.navigate` | debug | resolve | `number`, `target` (`linkfire`), `url`, `elapsed_ms`, `status` (int or null) |
| `youtube.lookup` | debug | resolve, discover | `number`, `elapsed_ms`, `status` (int or null). Never the page body |
| `record.youtube_skip` | info | resolve | `number`, `reason` = `unsupported_form` (a YouTube link that is neither a browse nor an album playlist link) |
| `record.youtube_unresolved` | warning | resolve | `number`, `reason` = `not_found` (YouTube answered 404) or `unreadable_page` (the page names no single browse ID for an album playlist, or is over 5 MB), plus `detail` (the parser's message) for `unreadable_page`. The run continues; a 404 clears a stored pair; an unreadable page clears a stored pair for another list id and keeps a stored link without a list id (ADR-73) |
| `discover.youtube_skip` | info | discover | `number`, `reason` = `unsupported_form` |
| `discover.youtube_unresolved` | warning | discover | `number`, `reason` = `not_found` or `unreadable_page` (with `detail`), as `record.youtube_unresolved` (ADR-73) |
| `discover.youtube_fail` | warning | discover | `number`, `kind`, `status` (int or null), `detail` (string or null). Followed by `InfraFailure` |
| `resolve.progress` | info | resolve | `done`, `total` (after each resolved or gone record) |
| `record.linkfire_gone` | warning | resolve | `number`, `url`, `status` (404 or 410), `elapsed_ms`. The record's links stay, `last_checked` is set to now, the run continues (ADR-74) |
| `record.ok` | info | resolve | `number`, `url`, `fields` (resolved field names), `elapsed_ms` |
| `record.retain` | info | resolve | `number`, `url`, `kept` (field names) |
| `record.fail` | warning | resolve | `number`, `url`, `stage` (`linkfire` or `youtube`), `kind`, `status` (int or null), `detail` (string or null), `elapsed_ms` |
| `run.stop` | warning | resolve | `reason` |
| `github.request` | debug | both | `method`, `path` (no query string), `status` (int or null), `elapsed_ms` |
| `push.ok` | info | both | `commit`, `message` |
| `push.skip` | info | both | `reason` |
| `push.conflict` | warning | both | — |
| `run.end` | info; warning when the browser disposal failed | both | `outcome`, `exit`, and `reason` for `infra_failure`; plus `dispose_exception` (type name) and `dispose_message` when the browser disposal failed after the pipeline returned |
| `run.fatal` | warning | both | `exception` (type name), `message`; plus `dispose_exception` (type name) and `dispose_message` when the browser disposal also failed after the pipeline threw |

- Debug events are emitted only when `LOG_LEVEL=debug`. The level filter drops any event below `LOG_LEVEL`.
- `elapsed_ms` on `record.*` is measured from the start of the record's resolve call, so it includes the `LINKFIRE_PAUSE_MS` wait that precedes a navigation. `resolve.navigate` measures the navigation alone.
- `detail` on `record.fail` is set for `Timeout`, `Extraction` and `BrowserUnavailable`, and null for HTTP status errors (the status field carries the code).
- Never logged: the token, any `Authorization` header, GitHub or HTTP response bodies, raw HTML. Error text carries status codes and short messages only. `[Proposed]`
- Only `Adapters.ConsoleLogger` writes to stdout.

---

## 11. Error model `[Accepted]` principle, `[Proposed]` placement

| Layer | Errors produced | Form |
|-------|-----------------|------|
| Core (`Core.*`, `Catalogue.*`) | validation, parse, duplicate | `Result<_, string list>` |
| Ports (effects) | store, resolve, fetch | typed DUs (`StoreError`, `ResolveError`); fetch uses `string` |
| Adapters | convert every caught exception to a port error | `try ... with` at each port method; no exception escapes |
| Pipelines | map port/core errors to `RunOutcome` | `Result` and `taskResult`; no exceptions created |
| Program | config errors → exit 1; catch-all → `run.fatal`, exit 1 | exit codes only |

Classification in adapters:
- GitHub: 404 → `NotFound`; 401/403 → `Unauthorized`; 409 on PUT → `ShaConflict`; `Malformed` for bad base64, bad JSON, or invariant failures; other failures → `Network` with status code only.
- Linkfire: status 404/410 from the requested host (case-insensitive, after any redirects) → `Ok (PageGone status)`; from another host → `ClientError` (ADR-74, `Outcome.isGoneStatus`, `LinkfireBrowser.statusOutcome`); 401/403/429 → `Blocked`; 5xx → `ServerError`; other 4xx → `ClientError`; any failure during goto, wait for selector or content read (timeouts and other Playwright errors alike) → `Timeout` with `detail`; no items → `Extraction`; Playwright launch failure → `BrowserUnavailable`.
- YouTube Music (ADR-47, ADR-53), one GET of `https://music.youtube.com/playlist?list={listId}`, timeout 30 s, no cookies:

| Condition | Result | Run |
|-----------|--------|-----|
| 2xx, page has exactly one canonical link for an album playlist (the requested one or, re-listed, another `OLAK5uy_` list, ADR-72) and exactly one `MPREb_` browse ID | `Ok (BrowseId browseId)` | continue |
| 2xx, 404 or 410 answered by another host than `music.youtube.com` after a redirect (a consent or "sorry" page) | `YouTubeUnresolved "redirected to <host>"` | stop (soft block) |
| 2xx, unreadable page: no browse ID, several browse IDs, canonical link missing, several, or not an album playlist (for example `href="undefined"`), or body larger than 5 MB (`maxBodyBytes`) | `Ok (UnreadablePage detail)` | continue; no new link; a stored pair for another list id is cleared, a stored link without a list id is kept; `record.youtube_unresolved` / `discover.youtube_unresolved` (`unreadable_page`, `detail`) (ADR-73) |
| 404 or 410 (ADR-74) | `Ok PlaylistNotFound` | continue; field null (a stored pair is cleared, with or without a list id); `record.youtube_unresolved` (`not_found`); any number in a row (ADR-73) |
| 401, 403, 429 | `Blocked status` | stop |
| 5xx | `ServerError status` | stop |
| other 4xx | `ClientError status` | stop |
| other status (for example an unfollowed 3xx), timeout, transport failure | `YouTubeUnresolved` (unexpected status) or `Timeout` (exception type in `detail`) | stop |

---

## 12. Testing strategy `[Proposed]`

Test project: `tests/KassettenWechsler.Linkfire.Tests.fsproj`. Keep `tests/CatalogueTests.fs` (7 tests) unchanged.

| Module | Test type | What to cover |
|--------|-----------|---------------|
| `Catalogue.TkkgCatalogue` | fixture (existing) | parse rules, direct vs Linkfire, crawl stop rules, errors, duplicates. Add: `pageUrl` format; text trim. |
| `Catalogue.LinkfireExtraction` | fixture | the saved Linkfire page at `tests/fixtures/linkfire/` (copy of `/tmp/tkk_lnk.html`); zero items; blank `longdesc` skipped |
| `Core.Providers` | unit | each provider host; exact host match (evil subdomains, path/query lookalikes, non-https); non-provider hosts match nothing; first match per provider; table guards G2 to G4 (ADR-61) |
| `Core.Validation` | unit | empty list; bad URL; bad number; Linkfire/direct XOR; duplicate number |
| `Core.RecordCodec` | unit | round trip; snake_case keys; all keys present with `null`; 2-space indent; trailing LF; rejects duplicate numbers, non-array, bad URL, `LastChecked` on direct record; `storedKeys` equal the encoded keys (G1, ADR-61); a fixture written by the codec before ADR-57 to ADR-59 decodes and re-encodes byte-identically |
| `Core.Reconcile` | unit | one test per `MergeCase` row in §9; precedence (case 3 with metadata change); delete; insert; counts; sorted output |
| `Core.Resolution` | unit | queue order (nulls first, then time, then number); due filter and fresh count (ADR-69, cases in §16.4); cap smaller and larger than the due list (ADR-71); `applyResolved` keeps fields on `None`; `Retained` kind; merge preserves original order and only changes resolved records |
| `Config` | unit | missing token; bad repo format; defaults (incl. `RecheckDays` = 7, `MaxRecords` = 30); `LINKFIRE_RECHECK_DAYS` and `LINKFIRE_MAX_RECORDS` range and format; `Secret` redaction |
| `Outcome` | unit | exit code mapping |
| `Pipelines.Discover` | fake ports | crawl error → no `Read`/`Write` call; empty scrape → no write; no changes → `CleanNoOp`, no write; `ShaConflict` → `InfraFailure`; success → one write with exact message and base SHA; an unreadable YouTube page or any number of 404s → written with the field null and a warning, no `InfraFailure` (ADR-73) |
| `Pipelines.Resolve` | fake ports | empty queue → resolver never called; all records fresh → resolver never called, no write, `resolve.queue` with `count` 0 and `fresh`; fresh records written back unchanged; block on record 2 of 3 → `StoppedPushed`, one write with 1 record; block on record 1 → `StoppedFirst`, no write; `BrowserUnavailable` → `InfraFailure`; `ShaConflict` after partial → `InfraFailure`; cap smaller than the due list → only the first N resolved, pushed, `Pushed` (exit 0), `deferred` logged; cap larger than the due list → all resolved; a failure before the cap → exit 2 or 3 as before; an unreadable YouTube page on record 2 of 3 → all three resolved, the second without YouTube, `unreadable_page` warning, exit 0; any number of 404s in a row → no stop; a YouTube 403 → stop (ADR-73); a Linkfire 404/410 on record 2 of 3 → the others resolved, the gone record byte-equal except `LastChecked` = now, `record.linkfire_gone`, message `…, 1 gone`, exit 0; a gone page on the only due record → the bump is pushed, exit 0; a gone page counts toward the cap; a block after a gone page → `StoppedPushed`; Linkfire 400 → stop (ADR-74) |
| `Adapters.GitHubStore` | fake `HttpMessageHandler` | status mapping (404, 401, 403, 409, 500); base64 handling; request body shape |

Out of scope for the unit tests: live tkkg.de, live GitHub, live Linkfire, real Playwright browser, the workflows, performance, concurrency. The opt-in live tests in `integration_tests/` (gate `LINKFIRE_LIVE_TESTS=1`) cover live tkkg.de, including a crawl of at least two pages (ADR-64), and one Linkfire resolve through a real Chromium; live GitHub stays untested. The release workflow checks the archive layout and that the executable starts (§16.5); the first manual runs in the data repository are the smoke test of the deployment (§16.1). The opt-in browser test `integration_tests/BrowserTests.fs` (gate `LINKFIRE_BROWSER_TESTS=1` or `LINKFIRE_LIVE_TESTS=1`) drives `LinkfireBrowser` through a real Chromium against a local `HttpListener`: a direct 404 and 410 and a same-host redirect to a 404 give `PageGone`, a redirect to another host (127.0.0.1 to localhost) giving 404 gives `ClientError 404`, and a 403 gives `Blocked 403` (ADR-74).

---

## 13. Decisions (ADR log)

| ID | Decision | Status | Note |
|----|----------|--------|------|
| ADR-01 | Two commands (`discover`, `resolve`) in one binary; one-shot; externally scheduled | Accepted | Was §2.1 "proposed" in v0.1 |
| ADR-02 | GitHub JSON file is the only state; base-SHA-guarded writes; conflict fails loudly; no auto-merge or retry | Accepted | |
| ADR-03 | Discover is all-or-nothing; exit codes 0/1 only | Accepted | |
| ADR-04 | Resolve stops on any `ResolveError`; pushes partial results if ≥1 success; exit 2/3 | Accepted | |
| ADR-05 | Discover reconciles the full catalogue by `Number`; absent records deleted; Linkfire URL change clears links and `LastChecked` | Accepted | spec §3.3 |
| ADR-06 | Discover uses HTTP + HtmlAgilityPack only; Playwright is for Resolve only | Accepted | corrects v0.1 |
| ADR-07 | Pagination `?page=N` from 0; stop at empty page or all-seen page | Superseded by ADR-64 | |
| ADR-08 | Linkfire-sourced iff the "Jetzt anhören" span is in the entry; Discover never calls Linkfire | Accepted | |
| ADR-09 | Names: `KassettenWechsler.Linkfire`, `src/KassettenWechsler.Linkfire.fsproj`, `tests/KassettenWechsler.Linkfire.Tests.fsproj` | Accepted | never `AlbumShuffler` |
| ADR-10 | Old `LinkfireRecord` and superseded docs (`spec.md`, `architecture.md`, `todos.md`, `README.md`) removed | Accepted | |
| ADR-11 | F# on .NET 10; pure core; effects at edges; `Result` values; no exceptions across core | Accepted | |
| ADR-12 | Ports are F# records of functions returning `Task<Result<_,_>>`; pipelines take ports as arguments; `Program.fs` is the only composition root | Proposed | §4 |
| ADR-13 | Compile order and layering as in §2 | Proposed | |
| ADR-14 | TKKG and Linkfire selectors, URLs and provider rules hardcoded in code; no selector or config files | Proposed | §5.2, §5.3 |
| ADR-15 | Linkfire: Playwright fetches HTML and status; pure parser extracts provider URLs; zero items = `Extraction` error | Proposed | §5.3 |
| ADR-16 | Reconciliation as `MergeCase` precedence table; output sorted by `Number` | Proposed | §9 |
| ADR-17 | Empty candidate list is a validation failure; this is the only mass-deletion guard (no percentage threshold) | Accepted | user decision, OQ-2 |
| ADR-18 | No commit when nothing changed (Discover) or queue empty (Resolve); no browser launched if queue empty | Proposed | exit 0 |
| ADR-19 | Missing repo file is an error (`NotFound` → exit 1); the user creates the repo and file by hand | Accepted | user decision, OQ-1 |
| ADR-20 | Config from env vars only, pure `Config.load`; token in `Secret` type | Proposed | §5.1 |
| ADR-21 | JSON-lines logging to stdout; event list in §10; no secrets, no bodies | Proposed | |
| ADR-22 | No in-process HTTP retry; the ported 5×5 s retry is removed | Accepted | user confirmed; retries may return in a later version |
| ADR-23 | Browser: one per Resolve run, launched lazily, disposed on every path; `BrowserUnavailable` → exit 1; pacing `LINKFIRE_PAUSE_MS` default 60000 ms (user decision; configurable) | Accepted | |
| ADR-24 | Commit messages: discover per spec §3.4; resolve `resolution: N resolved, M retained` (plus `, K gone` when K > 0, ADR-74) | Proposed | |
| ADR-25 | JSON file: top-level array; snake_case keys; all keys always written; `null` explicit; 2-space indent; LF; trailing newline; `last_checked` as `yyyy-MM-ddTHH:mm:ssZ` | Proposed | spec §3.4 |
| ADR-26 | Timeouts: HTTP 30 s; Playwright navigation and item wait 30 s | Proposed | |
| ADR-27 | Usage error exits 1 | Proposed | |
| ADR-28 | Playwright browser binaries are installed at deploy time, not by the app (the port ran `install` on every start) | Superseded | Chromium is installed at runtime by Microsoft.Playwright.Program.Main([|"install"; "chromium"|]) on first browser use (user decision) |
| ADR-29 | Provider ignore list (`napster`, `www.amazon.de`) applies to catalogue links; applied to Linkfire links too | Superseded by ADR-31 | the ignore list is removed; those hosts are simply not providers |
| ADR-30 | GitHub access uses plain `HttpClient` against the REST Contents API; no GitHub client NuGet package | Accepted | user decision |
| ADR-31 | Providers are exactly Spotify (`open.spotify.com`), Apple Music (`music.apple.com`, `geo.music.apple.com`, `geo.itunes.apple.com`), Amazon Music (`music.amazon.com`, `music.amazon.de`) and Deezer (`www.deezer.com`). A URL matches only by exact https host, never by string prefix. No ignore list. Applies to catalogue and Linkfire links alike | Accepted | user decision; supersedes ADR-29 |
| ADR-32 | Stored JSON is strict: every record key must be present (nullable keys as explicit `null`); a missing key is `Malformed` (fail fast, no write). `[]` is a valid empty file. Refines ADR-25 | Accepted | user decision |
| ADR-33 | Accepted risk: a browser crash that takes the process down ends the run without a write. No partial-push logic for mid-run `BrowserUnavailable` | Accepted | user decision for this version |
| ADR-34 | Accepted risk: catalogue fail-fast. A blank description, missing episode number, duplicate number or an empty page with errors fails the whole crawl with no write. No leniency | Accepted, amended by ADR-63 | user decision; a missing episode number is now a skip |
| ADR-35 | Accepted risk: non-timeout Playwright failures during navigation map to `Timeout` (current behaviour kept) | Accepted | user decision |
| ADR-36 | Real-browser smoke test of `LinkfireBrowser` is postponed; not attempted | Superseded | the opt-in live tests in `integration_tests/` resolve one Linkfire page through Chromium (README "Live integration tests") |
| ADR-37 | Browser failures keep the category `Timeout`, and `Timeout` carries a `detail` string (stage, exception type, message). `LinkfireResolver.Resolve` takes the episode number as well as the URL so the adapter can log `resolve.navigate` with it. Logs only; no change to outcomes or exit codes | Proposed | refines ADR-35; logging brief |
| ADR-38 | `DiscoverPorts` gains a `Clock`, used only for `elapsed_ms` in `catalogue.page`. `Reconciliation` carries per-number decisions for the debug `discover.reconcile` event. Reconciliation results unchanged | Proposed | refines §4 note; logging brief |
| ADR-39 | Blacklisted catalogue titles excluded by exact trimmed title; reasons: site data error (a special listed under a regular episode's number); keyed by title. Five entries: the live album (236), Die Weihnachtsgeiseln (239), two advent calendars (221, 208) and the Neuaufnahme (209). Amended by ADR-66: the titles live in `config/blacklist.txt`, not in code | Accepted | user decision; three entries added 2026-12-11 |
| ADR-40 | Chromium is installed at runtime by `Microsoft.Playwright.Program.Main(["install"; "chromium"])` on first browser use (once per `Session`, before launch). A non-zero exit code or exception yields `BrowserUnavailable` with the reason in `detail`; the exit code is logged, the installer output is not | Accepted | user decision; supersedes ADR-28 |
| ADR-41 | Stored URLs are https only (user decision) | Accepted | `http` rejected by `Core.Validation` and `Core.RecordCodec`; `Core.Providers` drops http provider links |
| ADR-42 | New nullable provider field `youtube_music_url`, same sourced-state rules as the other provider fields | Accepted | youtube_music_design D1 |
| ADR-43 | Stored YouTube URL is the browse form `https://music.youtube.com/browse/MPREb_...` | Accepted | youtube_music_design D2 |
| ADR-44 | YouTube host is `music.youtube.com` only, exact https; `youtube.com` and `www.youtube.com` are not providers | Proposed | youtube_music_design §2.1 |
| ADR-45 | Playlist conversion: `/playlist` path, single `list` value with `OLAK5uy_` shape; any other form dropped, never stored | Proposed | youtube_music_design §2.2 |
| ADR-46 | Browse ID: pure parser `Catalogue.YouTubeMusicPage.browseIdOf` returning `Result`; canonical link must name the album; exactly one distinct `MPREb_` token; checked on one saved page only | Proposed | youtube_music_design §2.3 |
| ADR-47 | YouTube failures: 401/403/429, 5xx, other 4xx, timeouts and changed pages stop the run; a 404 leaves the field null with a warning, and three consecutive 404s in one run stop it as `YouTubeUnresolved` (`NotFoundStopThreshold` = 3, reset by any found page; a non-404 error is not counted). Amended by OQ-Y2: "no browse ID" is `YouTubeUnresolved` (stop), not a warning | Amended by ADR-73 | youtube_music_design §6.2; OQ-Y2. ADR-73 makes unreadable pages and 404s per-album warnings and removes the 404 threshold |
| ADR-48 | A stored non-null YouTube value is reused without a request only while its `youtube_list_id` equals the current list id (ADR-55); otherwise it is looked up again | Proposed | youtube_music_design §6.1 |
| ADR-49 | One shared pacer (`Adapters.Pacer`) for Linkfire and YouTube requests; first request of the run unpaced; YouTube fetches paced like Linkfire (OQ-Y3) | Accepted | youtube_music_design §6.3; OQ-Y3 |
| ADR-50 | Discover derives YouTube links like Resolve (amended by OQ-Y4: the catalogue does give playlist-form links). Supersedes the design's "Discover never fetches YouTube" and "drop at classification" | Accepted | OQ-Y4; see ADR-53 |
| ADR-51 | Codec and validation require the canonical browse form for `youtube_music_url` (no query, no fragment) | Accepted | youtube_music_design §3.3; OQ-Y5 |
| ADR-52 | Stored browse URL is canonical: scheme, host and path only, query dropped | Accepted | youtube_music_design §2.2; OQ-Y1 |
| ADR-53 | Port `YouTubeMusicLookup.BrowseIdOf` takes the episode number (as `LinkfireResolver` does) for the `youtube.lookup` log. One derivation path `Pipelines.YouTubeStep.derive` for Resolve and Discover. Discover runs the derivation after Read and before validation, and stops with no write on a YouTube error. Adds `ResolveError.YouTubeUnresolved` (`kind` `youtube_unresolved`) and `Outcome.youtubeErrorText`. Amended by ADR-73: the port returns `BrowseLookup`, `YouTubeUnresolved` remains only for an unexpected HTTP status, and Discover stops only on a failed request | Proposed | design §6.4, §5; OQ-Y2, OQ-Y4 |
| ADR-54 | `LINKFIRE_PAUSE_MS` is read and validated for `discover` and `resolve` alike (used by the shared pacer). An invalid value is an error for both: no silent fallback | Accepted | §5.1; supersedes the "resolve only" validation and the earlier fallback for `discover` |
| ADR-55 | Stored `youtube_list_id` (nullable, `OLAK5uy_...`) is written with `youtube_music_url`. A stored browse URL is reused without a request only when its list id equals the current album list id; otherwise the browse ID is looked up again. A 404 for a changed list id clears the stored pair (no null-preservation) | Accepted | youtube_music_design §3.2, §6.1; M1 review |
| ADR-56 | Classification prefers an album-form YouTube link (browse or album playlist) over other `music.youtube.com` links; the first YouTube link is kept only when none is album-form | Accepted | youtube_music_design §3.1; m3 review |
| ADR-57 | Provider links are nested: `Record.Links` and `CandidateRecord.Links : ProviderLinks`. The YouTube URL and its list id are one value `ProviderLinks.YouTube : YouTubeLink option` (`{ Url; ListId }`), so a list id without a URL cannot be represented; only the codec rejects it, at the JSON boundary, with today's messages. `YouTubeStep.Derived` carries `YouTubeLink option`; `derive` takes the stored `YouTubeLink option`; `storedDerivation` is removed. No `Map<Provider, _>`. Stored JSON unchanged | Accepted | user decision; provider_links_design §3; amends §3.1 (shape Accepted, OQ-P1) and the ADR-53 signature |
| ADR-58 | One provider table in `Core.Providers`: public `Provider` union, `Keys` literals, `ProviderSpec` (key, extra keys, hosts, URL rule, `Url` and `Keep` accessors), `spec` (one exhaustive match) and `all` (stored key order). Every "all providers" operation derives from the table, from `Providers.empty`, or from record equality. No reflection in production code. No general `Constants` module | Accepted | user decision; provider_links_design §4 |
| ADR-59 | `RecordDto` stays flat; its provider attributes use `Core.Providers.Keys`. `RecordCodec.storedKeys` (record keys plus table keys) replaces `requiredKeys`. Per-field mapping exists only in `toDto` and `linksOfDto`. One `Core.Validation.linkErrors` serves candidates and stored records; message texts and order unchanged except that the unreachable candidate orphan-list-id message is removed | Accepted | user decision; provider_links_design §5, §10 |
| ADR-60 | The YouTube Music host and URL forms are defined once, in `Core.YouTubeMusic` (`Host`, `browseUrl`, `playlistUrl`). The provider table, `Catalogue.YouTubeMusicPage` and `Adapters.YouTubeMusicHttp` use them. Hosts exist only in the provider table | Accepted | user decision; provider_links_design §6 |
| ADR-61 | Guards for the single definition: FS0025 (incomplete match) is a compile error in `src`. Tests: G1 stored keys equal the encoded keys in order; G2 `Provider` cases equal the table (reflection in tests only); G3 the table owns every `ProviderLinks` slot; G4 hosts are unique and classify into their slot | Accepted | user decision; provider_links_design §9 |
| ADR-62 | No magic strings. A literal whose meaning is shared or matched elsewhere (log event and field names, env var names, tags, JSON keys, hosts, URLs, selectors, patterns, headers, timeouts) has one named home in the module that owns the concept; a value used by two modules lives in the lower one. No general `Constants` module. Log event and field names live in `Log` (`Log.Event`, `Log.Field`), next to the `Logger` port, and every `Logger.Emit` call and field list uses them; a test pins every name. Closed sets of tags are unions with one name function (`Service`, `SkipReason`, `DropReason`, `LoadStage`). Message sentences built in one place stay inline. Supersedes "Log event names: emit sites" in provider_links_design §4.3 and moves the record keys from `Core.RecordCodec` to `RecordKeys` (`Core/RecordKeys.fs`, compiled right after `Model.fs`, so Model stays types-only). The log `ts` format is `Log.timestampFormat`, separate from the storage format `Core.RecordCodec.timestampFormat` (same value today; the two contracts may change independently). `Config` parses `LOG_LEVEL` with `Log.levelName`, so the accepted values are the logged level names. Command names are literals in `Program.Command`, used by `name`, `tryParse` and the usage line | Accepted | user decision: no magic strings; constants live with their owning module; log names in the log module |
| ADR-63 | A catalogue entry with a title but no episode number (a seasonal special) is skipped and logged as `discover.skip` with `reason` = `no_episode_number`; it is never stored. Blacklisted titles log `reason` = `blacklisted`. Amends ADR-34 for missing numbers only | Accepted | user decision: seasonal releases appear every year and the site data is not ours to fix |
| ADR-64 | The catalogue crawl starts at `?page=1` (`TkkgCatalogue.firstPage`). tkkg.de numbers its pages from 1 and serves `?page=0` as a copy of `?page=1`, so a crawl from 0 took page 1 for a repeat and stopped after the first page; `discover` would then have deleted every record listed on later pages. The repeat check also compares skipped titles, so a repeated page of skipped entries ends the crawl. The live crawl test requires at least two pages with entries | Accepted | user decision; supersedes ADR-07; found by the live test on 2026-12-11 |
| ADR-65 | Both commands run in GitHub Actions in this (public) repository, one workflow each: `.github/workflows/discover.yml` (Fridays 03:17 UTC, when new episodes usually appear) and `.github/workflows/resolve.yml` (hourly). One run at a time across both (shared concurrency group `linkfire-data`). The records live in the private repository `AlbumShuffler/linkfire-data`, written with a fine-grained token in the secret `DATA_REPO_TOKEN` (Contents read and write on that repository only). `GITHUB_PATH` and `GITHUB_REF` are renamed to `LINKFIRE_DATA_PATH` and `LINKFIRE_DATA_BRANCH`, because the Actions runner sets those names and a workflow cannot override them. Exit 2 passes the workflow run with a warning; 1 and 3 fail it | Superseded by ADR-67 | user decision: public tool repository, private data repository. The rename of `GITHUB_PATH`/`GITHUB_REF`, the schedules, the concurrency group and the exit-code mapping carry over into ADR-67; the workflows' location, the `DATA_REPO_TOKEN` token and the per-run build do not |
| ADR-66 | The blacklist is a file, `config/blacklist.txt` (path `LINKFIRE_BLACKLIST_PATH`, default relative to the working directory), so it changes without a code change. Format: one exact tkkg.de title per line, trimmed; blank lines and whole-line `#` comments ignored (`Catalogue.TkkgCatalogue.parseBlacklist`, pure). `Program.loadBlacklist` reads it before the crawl; a missing or unreadable file is `InfraFailure`, never an empty blacklist. `parsePage`, `crawlObserved`, `crawl` and `Pipelines.Discover.run` take the set as a parameter. The blacklist also takes regular episodes that cannot be resolved: 218 "Schutzgeld für Dämonen", whose YouTube Music playlist names another playlist as canonical and stopped every resolve run (ADR-47). A blacklisted episode is deleted from the records by the next `discover`, with all of its links. Amended by ADR-68: the file stays in this repository and ships in the release archive, so a change takes effect with the next release the data repository runs | Accepted | user decision 2026-12-11; location confirmed 2026-12-12 |
| ADR-67 | **Workflows live in the data repository.** `discover` and `resolve` run as GitHub Actions in the private repository `AlbumShuffler/linkfire-data`, which owns `.github/workflows/discover.yml` and `.github/workflows/resolve.yml` and runs a released build of the tool (ADR-68). This repository keeps no scheduled workflow; its `discover.yml` and `resolve.yml` are deleted. Each workflow writes with the data repository's own `GITHUB_TOKEN` (`permissions: contents: write`, nothing else). The `DATA_REPO_TOKEN` secret and its fine-grained token are retired. Unchanged from ADR-65: discover on Fridays at 03:17 UTC (plus a second run at 09:17 UTC, a Proposed detail below), resolve hourly at minute 42, both also `workflow_dispatch`; one concurrency group `linkfire-data` with `cancel-in-progress: false`; exit 0 passes, resolve exit 2 passes with a warning, 1 and 3 fail; `LINKFIRE_DATA_PATH`/`LINKFIRE_DATA_BRANCH`. Runner: GitHub-hosted `ubuntu-24.04`, named on one `runs-on` line per workflow. Budget: 2,000 min/month, billed per job and rounded up to the minute, so a run with nothing due must end within 60 s: no `setup-dotnet`, no build, no browser step (ADR-70). Estimate about 895 to 1,040 min/month (§16.2). *Proposed details:* `GITHUB_REPO` = `${{ github.repository }}`; workflow steps use only bash, curl, tar and coreutils, so a self-hosted Linux x64 runner can take over by changing the `runs-on` line; `timeout-minutes` discover 60, resolve 180 (at most `LINKFIRE_MAX_RECORDS` = 30 records per run at a worst case of 3.5 min each is 105 min, ADR-71); repository variables `LOG_LEVEL`, `LINKFIRE_PAUSE_MS`, `LINKFIRE_RECHECK_DAYS`, `LINKFIRE_MAX_RECORDS` and dispatch input `recheck_days` are passed through; discover also runs on Fridays at 09:17 UTC, because it is idempotent and a second run repeats a 03:17 run that was cancelled; dispatch inputs reach shell steps only through `env:` (§16.8). Consequences: job logs are private now; commits are authored by `github-actions[bot]` and trigger no other workflow; a newer pending run in the group replaces an older pending one, so a resolve run lasting past Friday 03:42 can cancel that week's pending 03:17 discover (shown as Cancelled); the 09:17 run repeats it the same day | Accepted | user decisions 1, 4, 5, 6, 7 and 9 (2026-12-12); details Proposed. Supersedes ADR-65 |
| ADR-68 | **Release pipeline and version selection.** A pushed tag `v*` runs `.github/workflows/release.yml` in this repository: unit tests, a self-contained `linux-x64` publish, and an archive `kassettenwechsler-linkfire-linux-x64.tar.gz` attached to a GitHub Release. The archive holds everything a run needs. Its root is the run's working directory, with the executable `KassettenWechsler.Linkfire`, the Playwright driver `.playwright/`, `config/blacklist.txt` (found by the ADR-66 default) and `VERSION` (the tag). This repository stays public, so the data repository downloads without a token. Version selection in the data repository, in this order: `workflow_dispatch` input `tools_version` > repository variable `TOOLS_VERSION` > the latest release. "Latest" is GitHub's Latest release, fetched by the `releases/latest/download/<asset>` URL. Never the first entry of the tags API, which is not version-sorted (the flaw in Albums' `update.yml`). *Proposed details:* tags must match `vMAJOR.MINOR.PATCH` with an optional `-suffix` of dot-separated non-empty identifiers (`[0-9A-Za-z-]`); a suffix makes a pre-release, which never becomes Latest but can be pinned; a release without a suffix must point to a commit on `main`, and becomes Latest only when its tag sorts at or above the current Latest (`sort -V`; no Latest yet → it becomes Latest); otherwise it is published without becoming Latest and the run warns; the release workflow checks out without persisted credentials; the release is created as a draft and published after the upload, so Latest never lacks the asset; one data-repository script `.github/scripts/fetch-tool.sh` downloads and checks the archive for both workflows (§16.7); not single-file, not trimmed (the Playwright driver must be on disk) | Accepted | user decisions 1, 2 and 3 (2026-12-12); details Proposed |
| ADR-69 | **Re-check window.** `resolve` queues a Linkfire-sourced record only when it is due: `last_checked` is null, or `now − last_checked ≥ N days`. N is `LINKFIRE_RECHECK_DAYS`, default 7, configurable. Order among due records is unchanged: null first, then oldest, ties by number. A failed record keeps its `last_checked` and stays due. Discover's resets (`Inserted`, `ResetForReresolution`, `SwitchedToLinkfire`) set `last_checked` to null, so those records are due on the next run. *Proposed details:* the boundary is inclusive (exactly N days is due); range `0`–`365`, digits only, `0` = every run (the old rule); an invalid value is a config error for both commands, like ADR-54, because `Config.load` does not know the command; a `last_checked` in the future is fresh; `Core.Resolution.queue now recheck records` returns `ResolveQueue { Due; Fresh }`; `Pipelines.Resolve.run recheckDays ports`; `resolve.queue` gains `fresh` and `recheck_days` (`Log.Field.Fresh`, `Log.Field.RecheckDays`). Consequence: a change on a Linkfire page reaches the record within N days plus one run. Amends spec §4.1 and adds §4.4 | Accepted | user decision 2026-12-12 (value 7 not yet confirmed, OQ-D1); details Proposed |
| ADR-70 | **No Chromium step on the empty-run path.** The data-repository workflows on GitHub-hosted `ubuntu-24.04` have no `playwright install`, no `--with-deps` and no `actions/cache`. The app's lazy install (ADR-40) downloads Chromium to `~/.cache/ms-playwright` only when the first due record needs the browser. A run with nothing due never downloads or launches it (ADR-18). System libraries come from the runner image, which ships Google Chrome and Chromium; their packages pull in the libraries Playwright's Chromium needs. This is not yet proven for this archive, so it is checked once at cutover (§16.1 step 6). Why no cache: a restore of about 250 to 300 MB would run before the app knows whether there is work, costing seconds on all ~730 runs/month to save a 15 to 30 s download on the few busy runs, which last minutes anyway. Why no `--with-deps`: it runs apt on every run, including empty ones. *Contingency* if a launch fails with Playwright's "Host system is missing dependencies" (`browser_unavailable`, exit 1): add a step before the run, `sudo ./.playwright/node/linux-x64/node ./.playwright/package/cli.js install-deps chromium`, in the archive directory, gated by repository variable `CHROMIUM_INSTALL_DEPS == 'true'`. Keep it only if empty runs still end within 50 s. Otherwise move `resolve` to a self-hosted runner, where the libraries are installed once and the browser cache persists. Reconsider the cache if the Playwright download fails more than once a month or busy runs become a third of all runs | Proposed | refines ADR-40; replaces ADR-65's per-run "install --with-deps + cache" step |
| ADR-71 | **Per-run cap.** `resolve` resolves at most `LINKFIRE_MAX_RECORDS` due records per run, taken from the head of the due queue (ADR-69 order). Default 30, range `1`–`500`, decimal digits only; an invalid value is a config error for both commands, like ADR-54 and ADR-69. Reaching the cap is a normal end: the resolved records are pushed and the run exits 0 (`Pushed`), not 2. The records beyond the cap stay due and the next hourly runs take them, oldest first. A failure before the cap keeps ADR-04 (exit 2 or 3). `resolve.queue` gains `deferred` (due records left for later runs) and `max_records`; `count` is the number this run will visit (`Log.Field.Deferred`, `Log.Field.MaxRecords`). `Core.Resolution.capped maxRecords queue`; `Pipelines.Resolve.run` takes `Settings { RecheckDays; MaxRecords }`. Why: a resolve run killed by the job timeout commits nothing and the next hourly run repeats the same work, burning minutes every hour; and records resolved together in one run come due together N days later. With the cap, a worst-case run (30 × 3.5 min = 105 min) ends within the 180-min timeout (ADR-67), and a backlog larger than the cap is spread over consecutive runs that each commit. Keep the cap at 50 or below while the timeout is 180 min | Proposed | QA review 2026-12-12; amends ADR-69 (queue) and the timeout reasoning of ADR-67 |
| ADR-72 | **Re-listed albums.** YouTube Music serves a re-listed album under its old list id but names the new `OLAK5uy_` list as canonical (seen for 218 and 219). `browseIdOf` accepts a canonical link to any album playlist URL, not only the requested one; exactly one distinct `MPREb_` token is still required, so a really changed page still stops the run (since ADR-73 it is a per-album warning instead). The stored `youtube_list_id` stays the requested (Linkfire) one, so reuse (ADR-55) keeps working. Amends ADR-46 and ADR-47. 218 comes off the blacklist (ADR-66) | Accepted | user decision 2026-12-12 |
| ADR-73 | **Only a failed request stops a run; one album's YouTube page never does.** `YouTubeMusicLookup.BrowseIdOf` returns `Result<BrowseLookup, ResolveError>` with `BrowseLookup = BrowseId of string \| PlaylistNotFound \| UnreadablePage of detail`. Every `browseIdOf` error (no or several browse IDs; canonical missing, several, or not an album playlist) and a body over `maxBodyBytes` is `UnreadablePage`. `Pipelines.YouTubeStep.derive` turns `PlaylistNotFound` into `NotFound` and `UnreadablePage` into `Unreadable (detail, kept)`. A lookup only happens when nothing is stored, the stored link has no list id, or the list id changed (ADR-55). `NotFound` clears a stored link in every case: YouTube says the album's playlist does not exist. `Unreadable` clears a stored link for another list id, which belongs to another album, but keeps (`kept`) a stored link without a list id, because a page problem is no evidence against it; Resolve then reports the record as `Retained` (`kept` = `youtube_music_url`) and Discover leaves the record unchanged. A 2xx, 404 or 410 answered by another host after a redirect (a consent or "sorry" page) is not an album answer but a soft block: `YouTubeUnresolved "redirected to <host>"`, which stops the run. Logged as `record.youtube_unresolved` / `discover.youtube_unresolved` (warning) with `reason` = `not_found`, or `unreadable_page` plus `detail` (`YouTubeStep.UnreadablePageReason`). The three-404 rule (`NotFoundStopThreshold`) and its counter are removed: no number of 404s stops a run. The stop/continue decision is in the type, not in message text. Still stopping: YouTube 401/403/429, a redirect to another host and other unexpected statuses (`YouTubeUnresolved`), 5xx, other 4xx and timeouts; every Linkfire error, including `Extraction` (a Linkfire block often looks like an empty page); `BrowserUnavailable`. Cost: a YouTube page change that hits every album stores every record of a run without its YouTube link, with a warning each, until a fix and the next re-check (ADR-69). Amends ADR-47, ADR-53, ADR-72 and OQ-Y2 | Accepted | user decision 2026-12-12, after episode 225 (`<link rel="canonical" href="undefined">`) stopped production resolve |
| ADR-74 | **A gone Linkfire page does not stop resolve.** Extends ADR-73. `LinkfireResolver.Resolve` returns `Result<LinkfirePage, ResolveError>` with `LinkfirePage = PageLinks of ProviderLinks \| PageGone of status`. A navigation status of 404 or 410 (`Outcome.isGoneStatus`, mapped in `LinkfireBrowser.statusOutcome requestedUrl finalUrl status`) is `PageGone` only when the final response URL has the requested URL's host (case-insensitive). A 404 or 410 from another host after a redirect may be a block or WAF page, so it stays `ClientError` and stops the run, as the YouTube redirect soft block does (ADR-73). A missing Linkfire link (for example `https://TKKG.lnk.to/-999XX-doesnotexist`) answers a plain 404 on the same host with no redirect, so the real case is `PageGone`. For `PageGone`: the record is not resolved, its links stay byte-equal, and `last_checked` is set to now, so it waits for the re-check window (ADR-69) instead of heading the queue and stopping every run. Logged as `record.linkfire_gone` (warning; `number`, `url`, `status`, `elapsed_ms`). It counts toward `LINKFIRE_MAX_RECORDS` and toward `resolve.progress`. The commit message adds `, K gone` when K > 0 (`resolution: 2 resolved, 0 retained, 1 gone`). A run whose only non-successes are gone pages ends as `Pushed`, exit 0, and a run that only met gone pages still pushes the bumps. A later stop keeps the ADR-04 rules, but a gone page's bump counts as written, so a stop after it is `StoppedPushed` (exit 2: something was pushed); `StoppedFirst` (exit 3) still means nothing was written. A YouTube 410 is `PlaylistNotFound`, like 404. Unchanged: every other Linkfire 4xx (400, 405, …) is `ClientError` and stops; 401/403/429 are `Blocked`; timeouts, 5xx, `Extraction` and `BrowserUnavailable` stop. Cost: a Linkfire page that is gone for a while is re-checked once per window and keeps its old links meanwhile | Accepted | user decision 2026-12-13 |

---

## 14. Open questions

| ID | Question | Blocks | Recommendation |
|----|----------|--------|----------------|
| OQ-1 | Resolved: the repo file does not exist yet. The user creates the GitHub repo and the JSON file by hand. | — | Initial content `[]`. Discover fails on `NotFound` (ADR-19). |
| OQ-2 | Resolved: the only mass-deletion guard is the empty-candidate check (ADR-17). No percentage threshold. | — | None. |
| OQ-3 | Superseded: the napster and amazon.de ignore list is removed; provider hosts are exact (ADR-31). | — | None. |
| OQ-4 | Resolved: the saved Linkfire page is at `/tmp/tkk_lnk.html`. The implementer copies it to `tests/fixtures/linkfire/`. | — | None. |
| OQ-5 | Resolved: the catalogue retry is removed (ADR-22). Retries may return in a later version. | — | None. |
| OQ-P1 to OQ-P3 | Provider links (`provider_links_design.md` §12). Answers: P1 yes, nested `Links` and the YouTube pair (ADR-57); P2 yes, `new_spec.md` §2 and §2.1 list all eleven stored keys; P3 no, raw and derived YouTube links share one type for now. | — | Resolved |
| OQ-Y1 to OQ-Y5 | YouTube Music (`youtube_music_design.md` §10). Answers: Y1 query dropped (ADR-52); Y2 changed page is an error that stops the run (ADR-47, ADR-53), reversed by ADR-73 (a per-album warning); Y3 shared pacer, one extra pause per fetch (ADR-49); Y4 yes, playlist links are derived in Discover too (ADR-50); Y5 codec and validation enforce the browse form (ADR-51). | — | Resolved |
| OQ-D1 | Is 7 days the right re-check window? Owner: user. | Nothing; only the default value in `Config` and README | Keep 7. It fits the budget with room up to about 120 Linkfire records (§16.2). Change it without a release through the data repository variable `LINKFIRE_RECHECK_DAYS`. Do not go below 2 at today's 30 records |
| OQ-D2 | Does `main` in `AlbumShuffler/linkfire-data` have a branch rule or ruleset (required pull request, required status check, signed commits) that blocks a direct Contents API commit by `github-actions[bot]`? Owner: user. | Cutover §16.1 step 5 | Leave `main` unprotected for the bot, or add `github-actions` to the bypass list. If a rule blocks it, every write fails as `Unauthorized` or `Network` (exit 1) |
| OQ-D3 | Turn on immutable releases in `AlbumShuffler/linkfire` (Settings → General → Releases)? Owner: user. | Nothing | Yes. The data repository runs whatever is Latest with write access to the records, and immutability stops a published archive from being swapped. The draft-then-publish flow of §16.5 works with it |

---

## 15. Changes from `new_architecture.md` v0.1, and deviations from the port

Changes from `new_architecture.md`:
- §1 "selectors in config" and §3.2 selector files (`catalogue_selectors.json`, `linkfire_selectors.json`): removed (ADR-14).
- §2.1 single binary: decided (ADR-01).
- §3.3 `Browser.crawlCatalogue`: replaced by `CatalogueFetch` over HTTP. Playwright is used only for Linkfire (ADR-06).
- §4.1 `MergeAction`: replaced by `MergeCase` plus pure `reconcile` (§9). `Unchanged` added; the eight table rows map to the cases.
- §4.2 `CandidateRecord`: keeps PascalCase names from the port, not the camelCase shown there.
- §6.1 `Record`: `Number` is the key; `LastChecked` is `DateTimeOffset option`.
- §6.2 Linkfire `FieldSpec` DSL: removed (§5.3).
- §6.3 / §8.2 exit codes: Discover produces 0/1 only (ADR-03).
- §7 effect boundaries: `Pipelines` receive ports, and only adapters do I/O (§2 rules).
- §9 open items 1–4: resolved (ADR-01, ADR-03, ADR-08, ADR-07).

Deviations from the ported code, all intentional:
- `fetchPageHttp` retry loop removed (ADR-22).
- The `//span` absolute XPath in the original retriever is `.//span` (scoped to the entry).
- `initializePlaywright` no longer runs `playwright install` on each start (ADR-28).
- `appsettings.json` removed; the `wait_time_after_blocked` setting is obsolete.
- `Linkfire.getLinks` raised exceptions; the port returns typed `ResolveError` values.

---

## 16. Implementation plan: data-repo workflows (ADR-67..ADR-70)

Build on local commit `61ce674` (blacklist file, ADR-66). Two repositories change: `AlbumShuffler/linkfire` (this repository, public) and `AlbumShuffler/linkfire-data` (private). Everything below is `[Proposed]` unless an ADR above marks it as a user decision.

### 16.1 Cutover order

| Step | Where | Action | Check |
|------|-------|--------|-------|
| 1 | tool repo, Actions | Disable **Discover (tkkg.de)** and **Resolve (Linkfire)** | No more runs that write with `DATA_REPO_TOKEN` |
| 2 | tool repo | Implement §16.3 to §16.6; `dotnet test`; push `main` (with `61ce674`) | `ci.yml` green |
| 3 | tool repo | `git tag v1.0.0 && git push origin v1.0.0` | Release `v1.0.0` is Latest with one asset. Download it and check the §16.5 layout |
| 4 | data repo | Add `.github/scripts/fetch-tool.sh`, both workflows and `README.md` (§16.7 to §16.9); push `main`. Do step 5 in the same sitting, before the next minute 42 | Answer OQ-D2 first |
| 5 | data repo, Actions | Right after step 4, run **Discover (tkkg.de)** by hand, `tools_version` empty. Record 218 is blacklisted (ADR-66) but still in `records.json` with `last_checked` null, so every resolve run would reach it and stop until this discover deletes it. If the next minute 42 is too close, disable **Resolve (Linkfire)** until this run has finished | Notice `v1.0.0 (requested: latest)`; `discover.blacklist` `count` 6; exit 0; a commit authored by `github-actions[bot]` whose body lists `- 218: Schutzgeld für Dämonen` under `removed:` |
| 6 | data repo, Actions | Run **Resolve (Linkfire)** by hand with `recheck_days` = `0` | `resolve.queue` `count` 30 (218 removed), `deferred` 0, `max_records` 30; `browser.install` `exit_code` 0; a `record.ok`. Then cancel (nothing is committed) or let it finish (30 to 60 min, once). This is the ADR-70 check; on `browser_unavailable` with "missing dependencies", apply the ADR-70 contingency |
| 7 | data repo, Actions | Watch the next scheduled resolve runs | Empty run: job ≤ 60 s billed (target ≤ 40 s), no `browser.install`, `run.end` exit 0 |
| 8 | tool repo settings, GitHub token settings | **One-way door:** delete secret `DATA_REPO_TOKEN`, revoke the token (user) | Going back to ADR-65 then needs a new token |

Until step 8, rollback means reverting the step-2 commit in the tool repo and disabling the data repo workflows.

### 16.2 Minutes budget (ADR-67)

| # | Assumption |
|---|------------|
| A1 | Hourly cron: 24 × 30.4 = **730 resolve runs/month**; discover twice each Friday, 8.7 runs/month |
| A2 | A run with nothing due ends within 60 s and is billed 1 min. Path: job setup, sparse checkout, archive download (estimated 60 to 90 MB) and extract, app start, one GitHub read; about 15 to 30 s |
| A3 | R = 30 Linkfire-sourced records (2026-12-12, after `discover` removes the blacklisted 218), N = 7 days, so 30 × 30.4 / 7 ≈ **130 re-checks/month** |
| A4 | One re-check costs t = 1 to 2 min: one 60 s pause plus the page load, or two pauses when YouTube Music is fetched too (observed: about 2 min) |
| A5 | Chromium download and launch: about 0.5 min per run that has work |
| A6 | Discover: about 3 min per run (crawl plus 0 to 2 paced YouTube fetches); the second Friday run usually has nothing to fetch, so 3 min is an upper bound |
| A7 | About 2 new Linkfire episodes/month, 2 min each |
| A8 | The release and CI workflows run in the public tool repo and are free |

| Item | Min/month |
|------|-----------|
| Resolve, empty-run floor (A1, A2) | 730 |
| Re-checks (A3, A4), browser starts and per-run rounding (A5) | 135 to 280 |
| New episodes (A7) | about 5 |
| Discover (A6) | about 25 |
| **Total** | **about 895 to 1,040 (45 to 52 % of 2,000)** |

Sensitivity: minutes ≈ 760 + 30.4 × R × t / N. Staying under 1,800 (10 % margin) needs R × t / N ≤ 34. At t = 2: N = 7 holds up to R ≈ 120, N = 3 up to R ≈ 50, and N = 1 is over budget at today's R. A month in which Linkfire blocks every run costs at most about 1,480 (each run downloads Chromium and stops on the first record). Disable resolve during a long block. For comparison, the old rule (every record on every run) would take about 60 min per run, about 43,800 min/month. The per-run cap (ADR-71) does not change these totals: it only spreads a backlog larger than 30 over consecutive runs, and bounds a single run at 30 × t (30 to 60 min, 105 min worst case), so a run is never killed by the 180-min timeout and repeated hourly without a commit.

### 16.3 Tool repo: code changes (ADR-69)

| File | Change |
|------|--------|
| `src/Config.fs` | `Env.RecheckDays = "LINKFIRE_RECHECK_DAYS"` (literal). `defaultRecheckDays = 7`, `maxRecheckDays = 365`. `parseRecheckDays`: `Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture)` and `0 <= value <= 365`, else `Error "LINKFIRE_RECHECK_DAYS must be an integer from 0 to 365"` (built from `Env.RecheckDays` and the two values). `AppConfig.RecheckDays : int`. Collect its error with the others in `load`. Update the comment on `defaultBlacklistPath`: the working directory is the repository root or the release archive root (ADR-68) |
| `src/Core/Resolution.fs` | Add `ResolveQueue`, `isDue` and the new `queue` signature (§3.2). `isDue` compares `now - t >= recheck` and never calls `AddDays` on a stored value. `Fresh` counts Linkfire-sourced records that are not due. Sort key unchanged: `(LastChecked, Number)` |
| `src/Log.fs` | `Field.Fresh = "fresh"`, `Field.RecheckDays = "recheck_days"` |
| `src/Pipelines/Resolve.fs` | `run (recheckDays: int) (ports: ResolvePorts)`. Read `now` once from `ports.Clock`. `queue now (TimeSpan.FromDays(float recheckDays)) snapshot.Records`. Log `resolve.queue` with `count` = `Due.Length`, `fresh`, `recheck_days`. Then unchanged, working on `Due` |
| `src/Program.fs` | `runResolve` gains `(recheckDays: int)` after `resolverOf`: `runResolve openSession resolverOf recheckDays store youtube logger`. `runCommand` passes `config.RecheckDays` |
| per-run cap (ADR-71), added after review | `Config`: `Env.MaxRecords = "LINKFIRE_MAX_RECORDS"`, default 30, range 1–500, `NumberStyles.None`, message `LINKFIRE_MAX_RECORDS must be an integer from 1 to 500`, `AppConfig.MaxRecords`, collected with the others. `Core.Resolution`: `ResolveQueue.Deferred`, `capped`. `Log`: `Field.Deferred = "deferred"`, `Field.MaxRecords = "max_records"`. `Pipelines.Resolve`: `Settings { RecheckDays; MaxRecords }` replaces the `recheckDays` parameter; `queue … \|> capped MaxRecords`; `resolve.queue` fields `count`, `deferred`, `fresh`, `recheck_days`, `max_records`. `Program`: `runResolve openSession resolverOf settings store youtube logger` |
| version in `run.start`, added after review | `Log.Field.Version = "version"`. `Program.version` reads `AssemblyInformationalVersionAttribute` (kept with its `+<commit>` suffix; `unknown` if missing); `Program.logRunStart` emits `run.start` with `command` and `version` |
| unchanged | `Adapters/LinkfireBrowser.fs` (lazy install stays, ADR-40, ADR-70), `Dockerfile`, `integration_tests/` |

### 16.4 Tool repo: tests

| File | Add or change |
|------|---------------|
| `tests/ResolutionTests.fs` | Existing queue tests call `queue now TimeSpan.Zero` and keep their expectations. New, with `now` = 2026-10-05T12:00:00Z and a 7-day window: (1) checked 6 d 23 h 59 m 59 s ago → fresh; (2) exactly 7 d → due; (3) 7 d + 1 s → due; (4) `None` → due; (5) direct record → neither due nor counted in `Fresh`; (6) mixed set → `Due` order null first, then oldest, ties by number, and `Fresh` = number of fresh Linkfire records; (7) `last_checked` 1 h in the future → fresh with 7 d and with `TimeSpan.Zero`; (8) `TimeSpan.Zero` → every past `last_checked` due; (9) a stored `9999-12-31T23:59:59Z` with 365 d → fresh, no exception |
| `tests/ConfigTests.fs` | Defaults test: `RecheckDays` = 7. `"0"` → 0, `"365"` → 365, `" 3 "` → 3, `""` → 7. Each of `"366"`, `"-1"`, `"+7"`, `"7.5"`, `"seven"` → exactly `[ "LINKFIRE_RECHECK_DAYS must be an integer from 0 to 365" ]`. Together with a bad `LINKFIRE_PAUSE_MS` → two errors |
| `tests/ResolvePipelineTests.fs` | The two `run` helpers take `recheckDays` and existing tests pass `0`, so their records stay due (line 149 has a record checked 1 day ago). New: (a) window 7, all Linkfire records checked 1 day ago → resolver never called, no write, `CleanNoOp`, events `resolve.queue` [`count` 0, `fresh` n, `recheck_days` 7] and `push.skip` `queue empty`; (b) window 7, records null / 8 d / 1 d / direct → resolver called for null then 8 d only; the written set keeps the 1 d and direct records byte-equal and in original order; `fresh` 1 |
| `tests/ProgramTests.fs` | Pass `recheckDays` (`7`) to `runResolve` (line 69) |
| `tests/LogNamesTests.fs` | Pin `"Fresh", "fresh"` and `"RecheckDays", "recheck_days"`; after review also `"Deferred", "deferred"`, `"MaxRecords", "max_records"`, `"Version", "version"` and `Config.Env.MaxRecords` |
| cap and version, added after review | `ResolutionTests`: `queue` defers nothing; cap 2 of 4 due → the first two in queue order, `Deferred` 2; cap 5 of 1 due → unchanged, `Deferred` 0. `ConfigTests`: `MaxRecords` default 30; `"1"`, `"500"`, `" 12 "`, `""`; each of `"0"`, `"501"`, `"-1"`, `"+5"`, `"5.5"`, `"many"` → exactly the one message; three bad values → three errors. `ResolvePipelineTests`: helpers take `Settings` (existing tests use cap 500); cap 2 of 4 due → the first two resolved in queue order, the others unchanged, `Pushed`, exit 0, `resolve.queue` `count` 2 `deferred` 2; cap 10 → all four; cap 3 with a block on the second → `StoppedPushed`, exit 2; cap 2 with a block on the first → `StoppedFirst`, exit 3. `ProgramTests`: `run.start` carries `command` and a non-empty `version` |

### 16.5 Tool repo: `.github/workflows/release.yml` (ADR-68)

| Key | Value |
|-----|-------|
| `name` | `Release` |
| `on` | `push: tags: [ 'v*' ]` only |
| `permissions` | `contents: write` |
| `concurrency` | `group: release-${{ github.ref_name }}`, `cancel-in-progress: false` |
| job | `release`, `runs-on: ubuntu-24.04`, `timeout-minutes: 20` |

Steps, in order. Each fails the job with `::error::<reason>` on the first problem:

1. `actions/checkout@v5` with `fetch-depth: 0` (needed for step 3) and `persist-credentials: false` (no write token on disk while restore, build and tests run).
2. **Tag check.** `TAG` = `${{ github.ref_name }}` through `env:`. Must match `^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$` (the suffix is dot-separated non-empty identifiers). Outputs: `version` = tag without `v`; `prerelease` = `true` if the tag has a `-` suffix.
3. **Main check** (only when not a pre-release): `git merge-base --is-ancestor "$GITHUB_SHA" origin/main`. Error: `release tags without a suffix must point to a commit on main`.
4. `actions/setup-dotnet@v5`, `dotnet-version: 10.0.x`.
5. `dotnet test tests/KassettenWechsler.Linkfire.Tests.fsproj -c Release` (unit tests only; never the live tests).
6. `dotnet publish src/KassettenWechsler.Linkfire.fsproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:Version=<version> -o "$RUNNER_TEMP/linkfire"`.
7. `cp -R config "$RUNNER_TEMP/linkfire/config"`; write `VERSION` containing the tag and one LF.
8. **Verify** in `$RUNNER_TEMP/linkfire`:
   - `KassettenWechsler.Linkfire` exists and is executable.
   - `.playwright/node/linux-x64/node` is executable and `--version` exits 0.
   - `.playwright/package/cli.js` exists.
   - `cmp config/blacklist.txt "$GITHUB_WORKSPACE/config/blacklist.txt"`.
   - `VERSION` equals the tag.
   - `./KassettenWechsler.Linkfire` with no argument exits 1 and its stderr ends with the line `usage: KassettenWechsler.Linkfire discover | resolve`. This proves the self-contained runtime starts.
9. `tar -C "$RUNNER_TEMP/linkfire" -czf "$RUNNER_TEMP/kassettenwechsler-linkfire-linux-x64.tar.gz" .`. The archive has no top-level directory, and file modes are kept.
10. With `GH_TOKEN: ${{ github.token }}`:
    - Non-pre-releases only, before the draft exists: read the current Latest tag (`gh release list --exclude-drafts --exclude-pre-releases --json tagName,isLatest`). A failed read fails the job before anything is created.
    - `gh release create "$TAG" <archive> --verify-tag --draft --title "$TAG" --generate-notes`, plus `--prerelease` for pre-releases.
    - Then `gh release edit "$TAG" --draft=false`. For a non-pre-release, add `--latest` when there is no Latest yet or the tag sorts at or above it (`sort -V`); otherwise add `--latest=false` and emit `::warning::` (an older line's fix must not replace a newer Latest).

    Publishing only after the upload means Latest never points to a release without the asset. To re-run a failed release, delete its draft first.

Versioning: bump MAJOR for a change to the data repository's contract: asset name, archive layout, executable name, env names, exit codes or the stored JSON. Bump MINOR for behaviour, PATCH for fixes and blacklist changes.

### 16.6 Tool repo: other files

| Action | File |
|--------|------|
| delete | `.github/workflows/discover.yml`, `.github/workflows/resolve.yml` |
| add (`[Proposed]`; free in a public repo) | `.github/workflows/ci.yml`: on `push` to `main` and on `pull_request`; `permissions: contents: read`; `ubuntu-24.04`; `timeout-minutes: 15`; checkout, `setup-dotnet` 10.0.x, `dotnet test tests/KassettenWechsler.Linkfire.Tests.fsproj`, `dotnet build integration_tests/KassettenWechsler.Linkfire.Integration.Tests.fsproj` (compile only, never the live run). It replaces the build check that the deleted workflows gave on every run |
| rewrite | `README.md`, sections below |

README sections:

| Section | Change |
|---------|--------|
| Intro, command table | `resolve` row: "Visits the Linkfire page of each record that is due (never resolved, or last checked at least `LINKFIRE_RECHECK_DAYS` days ago), oldest first …" |
| Requirements | Token bullet: the deployed workflows use the data repository's own `GITHUB_TOKEN`; a fine-grained token is only needed for local runs |
| Setup | Keep steps 1 and 2, labelled "for local runs" |
| Configuration | `GITHUB_TOKEN` text as in §5.1; add the `LINKFIRE_RECHECK_DAYS` and `LINKFIRE_MAX_RECORDS` rows (§5.1 wording); the `LINKFIRE_PAUSE_MS` row states the run length from the cap (30 records at about 1 to 2 min each) |
| Blacklist | Last paragraph: the file ships in the release archive; a change takes effect when a release containing it is Latest (or pinned) and the next `discover` runs. To apply it at once, tag a release, then run Discover by hand in the data repository |
| Running | New subsection "From a release": download `kassettenwechsler-linkfire-linux-x64.tar.gz`, extract, run `./KassettenWechsler.Linkfire <command>` from the extracted directory (the blacklist path is relative to it). No .NET install needed |
| Output and exit codes | `resolve.queue` row: `count`, `deferred`, `fresh`, `recheck_days`, `max_records`; `run.start` row: `version`; add `browser.install`; example line `{"ts":"…","level":"info","event":"resolve.queue","count":12,"deferred":0,"fresh":19,"recheck_days":7,"max_records":30}`. Reaching the cap is exit 0 |
| Behaviour to know about | Add: records checked within the window are not visited; a failed record stays due; `0` restores visiting every record. Reword "the next hourly run continues from the oldest-checked records" to "from the oldest due record". Add: at most `LINKFIRE_MAX_RECORDS` records per run; the rest wait for the next runs; reaching the cap is exit 0 (ADR-71) |
| Scheduling / GitHub Actions | Replace with "Releases" (tag format, pre-releases, the Latest rule, what the archive holds, versioning rule from §16.5) and "Deployment" (the data repository runs both commands, ADR-67; this repository holds no secret). Remove the `DATA_REPO_TOKEN` setup, the 60-day inactivity note, the public-logs note and "installs Chromium and its system libraries in each run" |
| Development | Mention `ci.yml` (unit tests, and a build of the live tests without running them) |

### 16.7 Data repo: `.github/scripts/fetch-tool.sh` (ADR-68)

Why a script and not inline steps: both workflows need the same download contract (precedence result, URL, asset name, layout checks). One file keeps it defined once, and it can be run locally (`bash .github/scripts/fetch-tool.sh v1.0.0 /tmp/lf`). The cost is a sparse checkout of about 1 to 2 s per run. A composite action would need the same checkout and cannot be run outside Actions.

| Aspect | Requirement |
|--------|-------------|
| Call | `bash .github/scripts/fetch-tool.sh "<version or empty>" "<dest dir>"` (through `bash`, so the exec bit does not matter) |
| Constants | `REPO=AlbumShuffler/linkfire`, `ASSET=kassettenwechsler-linkfire-linux-x64.tar.gz` |
| Shell | `set -euo pipefail`; needs only bash, curl, tar, gzip and coreutils. No `gh`, `jq`, `sudo` or token |
| Version | Empty → `https://github.com/$REPO/releases/latest/download/$ASSET`. Otherwise it must match the §16.5 tag pattern (else error `invalid tool version '<v>'`) → `https://github.com/$REPO/releases/download/<v>/$ASSET` |
| Download | `curl --fail --location --silent --show-error --retry 3 --retry-delay 5 --connect-timeout 20 --max-time 300` into a temp file. On failure: `::error::could not download <url>` (a missing tag or asset shows as 404). Retrying this download is deployment plumbing, not the app's request rule (ADR-22) |
| Extract | The destination must not exist or must be empty. `tar -xzf … -C <dest>` |
| Checks | `<dest>/VERSION` exists; when a version was requested, it equals the request; `<dest>/KassettenWechsler.Linkfire` is executable; `<dest>/config/blacklist.txt` exists |
| Output | `version=<VERSION>` to `$GITHUB_OUTPUT` when set; `::notice title=Tool version::<VERSION> (requested: <v or latest>)`; one line to `$GITHUB_STEP_SUMMARY` |
| Exit | 0 on success; 1 with `::error::` on any failure |

### 16.8 Data repo: the two workflows (ADR-67)

| Key | `.github/workflows/discover.yml` | `.github/workflows/resolve.yml` |
|-----|-----------------------------------|----------------------------------|
| `name` | `Discover (tkkg.de)` | `Resolve (Linkfire)` |
| `on.schedule` | `cron: "17 3 * * 5"` and `cron: "17 9 * * 5"` (discover is idempotent; the second run repeats a 03:17 run that the concurrency group cancelled) | `cron: "42 * * * *"` |
| `on.workflow_dispatch.inputs` | `tools_version` (string, optional, default `""`, "Tool release tag, e.g. v1.2.0; empty = TOOLS_VERSION variable, else latest release") | `tools_version` (same); `recheck_days` (string, optional, default `""`, "Override LINKFIRE_RECHECK_DAYS for this run; 0 = every record") |
| `permissions` | `contents: write` (only) | same |
| `concurrency` | `group: linkfire-data`, `cancel-in-progress: false` | same |
| job id, `runs-on` | `discover`, `ubuntu-24.04` (the only runner line) | `resolve`, `ubuntu-24.04` (the only runner line) |
| `timeout-minutes` | 60 | 180: at most `LINKFIRE_MAX_RECORDS` (default 30) records per run at a worst case of 3.5 min each (two pauses plus two 30 s timeouts) is 105 min (ADR-71) |

Steps (both workflows):

1. `actions/checkout@v5` with `sparse-checkout: .github/scripts` and `persist-credentials: false`. The app reads the records through the API, not from the checkout.
2. **Fetch tool** (`id: tool`): `bash .github/scripts/fetch-tool.sh "$TOOLS_VERSION" "$RUNNER_TEMP/linkfire"` with `env: TOOLS_VERSION: ${{ inputs.tools_version || vars.TOOLS_VERSION }}`. This is the user's precedence rule. Inputs reach the shell only through `env:`, never through `${{ }}` inside `run:`.
3. **Run**: `working-directory: ${{ runner.temp }}/linkfire` (the ADR-66 default then finds `config/blacklist.txt`). `env:` (an empty value means the app default):

   | Variable | Value |
   |----------|-------|
   | `GITHUB_TOKEN` | `${{ github.token }}` |
   | `GITHUB_REPO` | `${{ github.repository }}` |
   | `LOG_LEVEL` | `${{ vars.LOG_LEVEL }}` |
   | `LINKFIRE_PAUSE_MS` | `${{ vars.LINKFIRE_PAUSE_MS }}` |
   | `LINKFIRE_RECHECK_DAYS` | resolve only: `${{ inputs.recheck_days \|\| vars.LINKFIRE_RECHECK_DAYS }}`. Not passed to discover, so a bad value cannot fail discover |
   | `LINKFIRE_MAX_RECORDS` | resolve only: `${{ vars.LINKFIRE_MAX_RECORDS }}` (variable only, no dispatch input; ADR-71) |

   Not set: `LINKFIRE_DATA_PATH`, `LINKFIRE_DATA_BRANCH` and `LINKFIRE_BLACKLIST_PATH` (the defaults are correct).
   Command: discover runs `./KassettenWechsler.Linkfire discover`; on a non-zero exit it prints `::error::discover failed with exit code N` and exits N. Resolve runs `./KassettenWechsler.Linkfire resolve` under `set +e`:

   | Exit | Result |
   |------|--------|
   | 0 | pass |
   | 2 | pass, with `::warning::resolve stopped after at least one success; partial results were pushed (exit 2)` |
   | anything else | `::error::resolve failed with exit code N`, exit N |

Not allowed in either workflow: `setup-dotnet`, any build, `actions/cache`, `playwright install`, `--with-deps`, `apt-get` (ADR-67, ADR-70). If the ADR-70 contingency is ever needed, it is one extra step before **Run** in resolve.yml only.

### 16.9 Data repo: `README.md` (new)

| Section | Content |
|---------|---------|
| What this is | Private store of `data/records.json` for the TKKG link catalogue. Format and field meanings: link to the tool README and `src/new_spec.md` §2. Hand edits must keep every key (ADR-32) and should not be made while a run is in progress (the next write fails on the base SHA) |
| How it is updated | Table of the two workflows (schedule, what they do). Both download a release of `AlbumShuffler/linkfire` and write with this repository's `GITHUB_TOKEN`. No secrets needed |
| Tool version | Precedence: Run-workflow input `tools_version` > variable `TOOLS_VERSION` > latest release. Pin with `gh variable set TOOLS_VERSION --body v1.2.0 --repo AlbumShuffler/linkfire-data`; unpin with `gh variable delete TOOLS_VERSION …`; roll back by pinning the previous tag. The run's notice shows the version used |
| Settings | Variables (all optional): `TOOLS_VERSION`, `LINKFIRE_RECHECK_DAYS` (default 7; do not go below 2, see Minutes), `LINKFIRE_MAX_RECORDS` (default 30; at most 50 with the 180-min timeout), `LINKFIRE_PAUSE_MS` (default 60000), `LOG_LEVEL` (`info`/`debug`). Required: Actions enabled; `main` accepts direct commits by `github-actions[bot]` (OQ-D2) |
| Operation | Run by hand (Actions → workflow → Run workflow), including `recheck_days` = `0` to revisit every record once. Disable Resolve while Linkfire blocks. Exit codes: 0 pass, 2 pass with warning, 1 and 3 fail. One run at a time; a newer waiting run replaces an older waiting one, so a 03:17 discover can show as Cancelled; the 09:17 run repeats it. Log events: link to the tool README |
| Changing the blacklist | It lives in the tool repository (`config/blacklist.txt`). Commit, tag a release, then run Discover here (unless `TOOLS_VERSION` pins an older tag) |
| Minutes | About 895 to 1,040 of the 2,000 free minutes per month. Empty hourly runs are about 730 of them. The formula and limits are in §16.2 of the tool's `implementation_architecture.md` |
| Runner | Both jobs run on `ubuntu-24.04`. To move one to a self-hosted Linux x64 runner, change its `runs-on` line; the runner needs bash, curl and tar, the .NET native dependencies (`libicu`, OpenSSL, `ca-certificates`), and once `sudo …/node …/cli.js install-deps chromium` (ADR-70) |

### 16.10 Acceptance checks

- The release archive contains the §16.5 layout. Extracted on a machine without .NET, `./KassettenWechsler.Linkfire` prints the usage line.
- A scheduled resolve run with nothing due is billed 1 min. Its log shows `resolve.queue` (`count` 0), `push.skip`, `run.end` with exit 0, and no `browser.install`.
- `tools_version` = `v1.0.0` shows notice `v1.0.0 (requested: v1.0.0)`. `tools_version` = `v9.9.9` fails in **Fetch tool** with the 404 URL. `tools_version` = `latest` fails as an invalid version.
- `recheck_days` = `x` fails the run with `config.error` naming `LINKFIRE_RECHECK_DAYS`, exit 1.
- A resolve run with more due records than `LINKFIRE_MAX_RECORDS` resolves that many, pushes, and ends with exit 0; `resolve.queue` shows the rest as `deferred`.
- No file in the tool repository refers to `DATA_REPO_TOKEN` (`grep -r DATA_REPO_TOKEN` is empty, apart from the rows of ADR-65 and ADR-67 and this plan).
