# Linkfire Scraper — Specification (v2 draft)

**Version:** 0.1 (draft, supersedes `spec.md` v0.3)
**Status:** Specification (language-agnostic)

## 1. Overview

This supersedes the single-process design in `spec.md`. The system is now split into **two independent processes** sharing one GitHub-backed JSON "database":

1. **Discovery** — a weekly crawl of a catalogue site (a different domain than Linkfire) that produces the canonical list of entries: title, description, numeric id, and either a Linkfire link or direct provider links.
2. **Resolution**: an hourly job that reads the catalogue and resolves Linkfire-sourced entries into direct provider links by visiting Linkfire. It only visits an entry that has never been resolved or was last checked at least N days ago (§4.4).

Both processes read the full record set from a private GitHub repository, operate on it, and push the updated set back as a single commit. There is no other persistence — git history is the audit trail and the rollback mechanism.

## 2. Record schema

```json
{
  "number": 241,
  "title": "TKKG Folge 241",
  "description": "...",
  "linkfire_url": "https://linkfire.com/some-artist",
  "spotify_url": "https://open.spotify.com/artist/...",
  "apple_music_url": null,
  "amazon_music_url": null,
  "deezer_url": null,
  "youtube_music_url": null,
  "youtube_list_id": null,
  "last_checked": "2026-08-01T10:15:30Z"
}
```

| Field              | Type                               | Set by                | Description |
|--------------------|-------------------------------------|------------------------|-------------|
| `number`           | integer                             | Discovery              | **Mandatory, unique.** The catalogue's own id for this entry. Acts as the primary key for diffing across weekly runs. |
| `title`            | string                              | Discovery               | Entry title. |
| `description`      | string                              | Discovery               | Entry description. |
| `linkfire_url`      | string or `null`                    | Discovery               | Present when the catalogue only gives a Linkfire aggregator link for this entry. `null` when the catalogue already gives direct provider links. |
| `spotify_url`      | string or `null`                    | Discovery or Resolution | Direct link, if known. |
| `apple_music_url`  | string or `null`                    | Discovery or Resolution | Direct link, if known. |
| `amazon_music_url` | string or `null`                    | Discovery or Resolution | Direct link, if known. |
| `deezer_url`       | string or `null`                    | Discovery or Resolution | Direct link, if known. |
| `youtube_music_url` | string or `null`                   | Discovery or Resolution | Direct link, if known. Browse form only: `https://music.youtube.com/browse/MPREb_...`, with no query or fragment. An album playlist link is converted to this form before it is stored. |
| `youtube_list_id`  | string or `null`                    | Discovery or Resolution | The album list id (`OLAK5uy_...`) that `youtube_music_url` was derived from. Set only together with a non-null `youtube_music_url`; `null` when the link was given in browse form. |
| `last_checked`     | string (RFC 3339 UTC) or `null`     | Resolution              | Timestamp of the last successful Linkfire resolution. **Only meaningful for records with a non-null `linkfire_url`.** `null` = never resolved (or not applicable); such records sort first. For a record whose links came directly from Discovery, this field carries no meaning and should be left `null`. |

A record is in exactly one of two states:

- **Linkfire-sourced**: `linkfire_url` is set. The provider-url fields are filled in (or refreshed) by the Resolution process. `last_checked` applies.
- **Direct-sourced**: `linkfire_url` is `null`. The provider-url fields were filled in directly by Discovery and are never touched by Resolution. `last_checked` is not meaningful and stays `null`.

A record can switch between these two states across weekly Discovery runs if the catalogue site itself changes how it presents that entry (see §3.3).

### 2.1 Recognised providers

A link is classified as a provider link only when its host matches exactly. Any other URL is ignored.

| Field              | Hosts |
|--------------------|-------|
| `spotify_url`      | `open.spotify.com` |
| `apple_music_url`  | `music.apple.com`, `geo.music.apple.com`, `geo.itunes.apple.com` |
| `amazon_music_url` | `music.amazon.com`, `music.amazon.de` |
| `deezer_url`       | `www.deezer.com` |
| `youtube_music_url` | `music.youtube.com` |

Links to other services (for example Napster, or Amazon shop pages on `www.amazon.de`) are never stored.

### 2.2 Validation of the stored file

Before any processing, the stored file is validated. A failure aborts the run with no repository change and exit code 1.

- The file parses as JSON and its top level is an array. An empty array is valid.
- Every record contains every key listed in §2. A missing key is invalid. An explicit `null` is allowed for the nullable fields only.
- `number`, `title` and `description` are non-null. `number` is an integer and is unique within the file.
- Each non-null URL field is an absolute `https` URL.
- `youtube_music_url`, if non-null, is the browse form `https://music.youtube.com/browse/MPREb_…` with no query or fragment.
- `youtube_list_id`, if non-null, matches `OLAK5uy_…` and requires a non-null `youtube_music_url`.
- `last_checked`, if non-null, is a UTC timestamp in the form `yyyy-MM-ddTHH:mm:ssZ`.

## 3. Process 1 — Discovery (weekly)

**Trigger:** runs once per week. It is scheduled externally, which is out of scope for this spec. The deployment is in `implementation_architecture.md` ADR-67.

**Source:** a catalogue site, on a different domain than Linkfire, that lists all entries with their title, description, numeric id, and either a Linkfire link or direct provider links.

### 3.1 Steps

1. Crawl the catalogue site in full and parse every entry into a candidate record (title, description, `number`, and either `linkfire_url` or direct provider links).
2. Read the current record set from the GitHub repository.
3. Diff the freshly scraped entries against the existing set, keyed by `number` (§3.3).
4. Push the merged result back to the repository as a single commit.

### 3.2 Validation

Before merging, the freshly scraped candidate set is validated. Any of the following aborts the whole crawl with no repository change and exit code 1:

- An entry cannot be parsed: a missing or blank title or description, or an entry with neither a Linkfire link nor a provider link.
- The same `number` appears more than once within the crawl.
- A catalogue page contains entries but none of them can be parsed.
- An empty candidate set (no entries at all) is never written, so the reconciliation cannot delete the whole repository file.

An entry that has a title but no episode number (for example a seasonal special) is not an error. It is skipped, logged, and never stored. If a stored record's entry loses its number on the site, the record is deleted like an entry that is no longer listed, and comes back once the number returns.

### 3.3 Diff / merge rules (by `number`)

For every `number` seen in this week's scrape, compared against the previous record set:

| Case | Action |
|------|--------|
| **New `number`** (not previously known) | Insert the new record. `last_checked = null` if it has a `linkfire_url`; otherwise `last_checked` stays `null` (not applicable). |
| **Existing `number`, metadata changed** (title/description differ) | Update `title`/`description` in place. Does not affect `last_checked` or resolved links on its own. |
| **Existing `number`, still Linkfire-sourced, `linkfire_url` unchanged** | Leave resolved provider links and `last_checked` untouched — nothing for Resolution to redo. |
| **Existing `number`, still Linkfire-sourced, `linkfire_url` changed** | Clear all resolved provider-url fields (`spotify_url`, `apple_music_url`, `amazon_music_url`, `deezer_url`, `youtube_music_url` and `youtube_list_id` → `null`) and reset `last_checked = null`. The record now sorts first for the next Resolution run. |
| **Existing `number`, switches from Linkfire-sourced to direct-sourced** (catalogue now gives direct links instead of a Linkfire link) | Adopt the new direct provider links as given. Clear `linkfire_url` to `null`. Reset `last_checked` to `null` (not applicable going forward). |
| **Existing `number`, switches from direct-sourced to Linkfire-sourced** | Adopt the new `linkfire_url`. Clear all provider-url fields to `null` (they are stale/unrelated). Set `last_checked = null` so Resolution picks it up. |
| **Existing `number`, direct-sourced, provider links changed** | Overwrite the provider-url fields with the freshly scraped values. |
| **Previously-known `number` absent from this week's scrape** | **Delete the record** from the set entirely — the repository JSON always reflects exactly what the catalogue currently lists. |

### 3.4 Writing results back

- One commit per run, containing the full merged record set.
- Formatted for readable diffs (2-space indent, trailing newline).
- Base-SHA-guarded write (same optimistic-concurrency rule as §6 below): on conflict, fail loudly, never overwrite blindly.
- Commit message: `discovery: N added, M updated, K removed`. When records were deleted, a blank line, the line `removed:` and one line `- <number>: <title>` per deleted episode follow, ascending by number.

### 3.5 Catalogue site

The catalogue is tkkg.de. Its selectors, pagination (from page 1) and the blacklist of left-out entries (the file `config/blacklist.txt`) are in `implementation_architecture.md` §5.2, ADR-39, ADR-63, ADR-64 and ADR-66.

## 4. Process 2 — Resolution (hourly)

**Trigger:** runs roughly every hour. It is scheduled externally, which is out of scope for this spec. The deployment is in `implementation_architecture.md` ADR-67.

### 4.1 Steps

1. Read the full record set from the GitHub repository.
2. Filter to records that are Linkfire-sourced (`linkfire_url` is non-null) **and due** (§4.4). Direct-sourced records are skipped entirely; this process never touches them. Linkfire-sourced records that are not due are left exactly as they are.
3. Sort the due records ascending by `last_checked` (`null` first, then oldest timestamp first; ties broken by `number`).
4. Take at most the first M due records (the per-run cap, §4.5). Visit each one's `linkfire_url` with a headless browser (Playwright) in order, extracting the provider links via configured selectors (as in the original spec §4/§5).
5. **Stop the entire run** as soon as a record yields a blocking error (HTTP 403/429/401, or a comparable failure). This is the same approach as the original spec §6.
6. Push all successfully resolved records (updated provider-url fields + a fresh `last_checked`) back to the repository.

If no record is due, the run ends after step 2 without a commit and without starting a browser (exit code 0). A run that resolves all M records of step 4 ends normally (exit code 0); the due records after them wait for the next runs.

### 4.2 Failure handling, null-preservation, partial-push rule

Failure categories are defined in §6. The rules are:

- A block/timeout/5xx/4xx stops the whole run; no further records are processed. Exception: a Linkfire page that answers 404 or 410 is gone, which is a problem of that album only (next point).
- A record whose Linkfire page is gone (HTTP 404 or 410 from the Linkfire host itself; the same status from another host after a redirect may be a block page and stops the run as a client error) is not resolved and the run continues. Its provider links stay unchanged, but its `last_checked` is set to now, so it is tried again after the re-check window (§4.4) instead of at the head of every run. A warning is logged, and it counts toward the per-run cap (§4.5).
- `last_checked` is updated only for records successfully resolved in this run, and for records whose Linkfire page is gone.
- A field that extracts to `null` but already holds a non-null value keeps the existing value (null-preservation guard) — a record retained this way still counts as resolved and gets its `last_checked` bumped.
- If the run stops after at least one success or gone page → push the partial results. If the very first record fails → push nothing.
- Records are written back preserving the full set's original order; only matched records' fields change.

### 4.3 Concurrency with Discovery

Both processes read-modify-write the same GitHub file via base-SHA-guarded commits. Since Discovery (weekly) and Resolution (hourly) can in principle overlap, a write conflict (SHA mismatch) must fail loudly and never overwrite — the losing process simply tries again on its next scheduled run. No automatic retry/rebase is attempted by either process. The deployment also runs the two one at a time (ADR-67). The guard stays, because a hand edit or a manual run can still race.

### 4.4 Re-check window

A Linkfire-sourced record is **due** when either holds:

- `last_checked` is `null`: never resolved, or reset by Discovery (§3.3: new record, changed `linkfire_url`, switch to Linkfire-sourced).
- At least N days have passed since `last_checked` (`now − last_checked ≥ N days`; exactly N days is due).

Rules:

- N is configurable (`LINKFIRE_RECHECK_DAYS`). The default is 7 days.
- Allowed values are whole days from 0 to 365. Any other value is a configuration error (exit code 1).
- N = 0 makes every record with a past `last_checked` due on every run.
- A `last_checked` in the future is not due.
- A record that fails keeps its `last_checked` (§4.2), so it stays due and is tried again on the next run.

Consequences:

- A change on a Linkfire page reaches the stored record within N days plus one run.
- New and reset records are resolved on the next run.
- Reason for the window: every Linkfire load and YouTube Music fetch is paced (about one minute each). Visiting every record on every run would take about an hour per run.

### 4.5 Per-run cap

A run resolves at most M due records: the first M of the order in §4.1 step 3.

- M is configurable (`LINKFIRE_MAX_RECORDS`). The default is 30.
- Allowed values are whole numbers from 1 to 500. Any other value is a configuration error (exit code 1).
- Reaching the cap is a normal end, not a stop: the resolved records are pushed and the exit code is 0.
- A failure before the cap follows §4.2 unchanged.
- The records after the first M stay due. The next runs take them, oldest first.

Reason: a run that the scheduler kills for taking too long commits nothing, and the next run would repeat the same work. The cap keeps each run short enough to finish and commit. It also spreads a large backlog, such as many records that came due at once, over several runs.

## 5. Non-goals (unchanged from original spec)

- Parallel/concurrent scraping within a single run.
- Automatic in-process retry/backoff (the external scheduler handles re-running).
- Bot-detection evasion of any kind.
- A web UI or in-app scheduler.

## 6. Failure handling

Resolution failures are classified as follows. Each failure stops the run.

| Category | Trigger | Action |
|----------|---------|--------|
| **Block** | HTTP 403, 429 or 401 | Stop the entire run. |
| **Timeout** | Navigation or load exceeds the configured timeout. Other navigation or wait failures are also reported as this category for v1. | Stop the entire run. |
| **Server error** | HTTP 5xx | Stop the entire run. |
| **Client error** | Other 4xx, such as 400. Not 404 or 410: a gone Linkfire page is not a failure (§4.2) | Stop the entire run; log the record and URL. |
| **Extraction error** | A Linkfire page yields no provider links | Stop the entire run. |

The same categories apply to a YouTube Music request (block, timeout, server error, client error, and any other unexpected HTTP status): they stop the run too.

A problem with one album's YouTube Music page is not a failure and never stops a run (in `resolve` or `discover`): the playlist page does not exist (404 or 410), or it does not name a single browse ID for an album playlist (for example a canonical link `undefined`), or it is too large. The record is kept or resolved without a new YouTube Music link, a warning is logged, and the run continues. A stored `youtube_music_url` and `youtube_list_id` for an older list id are cleared; on a 404 or 410 any stored link is cleared; on an unreadable page a stored link without a list id is kept. A redirect to a page outside YouTube Music (for example a consent page) is a block and stops the run. This holds however many albums are affected in one run.

Infrastructure failures stop the process with exit code 1 and no repository change: invalid configuration, invalid stored file (§2.2), a missing repository file, authentication or network errors against GitHub, a base-SHA conflict on write, and a browser that cannot be started.

Exit codes:

| Command | Code | Meaning |
|---------|------|---------|
| `discover` | 0 | Pushed, or nothing changed. |
| `discover` | 1 | Any failure (§3.2, infrastructure). |
| `resolve` | 0 | Pushed (all due records, or the first M of them, §4.5), or no record due (§4.4). |
| `resolve` | 1 | Infrastructure failure, or a browser that fails after the run has started (the process ends; no partial push in v1). |
| `resolve` | 2 | Stopped on a failure after at least one success or gone page; partial results pushed. |
| `resolve` | 3 | Stopped on the first record; nothing pushed. |

## 7. Resolved questions

- Discovery's commit message names the deleted `number`s (§3.4).
- A SHA conflict is logged as `push.conflict` (warning) and ends the run with exit code 1. The processes keep no state between runs, so they do not count repeated conflicts; alerting on repeated failures belongs to the scheduler or the log pipeline.
