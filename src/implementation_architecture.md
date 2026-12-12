# lnkto — Implementation Architecture

**Version:** 0.1 (draft for implementer)
**Status:** Contract for implementation. Supersedes the open items in `new_architecture.md` v0.1 §9 and the stale parts listed in §15.
**Depends on:** `new_spec.md` v0.1 (functional rules), `new_architecture.md` v0.1 (principles, topology).
**Stack:** F# on .NET 10 (`net10.0`), project `KassettenWechsler.Linkfire`, Playwright (Resolve only), HtmlAgilityPack, System.Text.Json, xUnit + FsUnit.

**Legend:** `[Accepted]` = decided by the user. `[Proposed]` = my decision, implementer follows it unless the user objects. `[Open]` = needs the user (see §14).

---

## 1. Scope and rules for the implementer

- Two commands, one binary: `discover` (weekly) and `resolve` (hourly). One-shot process, no in-app scheduler, no in-app retry. `[Accepted]`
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
| 7 | `Core/Resolution.fs` | `Core.Resolution` | Resolve queue order, null-preservation merge, write-back merge | Model, Core.Providers | pure |
| 8 | `Catalogue/TkkgCatalogue.fs` (existing, ported) | `Catalogue.TkkgCatalogue` | TKKG page parsing and crawl (§5.2) | Model, Core.Providers, Core.Validation | pure (fetch injected) |
| 9 | `Catalogue/LinkfireExtraction.fs` | `Catalogue.LinkfireExtraction` | Rendered Linkfire HTML → provider URL list (§5.3); `serviceSelector` used by the browser adapter | Core.Providers | pure |
| 10 | `Catalogue/YouTubeMusicPage.fs` | `Catalogue.YouTubeMusicPage` | `browseIdOf`: playlist page HTML → browse ID (ADR-46) | Core.YouTubeMusic | pure |
| 11 | `Ports.fs` (replaces `Effects.fs`) | `Ports` | Effect port records and error types (§4); `Service` and its log name. No implementations. | Model | types only |
| 12 | `Log.fs` | `Log` | Log event names (`Log.Event`), field names (`Log.Field`), `levelName`, `listValue`, `timestampFormat` (the `ts` format); every `Logger.Emit` call uses them (ADR-62) | Ports | pure |
| 13 | `Outcome.fs` | `Outcome` | `RunOutcome` and `exitCode` (§6.3), `SkipReason`, `joinErrors`, `ResolveError` texts and `statusError` (HTTP status → `ResolveError`, shared by the Linkfire and YouTube Music adapters) | Ports | pure |
| 14 | `Config.fs` (existing placeholder) | `Config` | Config types, `Env` variable names, `requestTimeout` (ADR-26) and `load` over a lookup function (§5.1) | Ports (for `Level`), Log | pure |
| 15 | `Pipelines/YouTubeStep.fs` | `Pipelines.YouTubeStep` | `derive`: the one YouTube derivation path for Discover and Resolve (ADR-53, ADR-57); `NotFoundReason` | Model, Ports, Core.YouTubeMusic | orchestration |
| 16 | `Pipelines/Discover.fs` | `Pipelines.Discover` | `run : DiscoverPorts -> Task<RunOutcome>` (§7); `caseField` (log name of a merge case, public so the names test can pin it) | Model, Core.*, Catalogue.TkkgCatalogue, Ports, Log, Outcome, Pipelines.YouTubeStep | orchestration |
| 17 | `Pipelines/Resolve.fs` | `Pipelines.Resolve` | `run : ResolvePorts -> Task<RunOutcome>` (§8) | Model, Core.*, Ports, Log, Outcome, Pipelines.YouTubeStep | orchestration |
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
    | YouTubeUnresolved of detail: string   // YouTube playlist page changed: no single browse ID, or not the album asked for (ADR-47)

type LinkfireResolver = {
    Resolve : int -> string -> Task<Result<ProviderLinks, ResolveError>>   // episode number, linkfire URL -> provider links
}

type YouTubeMusicLookup = {
    BrowseIdOf : int -> string -> Task<Result<string option, ResolveError>>   // episode number, album list id (OLAK5uy_...) -> browse id (MPREb_...); None on 404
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
| `GITHUB_TOKEN` | yes | — | both | Wrapped in `Secret`; redacted in `ToString`; unwrapped only in `GitHubStore` |
| `GITHUB_REPO` | yes | — | both | `owner/name`; validated |
| `LINKFIRE_DATA_PATH` | no | `data/records.json` | both | path of the records file (ADR-65) |
| `LINKFIRE_DATA_BRANCH` | no | `main` | both | branch for read and write (ADR-65) |
| `LOG_LEVEL` | no | `info` | both | `info` or `debug` |
| `LINKFIRE_BLACKLIST_PATH` | no | `config/blacklist.txt` | discover | blacklist file, relative to the working directory; read by `Program.loadBlacklist` before the crawl; missing or unreadable → `InfraFailure` (exit 1) (ADR-66) |
| `LINKFIRE_PAUSE_MS` | no | `60000` | resolve, discover | shared pacer: pause before each external request except the first of the run (each Linkfire navigation; each YouTube Music playlist fetch). For `discover` only YouTube fetches are paced. An invalid value is an error for both commands (ADR-49, ADR-54) |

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
  6. discover → Pipelines.Discover.run { FetchPage = TkkgHttp.fetchPage; Store = store; Clock = clock; Log = logger }
     resolve  → let session = LinkfireBrowser.create pacer logger  (lazy browser)
                Pipelines.Resolve.run { Store = store; Resolver = session.Resolver; Clock = clock; Log = logger }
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

`Pipelines.Discover.run : DiscoverPorts -> Task<RunOutcome>`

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

`Pipelines.Resolve.run : ResolvePorts -> Task<RunOutcome>`

| # | Stage | Input | Output | Failure → outcome |
|---|-------|-------|--------|-------------------|
| R1 | Read | `Store.Read` | `Snapshot` | as D3 → `InfraFailure` |
| R2 | Queue (pure) | records | `Core.Resolution.queue`: Linkfire-sourced only, `LastChecked` nulls first, then ascending, ties by `Number` | empty → `CleanNoOp` (browser never launched) |
| R3 | Resolve loop | queue | `resolved: Record list` (in queue order), stop reason | per record: `Ok links` → YouTube step (`Pipelines.YouTubeStep.derive`), then `Core.Resolution.applyResolved (clock.UtcNow()) record links`, log `record.ok` or `record.retain`. `Error BrowserUnavailable` → `InfraFailure`. Any other `Error` (Linkfire or YouTube) → log `record.fail` with `stage` and `run.stop`, stop the loop. |
| R4 | Merge (pure) | original records + resolved | records in original order | — |
| R5 | Decide | count of resolved, stopped? | | resolved = 0 and stopped → `StoppedFirst` (no write) |
| R6 | Write | records, `BaseSha`, message `resolution: N resolved, M retained` | commit SHA | `ShaConflict` etc. → `InfraFailure`; nothing written |
| R7 | Return | | `Pushed` if not stopped, `StoppedPushed` if stopped after ≥1 success | — |

- Stop on every `ResolveError` (spec §4.1 step 5: block, timeout, 4xx, 5xx, comparable failure). `[Accepted]`
- YouTube step after a successful Linkfire call (ADR-47, ADR-48, ADR-53): normalise the raw YouTube link, reuse a stored browse URL without a request when its `youtube_list_id` equals the current list id (ADR-55), or call `YouTube.BrowseIdOf`. A YouTube error stops the run with the record unresolved; `record.fail` carries `stage = youtube`.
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
| `run.start` | info | both | `command` |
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
| `resolve.queue` | info | resolve | `count` |
| `resolve.navigate` | debug | resolve | `number`, `target` (`linkfire`), `url`, `elapsed_ms`, `status` (int or null) |
| `youtube.lookup` | debug | resolve, discover | `number`, `elapsed_ms`, `status` (int or null). Never the page body |
| `record.youtube_skip` | info | resolve | `number`, `reason` = `unsupported_form` (a YouTube link that is neither a browse nor an album playlist link) |
| `record.youtube_unresolved` | warning | resolve | `number`, `reason` = `not_found` (YouTube answered 404; the field stays null, the run continues). The third consecutive 404 is not logged here: it stops the run as `record.fail` (`kind` `youtube_unresolved`) |
| `discover.youtube_skip` | info | discover | `number`, `reason` = `unsupported_form` |
| `discover.youtube_unresolved` | warning | discover | `number`, `reason` = `not_found` |
| `discover.youtube_fail` | warning | discover | `number`, `kind`, `status` (int or null), `detail` (string or null). Followed by `InfraFailure` |
| `resolve.progress` | info | resolve | `done`, `total` (after each resolved record) |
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
- Linkfire: status 401/403/429 → `Blocked`; 5xx → `ServerError`; other 4xx → `ClientError`; any failure during goto, wait for selector or content read (timeouts and other Playwright errors alike) → `Timeout` with `detail`; no items → `Extraction`; Playwright launch failure → `BrowserUnavailable`.
- YouTube Music (ADR-47, ADR-53), one GET of `https://music.youtube.com/playlist?list={listId}`, timeout 30 s, no cookies:

| Condition | Result | Run |
|-----------|--------|-----|
| 2xx, page has exactly one canonical link for the album and exactly one `MPREb_` browse ID | `Ok (Some browseId)` | continue |
| 2xx, page changed: no browse ID, several browse IDs, canonical link missing or for another album, or body larger than 5 MB (`maxBodyBytes`) | `YouTubeUnresolved detail` | stop (exit 2 or 3, or 1 in Discover) |
| 404 | `Ok None` | continue; field null; `record.youtube_unresolved` (`not_found`); the third consecutive 404 in a run stops (ADR-47) |
| 401, 403, 429 | `Blocked status` | stop |
| 5xx | `ServerError status` | stop |
| other 4xx | `ClientError status` | stop |
| other status, timeout, transport failure | `YouTubeUnresolved` (unexpected status) or `Timeout` (exception type in `detail`) | stop |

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
| `Core.Resolution` | unit | queue order (nulls first, then time, then number); `applyResolved` keeps fields on `None`; `Retained` kind; merge preserves original order and only changes resolved records |
| `Config` | unit | missing token; bad repo format; defaults; `Secret` redaction |
| `Outcome` | unit | exit code mapping |
| `Pipelines.Discover` | fake ports | crawl error → no `Read`/`Write` call; empty scrape → no write; no changes → `CleanNoOp`, no write; `ShaConflict` → `InfraFailure`; success → one write with exact message and base SHA |
| `Pipelines.Resolve` | fake ports | empty queue → resolver never called; block on record 2 of 3 → `StoppedPushed`, one write with 1 record; block on record 1 → `StoppedFirst`, no write; `BrowserUnavailable` → `InfraFailure`; `ShaConflict` after partial → `InfraFailure` |
| `Adapters.GitHubStore` | fake `HttpMessageHandler` | status mapping (404, 401, 403, 409, 500); base64 handling; request body shape |

Out of scope for the unit tests: live tkkg.de, live GitHub, live Linkfire, real Playwright browser, systemd timers, performance, concurrency. The opt-in live tests in `integration_tests/` (gate `LINKFIRE_LIVE_TESTS=1`) cover live tkkg.de, including a crawl of at least two pages (ADR-64), and one Linkfire resolve through a real Chromium; live GitHub stays untested. Manual smoke run before enabling each timer is an operational step, not part of this document.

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
| ADR-24 | Commit messages: discover per spec §3.4; resolve `resolution: N resolved, M retained` | Proposed | |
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
| ADR-47 | YouTube failures: 401/403/429, 5xx, other 4xx, timeouts and changed pages stop the run; a 404 leaves the field null with a warning, and three consecutive 404s in one run stop it as `YouTubeUnresolved` (`NotFoundStopThreshold` = 3, reset by any found page; a non-404 error is not counted). Amended by OQ-Y2: "no browse ID" is `YouTubeUnresolved` (stop), not a warning | Accepted | youtube_music_design §6.2; OQ-Y2 |
| ADR-48 | A stored non-null YouTube value is reused without a request only while its `youtube_list_id` equals the current list id (ADR-55); otherwise it is looked up again | Proposed | youtube_music_design §6.1 |
| ADR-49 | One shared pacer (`Adapters.Pacer`) for Linkfire and YouTube requests; first request of the run unpaced; YouTube fetches paced like Linkfire (OQ-Y3) | Accepted | youtube_music_design §6.3; OQ-Y3 |
| ADR-50 | Discover derives YouTube links like Resolve (amended by OQ-Y4: the catalogue does give playlist-form links). Supersedes the design's "Discover never fetches YouTube" and "drop at classification" | Accepted | OQ-Y4; see ADR-53 |
| ADR-51 | Codec and validation require the canonical browse form for `youtube_music_url` (no query, no fragment) | Accepted | youtube_music_design §3.3; OQ-Y5 |
| ADR-52 | Stored browse URL is canonical: scheme, host and path only, query dropped | Accepted | youtube_music_design §2.2; OQ-Y1 |
| ADR-53 | Port `YouTubeMusicLookup.BrowseIdOf` takes the episode number (as `LinkfireResolver` does) for the `youtube.lookup` log. One derivation path `Pipelines.YouTubeStep.derive` for Resolve and Discover. Discover runs the derivation after Read and before validation, and stops with no write on a YouTube error. Adds `ResolveError.YouTubeUnresolved` (`kind` `youtube_unresolved`) and `Outcome.youtubeErrorText` | Proposed | design §6.4, §5; OQ-Y2, OQ-Y4 |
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
| ADR-65 | Both commands run in GitHub Actions in this (public) repository, one workflow each: `.github/workflows/discover.yml` (Fridays 03:17 UTC, when new episodes usually appear) and `.github/workflows/resolve.yml` (hourly). One run at a time across both (shared concurrency group `linkfire-data`). The records live in the private repository `AlbumShuffler/linkfire-data`, written with a fine-grained token in the secret `DATA_REPO_TOKEN` (Contents read and write on that repository only). `GITHUB_PATH` and `GITHUB_REF` are renamed to `LINKFIRE_DATA_PATH` and `LINKFIRE_DATA_BRANCH`, because the Actions runner sets those names and a workflow cannot override them. Exit 2 passes the workflow run with a warning; 1 and 3 fail it | Accepted | user decision: public tool repository, private data repository |
| ADR-66 | The blacklist is a file, `config/blacklist.txt` (path `LINKFIRE_BLACKLIST_PATH`, default relative to the working directory), so it changes without a code change. Format: one exact tkkg.de title per line, trimmed; blank lines and whole-line `#` comments ignored (`Catalogue.TkkgCatalogue.parseBlacklist`, pure). `Program.loadBlacklist` reads it before the crawl; a missing or unreadable file is `InfraFailure`, never an empty blacklist. `parsePage`, `crawlObserved`, `crawl` and `Pipelines.Discover.run` take the set as a parameter. The blacklist also takes regular episodes that cannot be resolved: 218 "Schutzgeld für Dämonen", whose YouTube Music playlist names another playlist as canonical and stopped every resolve run (ADR-47). A blacklisted episode is deleted from the records by the next `discover`, with all of its links | Accepted | user decision 2026-12-11 |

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
| OQ-Y1 to OQ-Y5 | YouTube Music (`youtube_music_design.md` §10). Answers: Y1 query dropped (ADR-52); Y2 changed page is an error that stops the run (ADR-47, ADR-53); Y3 shared pacer, one extra pause per fetch (ADR-49); Y4 yes, playlist links are derived in Discover too (ADR-50); Y5 codec and validation enforce the browse form (ADR-51). | — | Resolved |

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
