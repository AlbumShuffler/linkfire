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
| 1 | `Model.fs` (existing) | `namespace KassettenWechsler.Linkfire` | Domain types: `Record`, `CandidateRecord`, `ProviderLinks` | — | pure |
| 2 | `Core/Providers.fs` | `Core.Providers` | Provider hosts (exact https host match, four providers; ADR-31), `classify : string list -> ProviderLinks` | Model | pure |
| 3 | `Core/Validation.fs` | `Core.Validation` | `candidates : CandidateRecord list -> Result<CandidateRecord list, string list>` | Model | pure |
| 4 | `Core/RecordCodec.fs` | `Core.RecordCodec` | JSON text ⇄ `Record list` (explicit DTO, snake_case keys) | Model | pure |
| 5 | `Core/Reconcile.fs` | `Core.Reconcile` | Discovery merge (§9) | Model | pure |
| 6 | `Core/Resolution.fs` | `Core.Resolution` | Resolve queue order, null-preservation merge, write-back merge | Model | pure |
| 7 | `Catalogue/TkkgCatalogue.fs` (existing, ported) | `Catalogue.TkkgCatalogue` | TKKG page parsing and crawl (§5.2) | Model, Core.Providers | pure (fetch injected) |
| 8 | `Catalogue/LinkfireExtraction.fs` | `Catalogue.LinkfireExtraction` | Rendered Linkfire HTML → provider URL list (§5.3) | Core.Providers | pure |
| 9 | `Ports.fs` (replaces `Effects.fs`) | `Ports` | Effect port records and error types (§4). No implementations. | Model | types only |
| 10 | `Outcome.fs` | `Outcome` | `RunOutcome` and `exitCode` (§6.3) | Ports | pure |
| 11 | `Config.fs` (existing placeholder) | `Config` | Config types and `load` over a lookup function (§5.1) | Ports (for `Level`) | pure |
| 12 | `Pipelines/Discover.fs` | `Pipelines.Discover` | `run : DiscoverPorts -> Task<RunOutcome>` (§7) | Model, Core.*, Catalogue.TkkgCatalogue, Ports, Outcome | orchestration |
| 13 | `Pipelines/Resolve.fs` | `Pipelines.Resolve` | `run : ResolvePorts -> Task<RunOutcome>` (§8) | Model, Core.*, Ports, Outcome | orchestration |
| 14 | `Adapters/GitHubStore.fs` | `Adapters.GitHubStore` | `GitHubStore` port over REST Contents API | Ports, Config, Core.RecordCodec | effect |
| 15 | `Adapters/TkkgHttp.fs` | `Adapters.TkkgHttp` | `CatalogueFetch` port over HttpClient | Catalogue.TkkgCatalogue (`pageUrl`) | effect |
| 16 | `Adapters/LinkfireBrowser.fs` | `Adapters.LinkfireBrowser` | `LinkfireResolver` port over Playwright (navigate, wait, status, HTML) | Ports, Catalogue.LinkfireExtraction | effect |
| 17 | `Adapters/ConsoleLogger.fs` | `Adapters.ConsoleLogger` | `Logger` port → JSON lines on stdout | Ports, Config | effect |
| 18 | `Program.fs` | `Program` | Argument parsing, composition root, exit code | everything | edge |

Rules:
- `Pipelines.*` never reference `Adapters.*`, `Config`, `System.IO`, `Console`, or `HttpClient`. They receive ports as arguments.
- Only `Program.fs` and `Adapters.*` may read environment variables, touch the network, or write to stdout.
- Delete `Core/Scraping.fs` (placeholder). Remove `appsettings.json` and its `<Content>` item (the `wait_time_after_blocked` setting is obsolete; the scheduler handles waiting). `[Proposed]`
- Drop unused package references from the fsproj (e.g. Spectre.Console). `[Proposed]`
- Use the `taskResult` CE (FsToolkit.ErrorHandling.TaskResult) in pipelines and adapters if available; otherwise plain `task`/`Result`. `[Proposed]`

---

## 3. Domain model

### 3.1 Persisted record (`Model.fs`) `[Accepted]` shape, names `[Proposed]`

Replaces `LinkfireRecord`. Field names follow the ported `CandidateRecord` (PascalCase), not the camelCase of `new_architecture.md`.

```fsharp
namespace KassettenWechsler.Linkfire

open System

type ProviderLinks = {
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
}

/// Stored record. Primary key: Number (unique). Sourced state is derived: LinkfireUrl.IsSome.
type Record = {
    Number         : int                    // primary key
    Title          : string
    Description    : string
    LinkfireUrl    : string option          // Some = Linkfire-sourced; None = direct-sourced
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
    LastChecked    : DateTimeOffset option  // meaningful only when LinkfireUrl is Some; always None otherwise
}

/// Scraped entry before merge. Unchanged from the port. LinkfireUrl and the provider fields are mutually exclusive.
type CandidateRecord = { ... }   // exactly as in Model.fs today
```

Invariants (checked by `Core.Validation` for candidates, by `Core.RecordCodec.decode` for stored records):
- `Number` unique within a set; `Number > 0`.
- `Title`, `Description` non-blank.
- Every URL is an absolute `http`/`https` URI.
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

type LinkfireResolver = {
    Resolve : int -> string -> Task<Result<ProviderLinks, ResolveError>>   // episode number, linkfire URL -> provider links
}

type Level = Debug | Info | Warning
type LogValue = S of string | I of int | B of bool | Null
type Logger = { Emit : Level -> string -> (string * LogValue) list -> unit }   // level, event name, fields

type Clock = { UtcNow : unit -> DateTimeOffset }

type DiscoverPorts = { FetchPage : CatalogueFetch; Store : GitHubStore; Clock : Clock; Log : Logger }
type ResolvePorts  = { Store : GitHubStore; Resolver : LinkfireResolver; Clock : Clock; Log : Logger }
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

No configuration files. All runtime settings come from environment variables, parsed by the pure `Config.load : command:string -> lookup:(string -> string option) -> Result<AppConfig, string list>`.

| Variable | Required | Default | Used by | Notes |
|----------|----------|---------|---------|-------|
| `GITHUB_TOKEN` | yes | — | both | Wrapped in `Secret`; redacted in `ToString`; unwrapped only in `GitHubStore` |
| `GITHUB_REPO` | yes | — | both | `owner/name`; validated |
| `GITHUB_PATH` | no | `data/records.json` | both | |
| `GITHUB_REF` | no | `main` | both | branch for read and write |
| `LOG_LEVEL` | no | `info` | both | `info` or `debug` |
| `LINKFIRE_PAUSE_MS` | no | `60000` | resolve | pause before each Linkfire navigation except the first (carried over from the port) |

Config errors are collected and returned as `Error [...]`; `Program` maps them to exit 1 before any effect runs.

### 5.2 TKKG catalogue: hardcoded `[Proposed]`, decision and reasoning

**Decision:** TKKG URL, list markers, XPaths/selectors, and the Linkfire-button rule stay hardcoded in `Catalogue/TkkgCatalogue.fs` (as ported). Not in a config file.

Reasoning:
- One consumer, one site. A selector config would need a DSL (`FieldSpec`) that nobody else uses, and the parser's behaviour is pinned by fixture tests anyway. A config file would not be reviewed as carefully as code.
- Selectors change rarely, and a change needs a fixture update, so a code change is the right place.
- `new_architecture.md` §1 ("selectors in config") and §3.2 are superseded for the catalogue. `[Accepted]` via this decision.

Hardcoded constants (unchanged from the port unless marked):
- Page URL: `https://www.tkkg.de/produkte/hoerspiele?page=N`, N from 0. Exposed as `pageUrl : int -> string` so the adapter uses the same string.
- Markers: `LIST START` / `LIST END` HTML comments.
- Entry: `div[starts-with(@id,'detail')]`; title `.//h3`; number `.//h4` (first 3-digit group); description `.//h5[normalize-space(text())='Inhalt']/following-sibling::p[1]`.
- Linkfire button: `.//span[normalize-space(.)='Jetzt anhören']`; its parent anchor's `href`. Note the `.//` prefix: the original retriever used `//span` (whole document), which is a bug; the port's scoped version is correct. `[Accepted]` (matches §7 of new_spec via decision 7)
- Provider hosts: moved to `Core/Providers.fs` so Resolve can share them (§5.3). No ignore list (ADR-31).
- Text normalisation: `WebUtility.HtmlDecode` then `Trim()`. `Trim` is new. `[Proposed]`

Pagination (decision 6): fetch `?page=0`, `?page=1`, … Stop when a page has no entries and no errors (end). A page with errors is a failure. A page whose entries all have numbers already seen stops the crawl. Any error or duplicate number fails the whole crawl. Keep `crawl` as ported.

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
- `discover` → Discover wiring. `resolve` → Resolve wiring. Anything else (including no args) → usage text on stderr, exit 1. `[Proposed]`

### 6.2 Wiring per command
```
Program.main argv
  1. command  = parse argv
  2. config   = Config.load command (Environment.GetEnvironmentVariable)   // Error → log config.error, exit 1
  3. clock    = { UtcNow = fun () -> DateTimeOffset.UtcNow }
  4. logger   = ConsoleLogger.create config.LogLevel
  5. store    = GitHubStore.create config.GitHub   (HttpClient with Bearer token, 30 s timeout)
  6. discover → Pipelines.Discover.run { FetchPage = TkkgHttp.fetchPage; Store = store; Clock = clock; Log = logger }
     resolve  → let resolver = LinkfireBrowser.create config  (lazy browser)
                try Pipelines.Resolve.run { Store = store; Resolver = resolver; Clock = clock; Log = logger }
                finally resolver.DisposeAsync()
  7. outcome → log run.end; exit Outcome.exitCode outcome
```
- Catch-all around step 6: an unexpected exception logs `run.fatal` (exception type and message only) and exits 1. This is the only catch-all in the program.
- The browser is disposed on every path, including exceptions and stops. `[Proposed]`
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
| D2 | Validate | candidates | validated candidates | `Core.Validation` errors, incl. **empty list** → `InfraFailure` | no |
| D3 | Read | `Store.Read` | `Snapshot` | `NotFound`, `Unauthorized`, `Network`, `Malformed` → `InfraFailure` | read only |
| D4 | Reconcile | records + candidates | `Reconciliation` (pure) | — | no |
| D5 | Decide | `Cases` | write or skip | all cases except `Unchanged` are zero → `CleanNoOp` (no write) `[Proposed]` | no |
| D6 | Write | records, `BaseSha`, message | commit SHA | `ShaConflict` etc. → `InfraFailure`; nothing changed | write |
| D7 | Return | — | `Pushed commit` | — | — |

- Empty candidate list is a validation error, not a valid empty catalogue. Otherwise an empty scrape deletes every record. `[Proposed]`
- Commit message: `discovery: N added, M updated, K removed`, where N = `Inserted`, K = `Deleted`, M = `ResetForReresolution + SwitchedToDirect + SwitchedToLinkfire + DirectUpdated + MetadataUpdated`. `[Accepted]` format from spec §3.4.
- Records written sorted by `Number` ascending. `[Proposed]`
- Discover never calls Linkfire and never sets `LastChecked`. `[Accepted]`

---

## 8. Resolve pipeline `[Accepted]` flow, stage details `[Proposed]`

`Pipelines.Resolve.run : ResolvePorts -> Task<RunOutcome>`

| # | Stage | Input | Output | Failure → outcome |
|---|-------|-------|--------|-------------------|
| R1 | Read | `Store.Read` | `Snapshot` | as D3 → `InfraFailure` |
| R2 | Queue (pure) | records | `Core.Resolution.queue`: Linkfire-sourced only, `LastChecked` nulls first, then ascending, ties by `Number` | empty → `CleanNoOp` (browser never launched) |
| R3 | Resolve loop | queue | `resolved: Record list` (in queue order), stop reason | per record: `Ok links` → `Core.Resolution.applyResolved (clock.UtcNow()) record links`, log `record.ok` or `record.retain`. `Error BrowserUnavailable` → `InfraFailure`. Any other `Error` → log `record.fail` and `run.stop`, stop the loop. |
| R4 | Merge (pure) | original records + resolved | records in original order | — |
| R5 | Decide | count of resolved, stopped? | | resolved = 0 and stopped → `StoppedFirst` (no write) |
| R6 | Write | records, `BaseSha`, message `resolution: N resolved, M retained` | commit SHA | `ShaConflict` etc. → `InfraFailure`; nothing written |
| R7 | Return | | `Pushed` if not stopped, `StoppedPushed` if stopped after ≥1 success | — |

- Stop on every `ResolveError` (spec §4.1 step 5: block, timeout, 4xx, 5xx, comparable failure). `[Accepted]`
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
| 3 | `e.LinkfireUrl = Some a`, `c.LinkfireUrl = Some b`, `a <> b` | `ResetForReresolution` | `LinkfireUrl = b`; four provider fields `None`; `LastChecked = None` |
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
| `discover.skip` | info | discover | `number` (int or null), `title` (blacklisted catalogue entry, ADR-39) |
| `discover.entry` | debug | discover | `number`, `title` |
| `discover.validate.fail` | warning | discover | `errors` (list of strings) |
| `discover.reconcile` | debug | discover | `number`, `case` (one per number, `MergeCase` name in snake_case) |
| `discovery.diff` | info | discover | one int per `MergeCase` |
| `discover.delete` | info | discover | `numbers` (comma-joined deleted Numbers); emitted only when something was deleted |
| `resolve.queue` | info | resolve | `count` |
| `resolve.navigate` | debug | resolve | `number`, `url`, `elapsed_ms`, `status` (int or null) |
| `resolve.progress` | info | resolve | `done`, `total` (after each resolved record) |
| `record.ok` | info | resolve | `number`, `url`, `fields` (resolved field names), `elapsed_ms` |
| `record.retain` | info | resolve | `number`, `url`, `kept` (field names) |
| `record.fail` | warning | resolve | `number`, `url`, `kind`, `status` (int or null), `detail` (string or null), `elapsed_ms` |
| `run.stop` | warning | resolve | `reason` |
| `github.request` | debug | both | `method`, `path` (no query string), `status` (int or null), `elapsed_ms` |
| `push.ok` | info | both | `commit`, `message` |
| `push.skip` | info | both | `reason` |
| `push.conflict` | warning | both | — |
| `run.end` | info | both | `outcome`, `exit`, and `reason` for `infra_failure` |
| `run.fatal` | warning | both | `exception` (type name), `message` |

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

---

## 12. Testing strategy `[Proposed]`

Test project: `tests/KassettenWechsler.Linkfire.Tests.fsproj`. Keep `tests/CatalogueTests.fs` (7 tests) unchanged.

| Module | Test type | What to cover |
|--------|-----------|---------------|
| `Catalogue.TkkgCatalogue` | fixture (existing) | parse rules, direct vs Linkfire, crawl stop rules, errors, duplicates. Add: `pageUrl` format; text trim. |
| `Catalogue.LinkfireExtraction` | fixture | the saved Linkfire page at `tests/fixtures/linkfire/` (copy of `/tmp/tkk_lnk.html`); zero items; blank `longdesc` skipped |
| `Core.Providers` | unit | each provider host; exact host match (evil subdomains, path/query lookalikes, non-https); non-provider hosts match nothing; first match per provider |
| `Core.Validation` | unit | empty list; bad URL; bad number; Linkfire/direct XOR; duplicate number |
| `Core.RecordCodec` | unit | round trip; snake_case keys; all keys present with `null`; 2-space indent; trailing LF; rejects duplicate numbers, non-array, bad URL, `LastChecked` on direct record |
| `Core.Reconcile` | unit | one test per `MergeCase` row in §9; precedence (case 3 with metadata change); delete; insert; counts; sorted output |
| `Core.Resolution` | unit | queue order (nulls first, then time, then number); `applyResolved` keeps fields on `None`; `Retained` kind; merge preserves original order and only changes resolved records |
| `Config` | unit | missing token; bad repo format; defaults; `Secret` redaction |
| `Outcome` | unit | exit code mapping |
| `Pipelines.Discover` | fake ports | crawl error → no `Read`/`Write` call; empty scrape → no write; no changes → `CleanNoOp`, no write; `ShaConflict` → `InfraFailure`; success → one write with exact message and base SHA |
| `Pipelines.Resolve` | fake ports | empty queue → resolver never called; block on record 2 of 3 → `StoppedPushed`, one write with 1 record; block on record 1 → `StoppedFirst`, no write; `BrowserUnavailable` → `InfraFailure`; `ShaConflict` after partial → `InfraFailure` |
| `Adapters.GitHubStore` | fake `HttpMessageHandler` | status mapping (404, 401, 403, 409, 500); base64 handling; request body shape |

Out of scope for automated tests: live tkkg.de, live GitHub, live Linkfire, real Playwright browser, systemd timers, performance, concurrency. Manual smoke run before enabling each timer is an operational step, not part of this document.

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
| ADR-07 | Pagination `?page=N` from 0; stop at empty page or all-seen page | Accepted | |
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
| ADR-34 | Accepted risk: catalogue fail-fast. A blank description, missing episode number, duplicate number or an empty page with errors fails the whole crawl with no write. No leniency | Accepted | user decision |
| ADR-35 | Accepted risk: non-timeout Playwright failures during navigation map to `Timeout` (current behaviour kept) | Accepted | user decision |
| ADR-36 | Real-browser smoke test of `LinkfireBrowser` is postponed; not attempted | Accepted | user decision |
| ADR-37 | Browser failures keep the category `Timeout`, and `Timeout` carries a `detail` string (stage, exception type, message). `LinkfireResolver.Resolve` takes the episode number as well as the URL so the adapter can log `resolve.navigate` with it. Logs only; no change to outcomes or exit codes | Proposed | refines ADR-35; logging brief |
| ADR-38 | `DiscoverPorts` gains a `Clock`, used only for `elapsed_ms` in `catalogue.page`. `Reconciliation` carries per-number decisions for the debug `discover.reconcile` event. Reconciliation results unchanged | Proposed | refines §4 note; logging brief |
| ADR-39 | Blacklisted catalogue titles (two entries) excluded by exact trimmed title; reasons: site data error; keyed by title in code | Accepted | user decision |
| ADR-40 | Chromium is installed at runtime by `Microsoft.Playwright.Program.Main(["install"; "chromium"])` on first browser use (once per `Session`, before launch). A non-zero exit code or exception yields `BrowserUnavailable` with the reason in `detail`; the exit code is logged, the installer output is not | Accepted | user decision; supersedes ADR-28 |

---

## 14. Open questions

| ID | Question | Blocks | Recommendation |
|----|----------|--------|----------------|
| OQ-1 | Resolved: the repo file does not exist yet. The user creates the GitHub repo and the JSON file by hand. | — | Initial content `[]`. Discover fails on `NotFound` (ADR-19). |
| OQ-2 | Resolved: the only mass-deletion guard is the empty-candidate check (ADR-17). No percentage threshold. | — | None. |
| OQ-3 | Superseded: the napster and amazon.de ignore list is removed; provider hosts are exact (ADR-31). | — | None. |
| OQ-4 | Resolved: the saved Linkfire page is at `/tmp/tkk_lnk.html`. The implementer copies it to `tests/fixtures/linkfire/`. | — | None. |
| OQ-5 | Resolved: the catalogue retry is removed (ADR-22). Retries may return in a later version. | — | None. |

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
