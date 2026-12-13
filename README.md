# KassettenWechsler.Linkfire

Keeps a JSON file in a private GitHub repository up to date with the TKKG catalogue and the streaming links behind each Linkfire page.

The binary has two commands, each meant to be run by an external scheduler:

| Command | Schedule | What it does |
|---------|----------|--------------|
| `discover` | weekly | Crawls the TKKG catalogue and reconciles the stored records with it. Adds new entries, updates changed ones, and deletes entries that have left the catalogue. |
| `resolve` | hourly | Visits the Linkfire page of each record that is due (never resolved, or last checked at least `LINKFIRE_RECHECK_DAYS` days ago), oldest first, and stores the streaming links it finds. Stops when Linkfire blocks a request. |

## Requirements

- .NET 10 SDK to build, or a release archive to run (see [From a release](#from-a-release)); the archive needs no .NET install.
- No separate Chromium install. `resolve` installs Chromium for Playwright on first use, which needs network access to the Playwright download servers.
- A private GitHub repository for the records. The deployed workflows write with the data repository's own `GITHUB_TOKEN` (see [Deployment](#deployment)); a fine-grained personal access token is only needed for local runs.

## Setup

Steps 1 and 2 are for local runs. The deployed data repository `AlbumShuffler/linkfire-data` already exists, and its workflows need no token from you.

### 1. Create the data repository (for local runs)

1. Create a private GitHub repository, for example `yourname/linkfire-data`.
2. Add a file `data/records.json` containing exactly `[]` and commit it to `main`.

The app never creates this file. If it is missing, both commands fail with exit code 1.

### 2. Create the access token (for local runs)

1. Open GitHub → Settings → Developer settings → Personal access tokens → Fine-grained tokens → Generate new token.
2. Under **Repository access**, choose *Only select repositories* and select the data repository.
3. Under **Repository permissions**, set **Contents** to *Read and write*. Leave everything else at *No access*.
4. Set an expiry date and copy the token.

Keep the token out of the repository and out of shell history. Pass it through the environment, for example from a file that only your scheduler can read.

### 3. Build

```
dotnet build KassettenWechsler.Linkfire.slnx
```

The browser is not installed by hand. On first use, `resolve` downloads Chromium for Playwright, so the first run needs network access to the Playwright download servers. If that download fails, `resolve` stops and the log shows the outcome as `browser_unavailable`, with the reason in the detail.

## Configuration

All configuration comes from environment variables.

| Variable | Required | Default | Used by | Description |
|----------|----------|---------|---------|-------------|
| `GITHUB_TOKEN` | yes | — | both | In the data repository's workflows, that repository's own `GITHUB_TOKEN`. For local runs, a fine-grained token with Contents read and write (setup step 2). Never logged. |
| `GITHUB_REPO` | yes | — | both | `owner/name` of the data repository. |
| `LINKFIRE_DATA_PATH` | no | `data/records.json` | both | Path of the JSON file in the repository. |
| `LINKFIRE_DATA_BRANCH` | no | `main` | both | Branch to read from and commit to. |
| `LOG_LEVEL` | no | `info` | both | `info` or `debug`. |
| `LINKFIRE_BLACKLIST_PATH` | no | `config/blacklist.txt` | discover | Blacklist file (see [Blacklist](#blacklist)), relative to the working directory. A missing or unreadable file makes `discover` exit 1. |
| `LINKFIRE_PAUSE_MS` | no | `60000` | both | Pause in milliseconds before each external request after the first of a run: each Linkfire page load (`resolve`) and each YouTube Music playlist page (both commands). At the default a record takes about one to two minutes, so a `resolve` run of `LINKFIRE_MAX_RECORDS` (30) records takes about 30 to 60 minutes. |
| `LINKFIRE_RECHECK_DAYS` | no | `7` | resolve (validated for both) | Re-check window N in days: a Linkfire-sourced record is queued only when `last_checked` is null or at least N days old. Integer `0`–`365` (decimal digits only, no sign); `0` queues every record with a past `last_checked` on every run. Any other value is a configuration error, exit 1, for both commands. |
| `LINKFIRE_MAX_RECORDS` | no | `30` | resolve (validated for both) | Per-run cap: `resolve` resolves at most this many due records, oldest first; the rest stay due for the next runs. Reaching the cap is a normal end, exit 0. Integer `1`–`500` (decimal digits only, no sign); any other value is a configuration error, exit 1, for both commands. In the data repository's workflows, keep it at 50 or below so a worst-case run (3.5 minutes per record) ends within the 180-minute job timeout. |

Example:

```
export GITHUB_TOKEN=github_pat_...
export GITHUB_REPO=yourname/linkfire-data
dotnet run --project src/KassettenWechsler.Linkfire.fsproj -- discover
```

### Blacklist

`config/blacklist.txt` lists the tkkg.de titles that `discover` leaves out: one exact title per line, as the site shows it (case-sensitive; surrounding spaces are ignored). Lines starting with `#` and blank lines are ignored; a comment must take a whole line, because a title may contain `#`. Each skipped entry is logged as `discover.skip`.

Use it for specials that tkkg.de lists under the number of a regular episode (the crawl fails on the duplicate number otherwise) and for episodes that cannot be resolved. A blacklisted episode is left out of the data entirely: the next `discover` run deletes its record, including all of its provider links. Removing a title from the file brings the episode back with the next `discover` run, after which `resolve` resolves it again.

The file ships in the release archive. A change takes effect when a release containing it is Latest (or pinned in the data repository) and the next `discover` runs. To apply it at once, tag a release (see [Releases](#releases)), then run Discover by hand in the data repository.

## Running

```
dotnet run --project src/KassettenWechsler.Linkfire.fsproj -- discover
dotnet run --project src/KassettenWechsler.Linkfire.fsproj -- resolve
```

Or run a published binary with the same arguments. A single unknown argument prints `unknown command '<argument>'` followed by the usage line. No argument, or more than one, prints only the usage line. Both exit with code 1.

### From a release

Download `kassettenwechsler-linkfire-linux-x64.tar.gz` from a release of this repository, extract it, and run the command from the extracted directory, because the blacklist path is relative to it:

```
mkdir linkfire && tar -xzf kassettenwechsler-linkfire-linux-x64.tar.gz -C linkfire
cd linkfire
GITHUB_TOKEN=github_pat_... GITHUB_REPO=yourname/linkfire-data ./KassettenWechsler.Linkfire discover
```

The archive is a self-contained linux-x64 build, so no .NET install is needed. `VERSION` in the same directory names the release tag.

### Docker

Build the image from the repository root:

```
docker build -t kassettenwechsler-linkfire .
```

Run either command, passing the configuration as environment variables:

```
docker run --rm -e GITHUB_TOKEN=github_pat_... -e GITHUB_REPO=yourname/linkfire-data kassettenwechsler-linkfire discover
docker run --rm -e GITHUB_TOKEN=github_pat_... -e GITHUB_REPO=yourname/linkfire-data kassettenwechsler-linkfire resolve
```

The container runs as a non-root user. Chromium is downloaded on the first `resolve` run into `/ms-playwright`. To avoid downloading it again for every run, mount a volume there:

```
docker run --rm -v linkfire-browsers:/ms-playwright -e GITHUB_TOKEN=... -e GITHUB_REPO=... kassettenwechsler-linkfire resolve
```

The image is built on the .NET SDK image, so it is large. The Dockerfile installs Chromium's system libraries with a hardcoded `apt-get` list; check it if Playwright is upgraded.

### First run

Point `GITHUB_REPO` at a throwaway repository first. `discover` deletes any stored record that is no longer in the catalogue, and the git history is the only undo. Check the resulting commit before switching to the real repository.

Run `discover` before `resolve`. `resolve` has nothing to do until records exist.

## Output and exit codes

Each run writes JSON log lines to stdout. Each line has an event name, a level and the event's fields. Secrets and raw page content are never logged. Set `LOG_LEVEL=debug` to also get the debug events (`catalogue.page`, `discover.entry`, `discover.reconcile`, `resolve.navigate`, `github.request`).

| Command | Exit code | Meaning |
|---------|-----------|---------|
| both | 0 | Changes committed, or nothing to change. For `resolve` this includes a run that reached `LINKFIRE_MAX_RECORDS`. |
| both | 1 | Failure before any change: bad configuration, invalid stored file, missing repository file, GitHub authentication or network error, base-SHA conflict, or an unexpected error. |
| `discover` | 1 | Any failure. Discover is all-or-nothing: an invalid catalogue entry, a duplicate number or an empty catalogue aborts with no commit. |
| `resolve` | 2 | Stopped on a failure after at least one record was resolved or found gone. Those records were committed. |
| `resolve` | 3 | Stopped on the first record. Nothing was committed. |

Useful events:

| Event | Meaning |
|-------|---------|
| `run.start` / `run.end` | Start and end of a run. `run.start` has the `command` and the tool `version` (the release version, plus `+<commit>` when the build knew it); `run.end` has the outcome and exit code. If closing the browser failed after the run finished, `run.end` is a warning with `dispose_exception` and `dispose_message`; the exit code still says what was committed. |
| `resolve.queue` | `count` of records this run will resolve, `deferred` (due records left for the next runs by the cap), `fresh` (Linkfire-sourced records left out because they were checked within the window), `recheck_days` and `max_records`. |
| `browser.install` | `exit_code` of the Chromium install, run only when the first due record needs the browser. A run without it never touched Chromium. |
| `config.error` | Configuration is invalid; the message lists the problems. |
| `discover.crawl.ok` / `discover.crawl.fail` | Catalogue crawl result. `fail` carries `errors` (count) and `messages` naming the failing page. |
| `discover.delete` | Numbers of the records `discover` removed (only when something was removed). |
| `discover.validate.fail` | Catalogue entries rejected before any write. |
| `discover.blacklist` | The blacklist file was read, with its `path` and the `count` of titles. |
| `discover.skip` | A catalogue entry left out of the crawl, with its `number`, `title` and `reason`: `blacklisted` (the title is in the blacklist file) or `no_episode_number` (an entry without an episode number, such as a seasonal special). |
| `record.ok` / `record.retain` | A record was resolved, with its `url` and `elapsed_ms` (`record.ok`). `retain` means some fields kept their old value. |
| `record.linkfire_gone` | The record's Linkfire page answered 404 or 410 (`status`), with its `url` and `elapsed_ms`. A warning, not a stop: the record keeps its links, gets `last_checked` = now, and is tried again after the re-check window. The commit message then ends with `, K gone`. |
| `record.fail` | A record could not be resolved, with its `url`, `elapsed_ms` and `detail`. `kind` gives the category; `detail` gives the cause when there is one. |
| `record.youtube_skip` / `record.youtube_unresolved` | A YouTube link was not an album link and was ignored (`skip`), or YouTube Music had no usable page for the album (`unresolved`): `reason = not_found` (HTTP 404) or `reason = unreadable_page` with `detail` (the page names no single album browse ID, for example a canonical link `undefined`). Both are warnings; the run continues. |
| `discover.youtube_skip` / `discover.youtube_unresolved` / `discover.youtube_fail` | The same for catalogue links in `discover`. `discover.youtube_fail` means a failed YouTube request (blocked, timeout, 5xx, other 4xx or an unexpected status) stopped the run with nothing written. |
| `resolve.progress` | `done` and `total` after each resolved record. |
| `run.stop` | `resolve` stopped early, with the reason. |
| `catalogue.page` (debug) | Each catalogue page fetched: `page`, `url`, `entries`, `errors`, `elapsed_ms`. |
| `discover.entry` / `discover.reconcile` (debug) | Each catalogue entry, and the reconcile decision (`case`) for each `number`. |
| `resolve.navigate` (debug) | Each Linkfire navigation: `number`, `target` (`linkfire`), `url`, `status`, `elapsed_ms`. |
| `github.request` (debug) | Each GitHub REST call: `method`, `path` (no query string), `status`, `elapsed_ms`. |
| `youtube.lookup` (debug) | Each YouTube Music playlist page fetch: `number`, `status`, `elapsed_ms`. The page itself is never logged. |
| `push.ok` / `push.skip` / `push.conflict` | Commit made, skipped because nothing changed, or rejected because the file changed underneath. |
| `run.fatal` | Unexpected error; the exception type and message are logged. If closing the browser also failed after that error, `dispose_exception` and `dispose_message` describe the second failure. |

The `kind` field of `record.fail` and the `reason` of `run.stop` take these values: `blocked` (HTTP 401, 403 or 429), `timeout`, `server_error` (5xx), `client_error` (other 4xx; a Linkfire 404 or 410 is `record.linkfire_gone` instead), `extraction` (a Linkfire page with no provider links), `browser_unavailable` and `youtube_unresolved` (YouTube Music answered with an unexpected HTTP status). `record.fail` also has `stage`: `linkfire` or `youtube`. A 404, 410 or unreadable playlist page from YouTube Music is not a stop: the field stays null and `record.youtube_unresolved` is logged, however many albums are affected.

### Log format

Every line is one JSON object with these fields:

| Field | Meaning |
|-------|---------|
| `ts` | UTC timestamp, `yyyy-MM-ddTHH:mm:ssZ`. |
| `level` | `debug`, `info` or `warning`. |
| `event` | The event name from the tables above. |

The remaining fields depend on the event. Lists are comma-separated strings. Example lines from a `resolve` run:

```json
{"ts":"2026-10-05T18:00:02Z","level":"info","event":"resolve.queue","count":12,"deferred":0,"fresh":19,"recheck_days":7,"max_records":30}
{"ts":"2026-10-05T18:00:04Z","level":"info","event":"record.ok","number":241,"url":"https://linkfire.com/some-artist","fields":"spotify_url,deezer_url","elapsed_ms":2531}
{"ts":"2026-10-05T18:00:05Z","level":"info","event":"resolve.progress","done":1,"total":12}
{"ts":"2026-10-05T18:01:07Z","level":"warning","event":"record.fail","number":305,"url":"https://linkfire.com/some-artist","kind":"blocked","status":429,"detail":null,"elapsed_ms":61204}
{"ts":"2026-10-05T18:01:07Z","level":"warning","event":"run.stop","reason":"blocked"}
{"ts":"2026-10-05T18:01:07Z","level":"info","event":"push.ok","commit":"3f2a9c1","message":"resolution: 1 resolved, 0 retained"}
{"ts":"2026-10-05T18:01:07Z","level":"info","event":"run.end","outcome":"stopped_pushed","exit":2}
```

Values are illustrative; the event names, field names and outcome names are the ones the app emits.

Useful ways to read the log:

- Follow a single record: filter on its `number`, for example `jq 'select(.number == 241)'`.
- Find the first failure: `jq 'select(.level == "warning")'`.
- See what a run did with each page or Linkfire request: set `LOG_LEVEL=debug` and read `catalogue.page`, `resolve.navigate` and `github.request`.
- A browser timeout's `detail` names the stage that timed out. A `record.fail` with `kind` `timeout` and no `detail` means the detail was not captured.

`elapsed_ms` on `record.*` includes the `LINKFIRE_PAUSE_MS` wait before the navigation, so use `resolve.navigate` to see how long the page itself took.

Secrets are never logged: not the token, not `Authorization` headers, not GitHub or HTTP response bodies, and not page HTML.

## Behaviour to know about

- Each run commits at most once, so a run either records its changes or nothing.
- Stored records must contain every key. A hand-edited file with a missing key is rejected.
- Only Spotify, Apple Music, Amazon Music, Deezer and YouTube Music links are stored. Other hosts are ignored.
- YouTube Music is stored only as the album browse link `https://music.youtube.com/browse/MPREb_...`, with the album list id it came from (`youtube_list_id`). A playlist link from Linkfire or the catalogue is converted by one fetch of the playlist page. The stored browse link is reused while the list id is unchanged, and fetched again when it changes.
- A problem with one album's YouTube Music page never stops a run. A 404 or 410 (`reason = not_found`) or a page that names no single album browse ID or is over 5 MB (`reason = unreadable_page`, with `detail`) is a `youtube_unresolved` warning: the run continues, and that record gets no new YouTube link. A stored YouTube link for an older list id is cleared, and so is any stored link on a 404 or 410; on an unreadable page, a stored link without a list id is kept (the record is then reported as retained). This holds however many albums are affected. A YouTube redirect to another host (a consent or "sorry" page) counts as a block and stops the run.
- A persistent YouTube stop (HTTP 401, 403, 429, 5xx, any other 4xx, another unexpected status, or a timeout) freezes `resolve` on the same record: it stays the oldest, so every hourly run stops there until YouTube answers again.
- The first `discover` run after this change makes one YouTube fetch per catalogue playlist link, one after another. The first request of a run is not paced; each later one waits `LINKFIRE_PAUSE_MS` first.
- The YouTube conversion reads the browse ID from the page. If YouTube changes the page for every album, both commands keep running and store the records without YouTube links, with an `unreadable_page` warning for each. Watch for these warnings: after a fix, the next re-check of each record restores its link.
- Discover has no retries. A transient catalogue error fails that week's run; the next week's run retries.
- Resolve has no retries either. A block stops the run, and the next hourly run continues from the oldest due record.
- A Linkfire page that answers 404 or 410 from its own host is gone, and that never stops a run. The same status from another host after a redirect may be a block page, so it stops the run as `client_error`. The record keeps its links, its `last_checked` is set to now so it waits for the re-check window instead of blocking the head of the queue, and `record.linkfire_gone` is logged. It counts toward `LINKFIRE_MAX_RECORDS`. Every other Linkfire 4xx still stops the run. A YouTube Music 410 is treated like a 404.
- `resolve` resolves at most `LINKFIRE_MAX_RECORDS` records per run. The rest stay due, and the next runs take them, oldest first. A run that reaches the cap pushes what it resolved and exits 0.
- `resolve` does not visit records checked within the last `LINKFIRE_RECHECK_DAYS` days. A record that fails keeps its `last_checked`, so it stays due and is tried again on the next run. `LINKFIRE_RECHECK_DAYS=0` restores visiting every record on every run.
- If the Chromium process crashes in the middle of a `resolve` run, the whole process exits and nothing from that run is committed. This is accepted for the first version.

## Releases

A pushed tag `v*` runs `.github/workflows/release.yml`: the unit tests, a self-contained linux-x64 publish, and a GitHub Release with one asset, `kassettenwechsler-linkfire-linux-x64.tar.gz`.

```
git tag v1.2.0 && git push origin v1.2.0
```

- Tags must be `vMAJOR.MINOR.PATCH` with an optional `-suffix` of dot-separated identifiers (letters, digits and `-`), for example `v1.2.0` or `v1.3.0-rc.1`. Any other tag fails the workflow.
- A tag without a suffix must point to a commit on `main`. Its release becomes Latest, unless the current Latest has a higher version: then it is published without becoming Latest, and the workflow shows a warning.
- A tag with a suffix makes a pre-release. It never becomes Latest, but the data repository can pin it.
- The release is created as a draft and published after the upload, so Latest never lacks the archive. To re-run a failed release, delete its draft first.
- The archive has no top-level directory. Its root holds the executable `KassettenWechsler.Linkfire`, the Playwright driver `.playwright/`, `config/blacklist.txt` and `VERSION` (the tag). It is the working directory of a run.

Versioning: bump MAJOR for a change to the data repository's contract (asset name, archive layout, executable name, environment variable names, exit codes or the stored JSON), MINOR for behaviour, and PATCH for fixes and blacklist changes.

## Deployment

The app runs once per invocation and does not schedule itself. The private data repository `AlbumShuffler/linkfire-data` runs both commands with GitHub Actions: `discover` on Fridays at 03:17 UTC, because new episodes usually come out on Fridays, and again at 09:17 UTC in case the first run was cancelled while it waited for a resolve run; `resolve` runs every hour at minute 42. Each run downloads a release of this repository, by default the Latest one, and writes with the data repository's own `GITHUB_TOKEN`. This repository holds no secret and has no scheduled workflow. The data repository's README describes the workflows, the version pinning and their settings.

Elsewhere, use systemd timers, cron or similar: a weekly job for `discover` and an hourly job for `resolve`.

`GITHUB_PATH` and `GITHUB_REF` are not used as setting names because the Actions runner sets both for its own use, and a workflow cannot override them.

## Development

```
dotnet test tests/KassettenWechsler.Linkfire.Tests.fsproj
```

`.github/workflows/ci.yml` runs the same unit tests on every push to `main` and on every pull request, and builds the live integration tests without running them.

### Live integration tests

`integration_tests/KassettenWechsler.Linkfire.Integration.Tests.fsproj` runs two tests against the real sites: a structural check of the tkkg.de catalogue crawl, and one Linkfire page resolve through Chromium for the first Linkfire-sourced entry. They hit tkkg.de and linkfire.com; the Linkfire part makes exactly one navigation. The project is not in `KassettenWechsler.Linkfire.slnx`, and both tests fail unless the gate is set:

```
LINKFIRE_LIVE_TESTS=1 dotnet test integration_tests/KassettenWechsler.Linkfire.Integration.Tests.fsproj
```

They need network access and Chromium for Playwright. A failure can mean the site changed rather than the code, so read the message before changing code.

The same project has one browser test that needs Chromium but no external site: it drives the Linkfire adapter against a local HTTP server and checks how 404, 410, redirects and 403 are classified. It runs with either gate; to run it alone:

```
LINKFIRE_BROWSER_TESTS=1 dotnet test integration_tests/KassettenWechsler.Linkfire.Integration.Tests.fsproj --filter FullyQualifiedName~BrowserTests
```

If Chromium is not cached yet, the adapter downloads it on first use.

Design documents: `src/new_spec.md` (functional specification), `src/implementation_architecture.md` (architecture and decision log).
