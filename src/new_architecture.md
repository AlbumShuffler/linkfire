# Linkfire Scraper — Software Architecture (v2 draft)

**Version:** 0.1 (draft, supersedes `architecture.md` v0.3; aligned with `new_spec.md` v0.1)
**Style:** Functional. Pure core, effects confined to the edges, data-flow as a one-directional pipeline.
**Language / runtime:** F# on .NET 10 (`KassettenWechsler.Linkfire`).

---

## 1. Design principles

Unchanged from the original architecture — still the organizing idea for both processes:

> **A pure, deterministic pipeline that never touches the world; all I/O lives behind small, swappable effect boundaries.**

| Principle | What it means here |
|-----------|--------------------|
| **Pure core** | Scraping extraction, the Discovery diff/merge (`new_spec.md` §3.3), and the Resolution null-preservation guard (`new_spec.md` §4.2) are total functions. No exceptions, no `let!` inside the core. |
| **Effect isolation** | Browser navigation (two targets now — catalogue site and Linkfire), GitHub HTTP, and logging are the *only* places that touch the outside world. |
| **One-directional data flow** | Data flows **read → transform → write** as an acyclic pipeline, for each process independently. |
| **Fail-closed** | A failure is a `Result`/`RunResult` value, never an exception escaping the core. |
| **Statelessness** | The repo JSON file is the *only* state, shared by both processes. No local cache, no DB, no lockfile. |
| **Least knowledge** | Selectors for *both* scrape targets live in config, not code. The core never knows a selector string. |

**What's new:** the system is now two independently-triggered programs (or subcommands of one binary — see §2.1) sharing the same model, GitHub effect, and logger, but each with its own core pipeline and its own Browser scrape target.

---

## 2. Layered topology

```
   ┌────────────────────────────────────────────────────────────────────┐
   │  RUNTIME (effectful, impure)                                        │
   │                                                                      │
   │   Program.fs — entry point: dispatch on subcommand, wire config,     │
   │                run the selected pipeline, exit.                      │
   │                                                                      │
   │   ┌────────────┐  ┌──────────────────┐  ┌──────────────┐           │
   │   │  GitHub IO │  │  Browser IO        │  │  Log IO       │           │
   │   │  (REST)    │  │ (Playwright driver,│  │  (stdout)     │           │
   │   │            │  │  two targets)       │  │               │           │
   │   │ read/write │  │ crawl-catalogue /   │  │ event sink    │           │
   │   │ contents   │  │ scrape-one-linkfire │  │               │           │
   │   │ + base SHA │  │                     │  │               │           │
   │   └─────▲──────┘  └─────▲───────────────┘  └──────▲────────┘           │
   │         │               │                        │                    │
   │         └───────────────┼────────────────────────┘                    │
   │                         │  effects requested by whichever core runs    │
   │   ┌─────────────────────┴──────────────────────────────────────────┐  │
   │   │  CORE (pure, total, deterministic) — one of two pipelines        │  │
   │   │                                                                  │  │
   │   │  Discovery:  CrawlCatalogue ─► LoadRepo ─► Diff/Merge ─► Push     │  │
   │   │  Resolution: LoadRepo ─► Filter ─► Sort ─► ForEach ─► Merge ─►Push│  │
   │   └──────────────────────────────────────────────────────────────────┘  │
   └──────────────────────────────────────────────────────────────────────┘
                    │                                        │
              config + subcommand in                    exit code out
```

- **Core = pure**, per pipeline. Same inputs → same outputs.
- **Runtime = the world.** The same three effect modules serve both pipelines; `Browser` now exposes two capabilities instead of one.
- The dependency arrow still points **downward into the core** and **upward out of the core**; neither core pipeline knows about HTTP, Playwright, or the filesystem.

### 2.1 One binary, two subcommands (proposed)

The two processes share enough (model types, `GitHub` effect, `Logger`, config composition) that a single executable with two subcommands is simpler to build and deploy than two separate binaries:

```
KassettenWechsler.Linkfire discover   # weekly trigger
KassettenWechsler.Linkfire resolve    # hourly trigger
```

Each subcommand wires its own `Services` subset (Discovery doesn't need the Linkfire selectors; Resolution doesn't need the catalogue selectors) and runs its own core pipeline. This is a proposal, not yet confirmed with the user — flagged as an open item (§9).

---

## 3. The runtime (impure edge)

### 3.1 Program (entry point)

`Program.fs` now does four things, in order:

1. **Dispatch on subcommand** — `discover` or `resolve` selects which pipeline and which config/selector set to load.
2. **Compose the environment** — read shared config (GitHub) plus the subcommand-specific selector config.
3. **Run the selected pipeline** — call the Discovery or Resolution core `Run` function.
4. **Map the outcome to an exit code** — unchanged mechanism: one `RunResult` match decides the exit code (§8).

```
Program.Main : string[] → int
   = parseSubcommand argv
  |> composeConfig env                      // shared GitHub config + subcommand-specific selectors
  |> runSelectedPipeline services            // Discovery or Resolution core
  |> toExitCode
```

`Program` closes the browser on every exit path, for whichever pipeline ran.

### 3.2 Configuration composition

| Source | Provides | Used by |
|--------|----------|---------|
| Environment variables | `GITHUB_TOKEN`, `GITHUB_REPO`, `LINKFIRE_DATA_PATH` (default `data/records.json`), `LINKFIRE_DATA_BRANCH` (default `main`), `LOG_LEVEL` | both |
| `catalogue_selectors.json` | Discovery's `FieldSpec` list (title/description/number/links) + navigation policy + pagination strategy | Discovery only |
| `linkfire_selectors.json` | Resolution's `FieldSpec` list (provider links only — **no longer extracts `number`**) + navigation policy | Resolution only |

- Both selector files are parsed once, validated at startup; failure → exit 1, no repo change.
- `GITHUB_TOKEN` held only in memory, never logged (unchanged).

### 3.3 Effect services

| Service | Responsibility | Used by |
|---------|----------------|---------|
| `GitHub` | Fetch file at `ref` with base SHA; update guarded by that SHA. **Shared by both pipelines** — see §3.4 for the concurrency implication. | both |
| `Browser` | Now two capabilities: `crawlCatalogue : unit → Result<CandidateRecord list, ScrapeFailure>` (Discovery) and `scrapeOne : url → FieldSpec list → NavigationPolicy → Result<ScrapeOutcome, ScrapeFailure>` (Resolution, same shape as the original spec). | Discovery / Resolution respectively |
| `Logger` | Structured events to stdout; now also emits Discovery-specific events (§8.3). | both |

### 3.4 Shared-file concurrency

Both pipelines read-modify-write the **same** GitHub file, on different schedules (weekly vs hourly) that can in principle overlap. The existing base-SHA guard is the only protection: a conflicting write fails with `ShaConflict → exit 1`, never auto-merged or retried in-process. The losing run simply tries again on its next scheduled trigger (`new_spec.md` §4.3). No new locking mechanism is introduced.

---

## 4. Core pipeline — Discovery

```
Run : services → AppConfig → IO<RunResult>

   CrawlCatalogue ─► ValidateCandidates ─► LoadRepo ─► Diff/Merge ─► Push
        │                   │                 │            │          │
        ▼                   ▼                 ▼            ▼          ▼
  CandidateRecord[]   validated[]        existing[]    merged[]   commit SHA
```

| Stage | Input | Output | Failure | Spec |
|-------|-------|--------|---------|------|
| **CrawlCatalogue** | — | `CandidateRecord list` | scrape/navigation failure → exit 1, no repo change | `new_spec.md` §3.1, §3.5 (open: exact failure handling for the catalogue crawl is not yet specified — see §9) |
| **ValidateCandidates** | candidates | validated candidates | non-empty/unique `number`, well-formed URLs → else exit 1, no repo change | `new_spec.md` §3.2 |
| **LoadRepo** | — | `JsonFile { records; baseSha }` | `FileNotFound`, `ShaConflict`, `Network` → exit 1 | unchanged from original §8 |
| **Diff/Merge** | candidates + existing records | merged `Record list` | — (pure, total) | `new_spec.md` §3.3 |
| **Push** | merged records | commit SHA | `ShaConflict` → exit 1 | `new_spec.md` §3.4 |

### 4.1 Diff/Merge (pure, the new core of Discovery)

A pure function `Record option -> CandidateRecord option -> MergeAction`, applied per `number` across the union of both key sets:

```fsharp
type MergeAction =
    | Insert of CandidateRecord
    | UpdateMetadata of existing: Record * title: string * description: string
    | KeepResolved of existing: Record                     // linkfire url unchanged
    | ResetForReresolution of existing: Record * newLinkfireUrl: string
    | SwitchToDirect of existing: Record * candidate: CandidateRecord
    | SwitchToLinkfire of existing: Record * newLinkfireUrl: string
    | UpdateDirectLinks of existing: Record * candidate: CandidateRecord
    | Delete of number: int
```

This directly implements the eight cases in `new_spec.md` §3.3's table. Each case is independently unit-testable: given an `existing: Record option` and a `candidate: CandidateRecord option`, assert the right `MergeAction`, then assert the action produces the right output `Record`.

The fold over all known `number`s (existing ∪ candidate) produces the merged array; a `number` present only in `existing` (absent from this week's candidates) always yields `Delete`.

### 4.2 `CandidateRecord`

The raw shape produced by `CrawlCatalogue`, before merge:

```fsharp
type CandidateRecord = {
    number      : int
    title       : string
    description : string
    linkfireUrl : string option          // mutually exclusive with the direct links below
    spotify     : string option
    appleMusic  : string option
    amazonMusic : string option
    deezer      : string option
}
```

---

## 5. Core pipeline — Resolution

Structurally the same shape as the original single-process spec, narrowed to Linkfire-sourced records only:

```
Run : services → AppConfig → IO<RunResult>

   LoadRepo ─► Filter ─► Sort ─► ForEach(ScrapeOne) ─► Merge ─► Push
     │           │        │            │                │        │
     ▼           ▼        ▼            ▼                ▼        ▼
 JsonFile   linkfire-   sorted    scrapeLog          updated   pushed?
 (+baseSha)  sourced    (oldest    (partial)          array    (exit 0/2/3)
             only       1st)
```

| Stage | Input | Output | Failure | Spec |
|-------|-------|--------|---------|------|
| **LoadRepo** | — | `JsonFile { records; baseSha }` | as before | unchanged |
| **Filter** | records | records where `linkfireUrl.IsSome` | — | `new_spec.md` §4.1 step 2 |
| **Sort** | filtered | ascending by `lastChecked` (`null` first, tie-break by `number`) | — | `new_spec.md` §4.1 step 3 |
| **ForEach(ScrapeOne)** | sorted | `scrapeLog`, stop on first fail | block/timeout/5xx/4xx → halt | `new_spec.md` §4.1 steps 4–5, §4.2 |
| **Merge** | scrapeLog + original | updated array, original order, null-preservation guard | — | `new_spec.md` §4.2 |
| **Push** | updated array | commit SHA | partial-push rule unchanged | `new_spec.md` §4.2 |

`ScrapeOne`'s extraction logic (text/attr, `contains` routing, `regex` capture, integer coercion, blank→`null`) is unchanged from the original architecture §4.1 — **except** `number` is no longer one of its targets. The Linkfire `FieldSpec` set now only ever targets the four provider-url fields.

---

## 6. Data model

### 6.1 `Record` (the persisted, merged shape)

Replaces the original `LinkfireRecord`. `number` is now the primary key (not `url`); `linkfireUrl` replaces the old mandatory `url` and is now optional.

```fsharp
type Record = {
    number      : int                      // primary key, was previously only a scraped field
    title       : string
    description : string
    linkfireUrl : string option            // None = direct-sourced record
    spotify     : string option
    appleMusic  : string option
    amazonMusic : string option
    deezer      : string option
    lastChecked : DateTimeOffset option     // meaningful only when linkfireUrl is Some
}
```

A record's state (Linkfire-sourced vs. direct-sourced) is **derived**, not stored separately: `linkfireUrl.IsSome`.

### 6.2 `FieldSpec` — now two parsed configs, not one

Same shape as the original (`name`, `selector`, `extract`, `coerce`, `regex`, `contains`), but two distinct instances:

- **Catalogue `FieldSpec` list** (Discovery): targets `title`, `description`, `number`, and the provider-url fields when the catalogue gives direct links. Must also express *how* a `linkfireUrl` vs. direct links is distinguished on the page (e.g. presence of a specific element) — not yet designed, see §9.
- **Linkfire `FieldSpec` list** (Resolution): unchanged from the original spec §4, minus the `number` field (removed — no longer sourced from Linkfire).

### 6.3 `RunResult`

Both pipelines still report through the same discriminated union and exit-code table (§8) — `Pushed`/`CleanNoOp`/`InfraFailure`/`StoppedPushed`/`StoppedFirst`. Whether `StoppedPushed`/`StoppedFirst` are meaningful for Discovery depends on whether catalogue crawling can itself be interrupted mid-run (§9 — open).

---

## 7. Effect boundaries (the only `let!` sites)

```
   Discovery core   ──►  Browser.crawlCatalogue()  ──►  Playwright (catalogue site)
   Discovery core   ──►  GitHub.read()             ──►  network
   Discovery core   ──►  GitHub.write()             ──►  network (base-SHA guarded)
   Discovery core   ──►  Logger.event()              ──►  stdout

   Resolution core  ──►  GitHub.read()              ──►  network
   Resolution core  ──►  Browser.scrapeOne()         ──►  Playwright (Linkfire)
   Resolution core  ──►  GitHub.write()              ──►  network (base-SHA guarded)
   Resolution core  ──►  Logger.event()               ──►  stdout
```

Everything above the arrows is pure; everything below is impure and swappable (fakeable in tests). Unchanged principle from the original architecture §6.

---

## 8. Error & failure model, exit codes, logging

### 8.1 Error model

Unchanged shape from the original architecture §8: core failures are `Result` values; effect failures are classified at the boundary (`GitHub`: `FileNotFound`/`ShaConflict`/`Network`/`Auth`; `Browser`: `Block`/`Timeout`/`ServerError`/`ClientError`).

### 8.2 Exit codes

Same table as the original spec §9.1, applied per-subcommand-invocation:

| Code | Meaning |
|------|---------|
| 0    | Run completed; pushed (or clean no-op). |
| 1    | Infra failure: validation, config, auth, repository, network. |
| 2    | Stopped on failure *after* pushing partial results. |
| 3    | Stopped on the very first record — nothing pushed. |

For Resolution this is unchanged from the original spec. For Discovery, codes 2/3 only apply if catalogue crawling is itself made interruptible/resumable (§9 — not yet decided; Discovery may simply only ever produce 0 or 1 until that's designed).

### 8.3 Logging

Structured stdout events, extending the original set (`run.start`, `record.ok`, `record.retain`, `record.fail`, `run.stop`, `push.ok`) with Discovery-specific events:

- `discovery.diff` — counts per `MergeAction` case (inserted, metadata-updated, kept, reset-for-reresolution, switched-to-direct, switched-to-linkfire, direct-updated, deleted).
- `push.ok` — reused for Discovery's commit too, with the `discovery: N added, M updated, K removed` message (`new_spec.md` §3.4).

---

## 9. Open architecture items (need a decision before implementation)

1. **Single binary with subcommands vs. two separate executables** (§2.1) — proposed as one binary; not yet confirmed.
2. **Discovery crawl failure/interruption behavior** — the original Resolution process has a well-defined "stop on block, resume later" model because Linkfire is expected to rate-limit. `new_spec.md` doesn't specify whether the catalogue crawl can be interrupted the same way (and partially pushed) or whether it's expected to always complete in one run. This affects whether Discovery's `RunResult` ever produces `StoppedPushed`/`StoppedFirst`, or only `Pushed`/`InfraFailure`.
3. **How the catalogue page distinguishes a Linkfire-link entry from a direct-links entry** — needed to write the catalogue `FieldSpec`/parsing logic; not yet defined (depends on the actual catalogue site's markup, still unknown per `new_spec.md` §6).
4. **Pagination strategy for the catalogue crawl** — single page, numbered pages, infinite scroll, etc. — unknown until the site is inspected.

---

## 10. Non-goals (unchanged, mirrors `new_spec.md` §5)

No concurrency within a single run, no in-app retry/backoff beyond the external scheduler, no anti-bot tooling, no UI/in-app scheduler, no automatic SHA-conflict resolution between the two processes.
