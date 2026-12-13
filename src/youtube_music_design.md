# lnkto — YouTube Music support: design

**Version:** 0.1 (draft for implementer)
**Status:** Contract for implementation. `[Accepted]` = user decision. `[Proposed]` = architect decision, the engineer follows it unless the user objects. `[Open]` = needs the user (§10).
**Depends on:** `new_spec.md` v0.1 (§2, §2.1, §2.2, §3.3, §4.1, §6), `implementation_architecture.md` v0.1 (§3.1, §4, §8, §9, §10, §13). Supersedes nothing. ADR-42 to ADR-52 are added to §13 of that file; ADR-53 to ADR-56 are there too and amend this document where noted (§9).

---

## 1. Decisions in force

| # | Decision | Status |
|---|----------|--------|
| D1 | New nullable field `youtube_music_url` in the stored record, the record model, reconciliation, and the codec | Accepted |
| D2 | Stored form is `https://music.youtube.com/browse/MPREb_…`. Browse links are stored as given (canonical, §2.2); album playlist links from Linkfire or the catalogue are converted by fetching the playlist page | Accepted |
| D3 | Album-level links only; no existing data, so no migration | Accepted |
| D4 | Risks accepted: browse ID read from the page (fragile); one extra request per album, paced like Linkfire | Accepted |
| D5 | Stored `youtube_list_id` next to the browse URL is the reuse key (review M1, ADR-55) | Accepted (review) |

Verified facts (one request each, plus one saved page):

- Linkfire fixture `tests/fixtures/linkfire/tkkg_lnk.html` (Folge 241) lists `longdesc="https://music.youtube.com/playlist?list=OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE&src=Linkfire&lId=…&cId=…"` (HTML-escaped as `&amp;`).
- The playlist page at `/tmp/yt_pl.html` (saved by the architect, to be copied by the engineer into `tests/fixtures/youtube/`) has `<link rel="canonical" href="https://music.youtube.com/playlist?list=OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE">`.
- **Correction to the brief:** the browse ID does not occur as plain `"browseEndpoint":{"browseId":"…"}` in the raw bytes. The page carries it inside escaped JSON in script data: `\"browseId\":\"MPREb_la82gzBUhXv\"` and `\x22browseId\x22:\x22MPREb_la82gzBUhXv\x22`. The token `MPREb_la82gzBUhXv` occurs 3 times in the page and is the only distinct `MPREb_` token. Section 2.3 is written against the token, not against a JSON path, for this reason.

---

## 2. Domain rules

### 2.1 Hosts `[Proposed]` (ADR-44)

**Only `music.youtube.com`, exact https host.** `www.youtube.com` and `youtube.com` links are not provider links and match nothing (same rule as ADR-31).

Why: the stored form lives on `music.youtube.com`, and the only verified input is a `music.youtube.com` link. Accepting `www.youtube.com` would add a second host whose page format and link forms are unverified. Cost: a YouTube video or watch link from the catalogue is ignored, which is correct because it is not an album.

### 2.2 Accepted forms and their treatment `[Proposed]` (ADR-45)

| Input (host `music.youtube.com`, scheme https) | Treatment | Stored value |
|------------------------------------------------|-----------|--------------|
| Path `/browse/{id}`, `id` matches `^MPREb_[A-Za-z0-9_-]+$`, query and fragment ignored | Browse form: stored as-is in canonical form | `https://music.youtube.com/browse/{id}` |
| Path exactly `/playlist`, exactly one `list` query value, value matches `^OLAK5uy_[A-Za-z0-9_-]+$` | Convert (§2.3, §6) | Browse URL from the page, or none |
| Path `/playlist` with any other `list` prefix, or missing or repeated `list` | Dropped (not stored, not fetched) | none |
| Any other path (watch, channel, search, and so on) | Dropped | none |
| `http://`, other hosts, lookalikes (`music.youtube.com.evil.net`) | Not a provider link | none |

Rules:
- Only the `list` query value is read. Linkfire tracking parameters (`src`, `lId`, `cId`) are never sent to YouTube.
- The playlist page is fetched from the rebuilt URL `https://music.youtube.com/playlist?list={listId}`, not from the Linkfire URL.
- Stored browse URLs never carry a query or fragment. A catalogue browse link with `?si=…` is stored without it `[Accepted]` (ADR-52). This is a small deviation from D2's wording "stored as given"; OQ-Y1 answered: drop the query.

### 2.3 Browse-ID derivation: pure parser `[Proposed]` (ADR-46)

Module `Catalogue/YouTubeMusicPage.fs`, pure:

```
browseIdOf : albumListId: string -> html: string -> Result<string, string>
```

Rules, in order; any failure is an `Error`. The adapter maps it to `UnreadablePage`, a per-album warning that never stops the run (ADR-73 in implementation_architecture.md; before ADR-73 it was `YouTubeUnresolved`, a stop):
1. Exactly one `rel="canonical"` link, and its href equals `https://music.youtube.com/playlist?list={albumListId}`. Missing, several, or naming another list id: error (changed page, or not the album asked for). Amended by ADR-72 (implementation_architecture.md): a canonical link to another album playlist URL (`OLAK5uy_…`) is accepted, because YouTube names the new list of a re-listed album as canonical.
2. The raw HTML has exactly one distinct browse token `MPREb_[A-Za-z0-9_-]+`. The token must not be preceded or followed by a letter, digit or underscore (Unicode-aware, so `éMPREb_ABC` and `MPREb_ABCé` give no token); an escaped quote `\x22` before it counts as a boundary, and so does `"`. The token ends at the first character outside `[A-Za-z0-9_-]`, so `MPREb_ABC.def` gives `MPREb_ABC`. Zero, or two or more distinct tokens: error.

What the check guarantees: an `Ok` means the page names the requested album in its canonical link and carries exactly one browse token. It does not prove that the token is the album's own browse ID. Rule 2 cannot tell the album's token from a single foreign token on the same page, and nothing in the page structurally ties the token to the album. The saved fixture's token sits in the album's own `browseEndpoint`, but that is one page. A wrong album is therefore possible only if YouTube serves a page whose canonical names the album and whose only browse token belongs to another album. No log line marks that case. The design accepts it (D4); the limit is checked on one saved page only.

The matched token is returned whole (`MPREb_…`, prefix included).

## 3. Record model, schema and codec

### 3.1 Model `[Accepted]` D1 (`Model.fs`, `Core/Providers.fs`)

- `ProviderLinks`: add `YouTube : YouTubeLink option` after `DeezerUrl`, with `YouTubeLink = { Url: string; ListId: string option }`. `Record` and `CandidateRecord` hold the links nested as `Links : ProviderLinks` (amended by ADR-57; this replaced the flat `YoutubeMusicUrl` and `YoutubeListId` fields).
- `ListId` is not a provider link; it is the album list id the browse URL was derived from (D5, ADR-55). It exists only together with a URL.
- `Core.Providers.classify` gains the `music.youtube.com` host. It keeps an album-form URL (browse or album playlist, `Core.YouTubeMusic.normalise` not `Dropped`) if one exists, otherwise the first `music.youtube.com` URL in any form (ADR-56). So a watch link listed before the album link does not hide it. Normalisation (§2.2) happens after classification, in a separate pure step (§6.5). Classification never decides the stored form.

### 3.2 Stored JSON `[Accepted]` D1

Key `youtube_music_url` is added after `deezer_url`, and `youtube_list_id` after it, both before `last_checked`. Record example:

```json
"deezer_url": "https://www.deezer.com/album/12761830",
"youtube_music_url": "https://music.youtube.com/browse/MPREb_la82gzBUhXv",
"youtube_list_id": "OLAK5uy_kRv2ylSZJaIBFdf3ZPqKMeBadFqVg8BBE",
"last_checked": "2026-08-01T10:15:30Z"
```

Key order in the output is the declaration order of `RecordDto`. The new properties go after `DeezerUrl`, in the order above. `youtube_list_id` is null whenever `youtube_music_url` is null, and is always null for a browse-form catalogue link (no list id is involved).

### 3.3 Codec and validation `[Accepted]` (ADR-51)

- `Core/RecordCodec.fs`: add `[<JsonPropertyName "youtube_music_url">] YoutubeMusicUrl: string` and `[<JsonPropertyName "youtube_list_id">] YoutubeListId: string` after `DeezerUrl`; add both keys to `requiredKeys` (eleven keys); add the URL to the https check list. Since ADR-59 these are `RecordCodec.storedKeys` and `Core.Validation.linkErrors`.
- A non-null `youtube_list_id` must match `^OLAK5uy_[A-Za-z0-9_-]+$` and requires a non-null `youtube_music_url`. Violation: one error per broken rule, so a malformed list id without a URL gives two.
- **Extra rule, beyond "same strictness" (D1):** a non-null `youtube_music_url` must match the canonical browse form `^https://music\.youtube\.com/browse/MPREb_[A-Za-z0-9_-]+$` with no query or fragment. Violation: `record N: youtube_music_url must be a browse URL https://music.youtube.com/browse/MPREb_…`. Reason: the only form the consumer (tools) can use is the browse form, and a playlist value must never reach the store. The other provider fields have no such check. OQ-Y5 answered: the exception to "same strictness" is accepted.
- `Core/Validation.fs`: the candidate `youtube_music_url` gets the same browse-form check. The candidate source rule (exactly one of Linkfire or at least one provider URL) counts YouTube as a provider. `youtube_list_id` is not a provider and is not counted; candidates get it from Discover's derivation (§5).

### 3.4 `new_spec.md` amendments (to be made by the user or applied by the engineer)

| Section | Amendment |
|---------|-----------|
| §2 schema and field table | Add `youtube_music_url` (string or null; Discovery or Resolution; browse form) and `youtube_list_id` (string or null; album list id the URL was derived from) |
| §2.1 | Add row: `youtube_music_url` → `music.youtube.com` |
| §2.2 | Add: non-null `youtube_music_url` is a browse-form URL (§3.3) |
| §3.3 | Rows that clear provider fields also clear `youtube_music_url` |
| §4.1 | Add step between 4 and 5: the YouTube step (§6.1) |
| §6 | Add YouTube rows (§6.2) |

---

## 4. Reconciliation `[Proposed]` (ADR-05 unchanged)

`Core/Reconcile.fs` treats the YouTube slot as a fifth provider slot. Its list id travels with it (D5). Since ADR-57 the rules follow from `Links` as a whole:

| Function / rule | Change |
|-----------------|--------|
| `providersOf`, `fromCandidate` | Copy `Links`, the YouTube URL and its list id included |
| Case 6, `DirectUpdated` | `e.Links <> c.Links`: compares the YouTube URL and its list id |
| `ResetForReresolution` (case 3) | `Links = Providers.empty`: clears the YouTube pair with the other four |
| `MetadataUpdated`, `Unchanged` | Keep the stored values |

Behaviour on Discover-supplied values is in §5.

---

## 5. Discover (catalogue links) `[Proposed]` (ADR-50, amended by OQ-Y4)

- Discover derives the YouTube link of each direct candidate with the same function as Resolve (`Pipelines.YouTubeStep.derive`, §6.1, ADR-53). Discover calls Linkfire never; it fetches YouTube only for album-form playlist links whose list id differs from the stored one (ADR-55).
- A browse-form catalogue link is stored in canonical form (§2.2) with no list id and no request.
- A playlist-form link that is not an album playlist (`unsupported_form`) is not stored and is logged as `discover.youtube_skip` (info). If that leaves the entry with no provider URL, the entry fails `Core.Validation` and the whole crawl fails (ADR-34). This is loud by design.
- The derivation runs after the store read and before validation and reconcile. A YouTube stop (§6.2) ends Discover with `InfraFailure` and nothing is written (ADR-53).
- OQ-Y4 is answered: the catalogue does give playlist-form links, so Discover needs the derivation.

## 6. Resolve

### 6.1 Per-record flow `[Proposed]` (ADR-47, ADR-48, ADR-55)

Stage R3 of `Pipelines/Resolve.fs` gets one extra step after the Linkfire call succeeds. The record is resolved only when every step succeeds.

```
1. Linkfire resolve (unchanged)                          -> ProviderLinks (raw YouTube URL, if any)
2. YouTube normalise (pure, §6.5)                        -> Browse url | AlbumPlaylist listId | Dropped reason | none
3. Browse url        -> YouTube field = canonical url, list id = none
   Dropped           -> YouTube field = None; log record.youtube_skip (info); the stored pair is kept (null-preservation)
   none              -> YouTube field = None; the stored pair is kept (null-preservation)
   AlbumPlaylist id:
     stored pair (url, listId) with listId = id  -> YouTube field = stored url, list id = id; NO request
     otherwise                                   -> port call YouTube.BrowseIdOf id   (§6.2)
       Ok (BrowseId b)    -> field = browse, list id = id
       Ok PlaylistNotFound (404)  -> field = None, list id = None, and the stored pair is cleared (no null-preservation)
       Ok (UnreadablePage d)      -> field = None; logged with reason unreadable_page and detail d (ADR-73). A stored pair
                                     for another list id is cleared; a stored link without a list id is kept (null-preservation,
                                     record Retained)
4. applyResolved (null-preservation over five provider fields; the YouTube field and its list id count as one pair)
```

- `derive` takes the stored `YouTubeLink option` and returns `Derived of YouTubeLink option` (ADR-57, amends the ADR-53 signature). A stored link is reused only when it is `Some { Url = u; ListId = Some id }` and `id` equals the current list id.
- The reuse key is the list id (ADR-55). A stored record that has a URL but no list id is never reused: it is looked up once and gets its list id written. A changed list id is looked up again.
- A stored non-null browse URL is therefore not refetched while its list id is unchanged (ADR-48). A changed Linkfire link already triggers the reset in §4.
- A 404 or an unreadable page for a changed list id clears the stored pair. The stored value belongs to the other album, so null-preservation must not keep it. A 404 also clears a stored link without a list id: YouTube says the playlist does not exist. An unreadable page keeps a stored link without a list id: a page problem is no evidence against it (ADR-73).
- Null-preservation applies to the YouTube pair. A kept YouTube value appears in `record.retain` `kept` as `youtube_music_url`. `youtube_list_id` is kept with it and is not listed.

### 6.2 YouTube fetch: outcomes `[Proposed]` (ADR-47, amended by ADR-73)

Port `YouTubeMusicLookup.BrowseIdOf : number -> albumListId -> Task<Result<BrowseLookup, ResolveError>>`, with `BrowseLookup = BrowseId of string | PlaylistNotFound | UnreadablePage of detail` (§6.4, ADR-73). Mapping from the HTTP adapter:

| Condition | Result | Run |
|-----------|--------|-----|
| 200, `browseIdOf` returns `Ok id` | `Ok (BrowseId id)` | continue |
| 200, `browseIdOf` returns `Error` (no browse ID, several, canonical missing or not an album playlist), or body larger than 5 MB | `Ok (UnreadablePage detail)` | continue; field null; `record.youtube_unresolved` (warning, `reason = unreadable_page`, `detail`) (ADR-73) |
| 404 or 410 (410 since ADR-74) | `Ok PlaylistNotFound` | continue; field null; `record.youtube_unresolved` (warning, `reason = not_found`), however many in a row (ADR-73) |
| 2xx, 404 or 410 answered by another host after a redirect (consent or "sorry" page) | `Error (YouTubeUnresolved "redirected to <host>")` | stop (soft block) |
| other unexpected status (for example an unfollowed 3xx) | `Error (YouTubeUnresolved detail)` | stop |
| 401, 403, 429 | `Error (Blocked status)` | stop (ADR-04, §6 Block) |
| 5xx | `Error (ServerError status)` | stop |
| Other 4xx | `Error (ClientError status)` | stop |
| Timeout, network failure, any exception | `Error (Timeout detail)` | stop; `detail` names stage `youtube` and the exception type |

Why a missing or unreadable page does not stop the run (ADR-73, user decision 2026-12-12, which replaces the earlier answer to OQ-Y2 and the three-404 threshold): it is about one album, and the queue puts never-resolved records first. A per-album stop would hit the same record at the head of the queue every hour and block all later records. Episode 225 did exactly that: its playlist page has `<link rel="canonical" href="undefined">`, most likely because the album is not available on YouTube Music. So a 404 and an unreadable page are warnings, and the run goes on. A run stops only when a request fails: blocked, timed out, 5xx, other 4xx, or an unexpected status. The cost: if YouTube changes its page for every album, each record of the run is stored without its YouTube link and a warning is logged for each, and the next re-check after a fix restores the links. A persistent YouTube stop (blocked, timeouts) still freezes Resolve on the same record, because that record stays oldest in the queue; the README operator notes say so.

On a stop, the current record is not resolved, so it keeps its old values. Earlier records follow the existing partial-push rules (§4.2 of `new_spec.md`). `record.fail` gets a `stage` field (§6.4).

### 6.3 Pacing and timeouts `[Accepted]` (ADR-49; ADR-26 proposed)

- One shared `Adapters.Pacer` (created in `Program.fs` with `LINKFIRE_PAUSE_MS`, for both commands) gates every external request of the run: each Linkfire navigation and each YouTube page fetch. It waits before every request except the first of the run. This replaces the `navigations` counter in `Adapters/LinkfireBrowser.fs` (`Session`). An invalid `LINKFIRE_PAUSE_MS` is a configuration error for both commands (ADR-54).
- Cost: a record that needs a fetch adds one pause (default 60 s). OQ-Y3 answered: accepted, no separate pause setting.
- YouTube HTTP: GET only, timeout 30 s, one request per record at most, no retry (ADR-22). The response body is read up to 5 MB (`maxBodyBytes`); a larger body is an unreadable page (`UnreadablePage`, ADR-73). The User-Agent is a normal browser string. No cookie container, no UA rotation, and no bypass of a 401/403/429: those always stop the run (spec §5, bot-detection non-goal).

### 6.4 Port, adapter and wiring

| Item | Where | Notes |
|------|-------|-------|
| `YouTubeMusicLookup` record | `Ports.fs` | `{ BrowseIdOf : string -> Task<Result<string option, ResolveError>> }`. Reuses `ResolveError` |
| `ResolvePorts` | `Ports.fs` | gains `YouTube : YouTubeMusicLookup` |
| `Pacer` | `Adapters/Pacer.fs` (new) | `{ Pace : unit -> Task }`, shared with `LinkfireBrowser` |
| HTTP adapter | `Adapters/YouTubeMusicHttp.fs` (new) | `HttpClient` GET; status mapping of §6.2; calls `browseIdOf`; never logs the body |
| Wiring | `Program.fs` | one `Pacer`; `YouTube = YouTubeMusicHttp.create pacer client` |

### 6.5 Pure parts `[Proposed]`

| Module | Compile position | Contents |
|--------|------------------|----------|
| `Core/YouTubeMusic.fs` (new) | before `Core/Providers.fs` | `Host`; `type Normalised = Browse of url \| AlbumPlaylist of listId \| Dropped of reason`; `normalise : string -> Normalised` (§2.2); `browseUrl : string -> string`; `playlistUrl : string -> string` (ADR-60) |
| `Catalogue/YouTubeMusicPage.fs` (new) | after `Catalogue/LinkfireExtraction.fs` | `browseIdOf` (§2.3) |

---

## 7. Logging `[Proposed]` (extends `implementation_architecture.md` §10)

| Event | Level | Command | Change |
|-------|-------|---------|--------|
| `resolve.navigate` | debug | resolve | add `target`: `linkfire` or `youtube` |
| `youtube.lookup` | debug | resolve, discover | new. `number`, `elapsed_ms`, `status` (int or null) |
| `record.youtube_skip` | info | resolve | new. `number`, `reason` = `unsupported_form` |
| `record.youtube_unresolved` | warning | resolve | new. `number`, `reason` = `not_found` (404) or `unreadable_page` (with `detail`, the parser's message; ADR-73) |
| `discover.youtube_skip` | info | discover | new. `number`, `reason` = `unsupported_form` |
| `discover.youtube_unresolved` | warning | discover | new. `number`, `reason` = `not_found` (404) or `unreadable_page` (with `detail`; ADR-73) |
| `discover.youtube_fail` | warning | discover | new. `number`, `kind`, `status`, `detail`; the run stops with nothing written |
| `record.fail` | warning | resolve | add `stage`: `linkfire` or `youtube` |
| `record.ok`, `record.retain` | info | resolve | unchanged; the YouTube field appears in `fields` or `kept` |

`unsupported_form` is the one reason for a link that is not usable: a watch, channel or search link, a `/playlist` without exactly one `OLAK5uy_` list id, or a non-https or foreign host. An unreadable page is `record.youtube_unresolved` / `discover.youtube_unresolved` with `reason = unreadable_page` (ADR-73). Only an unexpected HTTP status is `record.fail` / `discover.youtube_fail` with `kind = youtube_unresolved`.

Never logged: the YouTube page body, the playlist URL with its tracking parameters, and HTML. The `number` identifies the album in logs.

## 8. Tests

| Module | Kind | Cases |
|--------|------|-------|
| `Catalogue.YouTubeMusicPage` | fixture `tests/fixtures/youtube/yt_pl.html` (copy of `/tmp/yt_pl.html`) | Fixture gives `Ok "MPREb_la82gzBUhXv"`. Canonical for another list gives `Error`. Canonical missing gives `Error`. Two canonicals give `Error`. No token gives `Error`. Two distinct tokens give `Error`. Same token repeated gives `Ok`. Plain-JSON and escaped-JSON (`\x22`) occurrences both count. `PLxMPREb_…` and `2MPREb_…` (token inside an identifier) give `Error`. `MPREb_ABC.def` gives `MPREb_ABC` |
| `Core.YouTubeMusic.normalise` | unit | Browse form, plain and with `?si=`; canonical form drops query. Playlist `OLAK5uy_…` with `src`, `lId`, `cId` gives `AlbumPlaylist`. `PL…` prefix, missing `list`, repeated `list`, `/watch`, `http`, `www.youtube.com`, lookalike host: `Dropped "unsupported_form"` |
| `Core.Providers` | unit | `music.youtube.com` matched; lookalikes and `http` not matched; an album link wins over a watch link listed first; with no album link the first YouTube link is kept (ADR-56) |
| `Core.RecordCodec` | unit | Eleven keys required; `null` allowed; playlist form rejected; browse form with query rejected; `youtube_list_id` must be `OLAK5uy_…` and needs a URL; round trip; key order (`youtube_music_url`, `youtube_list_id` after `deezer_url`) |
| `Core.Validation` | unit | Candidate with only a YouTube URL is valid; playlist-form YouTube candidate rejected |
| `Core.Reconcile` | unit | Case 3 clears the YouTube field and its list id; case 6 compares both; case 7 keeps them |
| `Core.Resolution` | unit | `applyResolved` keeps YouTube and its list id on `None` and reports `Retained ["youtube_music_url"]` |
| `Pipelines.Resolve` | fake ports | Same list id: lookup never called, pair written unchanged. Changed list id: re-derived. 404 for a changed list id: stored pair cleared. Stored URL without list id: looked up. Lookup `PlaylistNotFound`: record resolved, warning path; any number in a row continue. Lookup `UnreadablePage` on record 2 of 3: all three resolved, the second without YouTube, `reason = unreadable_page` (ADR-73). Lookup `Blocked 403` on record 1: `StoppedFirst`, no write. Lookup timeout on record 2 of 2: `StoppedPushed` with one record |
| `Pipelines.Discover` | fake ports | Same list id: no lookup, no write. Changed playlist link in the catalogue: re-derived. Blocked lookup: nothing written. Unreadable page or 404s: written, field null, warning (ADR-73). Watch link: `discover.youtube_skip`, no lookup |
| `Adapters.YouTubeMusicHttp` | fake `HttpMessageHandler` | 200 with fixture body gives `BrowseId`; 404 gives `PlaylistNotFound`; a page without a usable canonical or browse ID gives `UnreadablePage`; an unexpected status gives `YouTubeUnresolved`; 403 gives `Blocked 403`; 500 gives `ServerError`; exception gives `Timeout` with type name; request has no cookies and a single GET; body over 5 MB gives `UnreadablePage`; a body of exactly 5 MB is parsed; the pacer runs before the request (fake pacer) |
| `Adapters.Pacer` | fake delay | the first `Pace` is unpaced, later ones delay by the configured pause |

Out of scope: live `music.youtube.com`, real Playwright, wall-clock pacing.

**Engineer checks on the fixture before merging:** (a) the test in §8 passes with the exact token count described in §1; (b) grep the fixture for `consent` (0 hits in `/tmp/yt_pl.html`); (c) do not add expectations that the fixture does not show.

## 9. ADR log additions (for `implementation_architecture.md` §13)

| ID | Decision | Status | Note |
|----|----------|--------|------|
| ADR-42 | New nullable provider field `youtube_music_url`, same sourced-state rules as the other provider fields | Accepted | D1 |
| ADR-43 | Stored YouTube URL is the browse form `https://music.youtube.com/browse/MPREb_…` | Accepted | D2 |
| ADR-44 | YouTube host is `music.youtube.com` only, exact https; `youtube.com` and `www.youtube.com` are not providers | Proposed | §2.1 |
| ADR-45 | Playlist conversion: `/playlist` path, single `list` value with `OLAK5uy_` shape; any other form dropped, never stored | Proposed | §2.2 |
| ADR-46 | Browse ID: pure parser `browseIdOf` returning `Result`; canonical link must name the album; exactly one distinct `MPREb_` token; `Error` otherwise | Proposed | §2.3; guarantee limited: a single foreign token on a matching page is not detectable |
| ADR-47 | YouTube failures: 401/403/429, 5xx, other 4xx, timeouts and changed pages (no browse ID, several, canonical missing or for another album, body over 5 MB) stop the run; a 404 leaves the field null with a warning, and three consecutive 404s in one run stop the run (threshold amended) | Amended by ADR-73 | §6.2; OQ-Y2 answered (stop), reversed by ADR-73: unreadable pages and 404s are per-album warnings, no threshold |
| ADR-48 | A stored browse URL is reused without a request only while its `youtube_list_id` equals the current list id (ADR-55) | Proposed | §6.1 |
| ADR-49 | One shared pacer for Linkfire and YouTube requests; first request of the run unpaced | Accepted | §6.3; OQ-Y3 answered |
| ADR-50 | Discover derives YouTube links like Resolve (one function `derive`); an entry left without a provider fails validation (ADR-34) | Accepted | §5; OQ-Y4 answered (playlist links do occur in the catalogue) |
| ADR-51 | Codec and validation require the canonical browse form for `youtube_music_url` | Accepted | §3.3; extends D1; OQ-Y5 answered |
| ADR-52 | Stored browse URL is canonical: scheme, host and path only, query dropped | Accepted | §2.2; OQ-Y1 answered |
| ADR-55 | Stored `youtube_list_id` is the reuse key of the stored browse URL; a 404 for a changed list id clears the stored pair | Accepted | §3.2, §6.1; review M1 |
| ADR-56 | Classification prefers an album-form YouTube link over other `music.youtube.com` links | Accepted | §3.1; review m3 |

---

## 10. Open questions

| ID | Question | Blocks | Recommendation |
|----|----------|--------|----------------|
| OQ-Y1 | D2 says catalogue browse links are stored "as given". Is dropping the query (ADR-52) acceptable? | Codec and Discover canonicalisation | Answered: Yes, drop the query. The album is the same, and the stored value stays clean |
| OQ-Y2 | Accept that a changed YouTube page (no browse ID on any album) gives warnings, not a stop, so the run continues and Linkfire data is still written? | ADR-47 | Answered: no. A changed page stops the run (ADR-47 as amended). The 404 stays a warning. Reversed on 2026-12-12 by ADR-73: an unreadable page is a per-album warning, and no number of 404s stops the run |
| OQ-Y3 | Accept one extra pause per fetched YouTube link (60 s at the default)? Or a separate `LINKFIRE_YOUTUBE_PAUSE_MS`? | ADR-49 | Answered: Accept the shared pacer. Revisit only if the run time becomes a problem |
| OQ-Y4 | Does the TKKG catalogue ever give playlist-form YouTube links directly? | ADR-50 | Answered: yes. Discover derives them like Resolve (ADR-50 as amended) |
| OQ-Y5 | Is the browse-form check in the codec (ADR-51) allowed beyond "same strictness"? | §3.3 | Answered: Yes. The consumer depends on the browse form, and a playlist value must not reach the store |

No other open items.
