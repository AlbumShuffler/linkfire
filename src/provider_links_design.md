# lnkto: consolidating the provider links (design)

**Version:** 0.1
**Status:** Accepted and implemented (ADR-57 to ADR-61). `[Decided by user]` = user direction in the brief. `[Proposed]` = architect decision; the engineer follows it unless the user objects. `[Open]` = needs the user (§12).
**Depends on:** `new_spec.md` v0.1 §2 (stored schema), `implementation_architecture.md` v0.1 §2, §3.1, §9, §13, `youtube_music_design.md` v0.1 §3, §4, §6.1 (ADR-42 to ADR-56).
**Amends:** `implementation_architecture.md` §2, §3.1 (record shape), §9 row 3 ("four provider fields"); `youtube_music_design.md` §3.1 (field list) and §6.1 (`Derived` shape, ADR-53 signature). Adds ADR-57 to ADR-61 to §13. Supersedes nothing.

---

## 1. Problem and goal

The provider fields `SpotifyUrl`, `AppleMusicUrl`, `AmazonMusicUrl`, `DeezerUrl`, `YoutubeMusicUrl` and `YoutubeListId` are written out by hand in about 18 places. Adding a field breaks only 6 of them at compile time; the rest ignore it without any error. The YouTube URL and its list id are independent options, so a list id without a URL can be represented in the model. It is rejected at runtime in two places.

- The field set is defined once. Every operation over "all provider links" follows from that definition. Adding a provider either causes a compile error everywhere it matters or needs one table entry. `[Decided by user]`
- No reflection in production code. `[Decided by user]`
- Stored JSON shape and key names unchanged. `[Decided by user]`

## 2. Decisions

| # | Decision | Status | § |
|---|----------|--------|---|
| 1 | `Links: ProviderLinks` nested in `Record` and `CandidateRecord`; YouTube is one `YouTube: YouTubeLink option`; no map | Accepted; OQ-P1 answered | 3 |
| 2 | One provider table in `Core.Providers`: data plus two accessors (`Url`, `Keep`). Empty, diff and reset come from `Providers.empty` and record equality | Accepted | 4 |
| 3 | Flat `RecordDto` kept; provider keys from `Providers.Keys`; `storedKeys` derived; one shared `linkErrors` | Accepted | 5 |
| 4 | Hosts only in the table; YouTube origin and URL forms only in `Core.YouTubeMusic` | Accepted | 6 |
| 5 | No new file, compile order unchanged; Core, Catalogue and Pipelines stay pure | Accepted | 7 |
| 6 | Six migration steps, each buildable and green | Accepted | 8 |
| 7 | Guards G1 to G4, and FS0025 (incomplete match) as a compile error | Accepted | 9 |
| 8 | No change to JSON, logs or behaviour; one unreachable message removed | Accepted | 10 |
| - | "Constants" module: no general module; the provider part goes into `Core.Providers` | Accepted | 4.3 |

---

## 3. Model shape `[Accepted]`

```fsharp
namespace KassettenWechsler.Linkfire

/// The YouTube Music slot. ListId is the album list id (OLAK5uy_...) the URL was derived from (ADR-55).
type YouTubeLink = { Url: string; ListId: string option }

type ProviderLinks = {
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
    YouTube        : YouTubeLink option
}

type Record          = { Number: int; Title: string; Description: string; LinkfireUrl: string option; Links: ProviderLinks; LastChecked: DateTimeOffset option }
type CandidateRecord = { Number: int; Title: string; Description: string; LinkfireUrl: string option; Links: ProviderLinks }
```

Why:
- With nesting, eight of the listed sites become one expression each. Copying is `Links = c.Links`, diffing is `e.Links <> c.Links`, the reset is `Links = Providers.empty`, and the emptiness check is `links = Providers.empty`. Structural equality covers every field, including future ones, without a table.
- The pair means a list id without a URL cannot exist in the model. Only the flat JSON can still express it, so only the codec checks for it (§5).
- The field names stay the same (`SpotifyUrl` ↔ `spotify_url`), so most diffs are `x.SpotifyUrl` → `x.Links.SpotifyUrl`.

**`Url`, not `BrowseUrl`.** Before `YouTubeStep.derive` runs, the slot holds the raw classified link with `ListId = None`. That link is a playlist or watch URL from the catalogue or from Linkfire; `tests/CatalogueTests.fs:238` asserts a playlist URL in a candidate. The name `BrowseUrl` would be wrong for those values. The browse form is enforced where it is enforced today: in `Core.Validation` after derivation, and in `Core.RecordCodec` (ADR-51). Splitting raw and derived links into separate types is OQ-P3.

**Rejected: `Map<Provider, string>` or `Map<Provider, ProviderLink>`.** Iteration would be free, and a new provider would be one union case plus one table entry. But the YouTube pair does not fit a single value type. Either the list id moves outside the map, which brings back the list-id-without-URL state, or the value becomes a union that allows a Spotify key to hold a YouTube value. The map would also replace named fields with lookups at about 300 code and test sites. The flat codec would then need a lookup per key or a hand-written JSON writer, which puts byte-identical output at risk. **Choose the map instead** if providers become runtime configuration, grow past roughly ten, or the YouTube pair goes away.

---

## 4. Provider table `[Accepted]`

### 4.1 Shape (`Core/Providers.fs`, extended in place)

```fsharp
[<RequireQualifiedAccess>]
type Provider = Spotify | AppleMusic | AmazonMusic | Deezer | YouTubeMusic

/// Stored JSON keys of the provider slots. Literals, so RecordDto attributes can use them.
module Keys =
    [<Literal>] let SpotifyUrl = "spotify_url"
    // AppleMusicUrl "apple_music_url", AmazonMusicUrl "amazon_music_url", DeezerUrl "deezer_url",
    // YoutubeMusicUrl "youtube_music_url", YoutubeListId "youtube_list_id"

[<RequireQualifiedAccess>]
type UrlRule = Https | YouTubeBrowse                 // ADR-41, ADR-51

[<NoEquality; NoComparison>]
type ProviderSpec = {
    Provider  : Provider
    Key       : string           // stored key of the URL; also its name in `fields`, `kept` and messages
    ExtraKeys : string list      // further stored keys owned by the slot, in output order ([ youtube_list_id ] for YouTube)
    Hosts     : string list      // exact https hosts (ADR-31, ADR-44)
    Rule      : UrlRule          // stored-form check on the URL
    Url       : ProviderLinks -> string option                                  // reads the slot's URL
    Keep      : source: ProviderLinks -> target: ProviderLinks -> ProviderLinks // copies the whole slot (URL with list id)
}

val spec     : Provider -> ProviderSpec        // one exhaustive match: this is the table
val all      : ProviderSpec list               // [ Spotify; AppleMusic; AmazonMusic; Deezer; YouTubeMusic ] |> List.map spec; stored key order
val empty    : ProviderLinks
val isEmpty  : ProviderLinks -> bool           // links = empty
val classify : string list -> ProviderLinks    // host lookup built from `all`; result built as an explicit record expression
```

Example entry: `| Provider.YouTubeMusic -> { Provider = provider; Key = Keys.YoutubeMusicUrl; ExtraKeys = [ Keys.YoutubeListId ]; Hosts = [ Core.YouTubeMusic.Host ]; Rule = UrlRule.YouTubeBrowse; Url = fun l -> l.YouTube |> Option.map _.Url; Keep = fun source target -> { target with YouTube = source.YouTube } }`

Why two accessors and no setter: every write over all providers either copies a slot (null-preservation) or clears all of them (reset). `Keep` and `empty` do both without knowing the slot's type. Building links from URLs stays explicit in `classify`, where the compiler checks the record expression. **Cost:** the compiler does not tie record fields to table entries; test G3 does.

### 4.2 What each site becomes

| Site today | After | Kept correct by |
|------------|-------|-----------------|
| `Model.fs` 5-41 (three field lists) | one `ProviderLinks`, nested | type |
| `Providers.fs` 7-23 (union, host map) | `Provider`, `spec.Hosts`; host map built from `all` | table |
| `Providers.fs` 39-51 `classify` | explicit record expression; host lookup from the table | compiler |
| `Providers.fs` 53-54 `isEmpty`; `Validation.fs` 34 `hasProviders` | `links = empty`; `not (isEmpty c.Links)` | equality |
| `Validation.fs` 13-33; `RecordCodec.fs` 61-65 | one `Core.Validation.linkErrors` (§5) | table |
| `RecordCodec.fs` 89-90 `requiredKeys` | `storedKeys` (§5) | table, G1 |
| `RecordCodec.fs` 13-25, 35-46, 74-85 | DTO attributes use `Keys`; `toDto`, `linksOfDto` | compiler, G1 |
| `Reconcile.fs` 20-41 `providersOf`, `withProviders`, `fromCandidate` | `providersOf c = if c.LinkfireUrl.IsSome then Providers.empty else c.Links`; `withProviders` deleted; `Links = providersOf c` | nesting |
| `Reconcile.fs` 43-49 `providersDiffer` | `e.Links <> c.Links` | equality |
| `Reconcile.fs` 64-73 reset | `{ e with LinkfireUrl = Some b; Links = Providers.empty; LastChecked = None }` | `empty` |
| `Resolution.fs` 16-21 `presentFields` | `all` filtered by `Url`, mapped to `Key` | table |
| `Resolution.fs` 30-48 `applyResolved` | fold over `all`: extracted `Url` is None and stored `Url` is Some → `Keep` the stored slot and add `Key` to the kept list | table |
| `TkkgCatalogue.fs` 87-96 | `Links = links` | nesting |
| `YouTubeStep.fs` 8-17, `Resolve.fs` 40-57, `Discover.fs` 34, 40, 48-57 | `Derived of YouTubeLink option`; `derive … (stored: YouTubeLink option) (raw: string option)`; `storedDerivation` deleted; a stored link is reused only when it is `Some { Url = u; ListId = Some id }` and `id` equals the current list id (ADR-55); raw input = `links.YouTube \|> Option.map _.Url` | type |
| `integration_tests/LiveTests.fs` 59, 84 | `Providers.isEmpty`; `all \|> List.choose (fun s -> s.Url links)` | table |

Per-field code still written by hand: `Model.fs`, `Providers.empty`, `Providers.spec`, `Providers.classify`, `RecordDto`, `toDto`, `linksOfDto`. Each of these record expressions fails to compile when a field is added, or is checked by G1 or G3.

### 4.3 The "Constants" suggestion `[Accepted]`

**No general `Constants` module.** A module grouped by "is a constant" has many unrelated reasons to change, every other module ends up depending on it, and it hides who owns each value. The part of the idea that fits is one home for provider knowledge. That home is `Core.Providers`, extended as in §4.1, at its current compile position.

| Belongs in `Core.Providers` | Stays with its owner |
|-----------------------------|----------------------|
| `Provider` union; `Keys` literals for the provider slots; hosts; URL rule per provider; `Url`, `Keep`; `empty`, `isEmpty`, `classify` | ~~Record keys `number`, `title`, `description`, `linkfire_url`, `last_checked` and the timestamp format: `Core.RecordCodec` (owner of the schema)~~ Superseded by ADR-62: record keys are in `RecordKeys` (`Core/RecordKeys.fs`); the storage timestamp format stays `Core.RecordCodec.timestampFormat`, the log `ts` format is `Log.timestampFormat` |
| | YouTube host, browse and playlist URL forms, id patterns: `Core.YouTubeMusic` (the table references them, §6) |
| | `isHttpsUrl` and message texts: `Core.Validation` |
| | TKKG and Linkfire selectors and URLs: `Catalogue.*` (ADR-14). `NotFoundStopThreshold`: `Pipelines.YouTubeStep` (removed by ADR-73). Pause default: `Config`. ~~Log event names: emit sites (§10)~~ Superseded by ADR-62: log event and field names are in `Log.Event` and `Log.Field` |

---

## 5. Codec and shared validation `[Accepted]`

- `RecordDto` keeps its fields and declaration order. Provider attributes become `[<JsonPropertyName(Keys.SpotifyUrl)>]` and so on. ~~The five record keys stay as literal strings in the codec.~~ Superseded by ADR-62: they use `RecordKeys`.
- `storedKeys : string list` is public and replaces the private `requiredKeys`: `[ "number"; "title"; "description"; "linkfire_url" ] @ (Providers.all |> List.collect (fun s -> s.Key :: s.ExtraKeys)) @ [ "last_checked" ]`. Superseded by ADR-62 in the literals: the record keys are written as `RecordKeys.Number` and so on; the key order is unchanged.
- `toDto` reads provider values from `r.Links`. YouTube is written as `YouTube |> Option.map _.Url` and `YouTube |> Option.bind _.ListId`, each passed through `Option.toObj`.
- `linksOfDto : RecordDto -> ProviderLinks` is total: `YouTube = Option.ofObj dto.YoutubeMusicUrl |> Option.map (fun url -> { Url = url; ListId = Option.ofObj dto.YoutubeListId })`. The record is built only when there are no errors.
- `recordErrors` runs its checks in this order:
  1. shape;
  2. `linkfire_url` https;
  3. `Core.Validation.linkErrors label (linksOfDto dto)`;
  4. **orphan block**: when `youtube_list_id` is non-null and `youtube_music_url` is null, the malformed-id message (only if the id is malformed), then `youtube_list_id is set without youtube_music_url`, exactly as today;
  5. timestamp errors.

  The orphan block is the only check for a list id without a URL.
- `Core.Validation.linkErrors : label: string -> ProviderLinks -> string list` works as follows:
  - For each spec in `all` whose URL breaks its rule, it emits `"{label}: {Key} is not an absolute https URL"` (`Https`) or `"{label}: youtube_music_url must be a browse URL https://music.youtube.com/browse/MPREb_..."` (`YouTubeBrowse`).
  - Then, if `YouTube.ListId` is malformed, it emits `"{label}: youtube_list_id must be an album list id OLAK5uy_..."`.
  - `candidateErrors` = shape @ `linkfire_url` https @ `linkErrors` @ source errors.

## 6. Hosts and YouTube forms `[Accepted]`

- Hosts are listed only in the table (`spec.Hosts`). `providerOf` builds its host map from `all`, and `providerByHost` is deleted.
- `Core.YouTubeMusic` compiles before `Core.Providers` and owns the YouTube Music origin:
  - `[<Literal>] Host = "music.youtube.com"`, `browseUrl`, a new `playlistUrl listId`, and the id patterns;
  - `browseUrlPattern` is built from `Regex.Escape Host`.
- Users of the origin:
  - The table entry uses `Hosts = [ YouTubeMusic.Host ]`.
  - `normalise`, `Catalogue.YouTubeMusicPage.browseIdOf` (canonical check) and `Adapters.YouTubeMusicHttp` (fetch URL) use `Host` and `playlistUrl`.
  - The browse-URL message is built from `browseUrl "MPREb_..."`, which gives the same text.
  - Afterwards, `music.youtube.com` appears in exactly one place in `src` outside comments.
- The shape checks (`isBrowseUrl`, `isAlbumListId`, `normalise`) stay in `Core.YouTubeMusic`. The table names the rule (`UrlRule.YouTubeBrowse`), and `Core.Validation` applies it.

## 7. Compile order and layering `[Accepted]`

No new file, and the order in `src/KassettenWechsler.Linkfire.fsproj` stays as it is. Only rows whose contents or dependencies change are listed. New dependencies are in bold.

| File (in compile order) | Owns afterwards | May depend on | Kind |
|-------------------------|-----------------|---------------|------|
| `Model.fs` | `YouTubeLink`, `ProviderLinks`, `Record`, `CandidateRecord` | - | pure |
| `Core/YouTubeMusic.fs` | `Host`, `browseUrl`, `playlistUrl`, patterns, `normalise` | - | pure |
| `Core/Providers.fs` | the table, `Keys`, `empty`, `isEmpty`, `classify` | Model, YouTubeMusic | pure |
| `Core/Validation.fs` | `isHttpsUrl`, `linkErrors`, `candidates` | Model, **Providers**, YouTubeMusic | pure |
| `Core/RecordCodec.fs` | DTO, `storedKeys`, `decode`, `encode` | Model, **Providers**, Validation, YouTubeMusic | pure |
| `Core/Reconcile.fs` | merge | Model, **Providers** | pure |
| `Core/Resolution.fs` | queue, `applyResolved`, `merge` | Model, **Providers** | pure |
| `Catalogue/TkkgCatalogue.fs` | unchanged role | Model, Providers | pure (fetch injected) |
| `Catalogue/YouTubeMusicPage.fs` | unchanged role | **Core.YouTubeMusic** | pure |
| `Pipelines/YouTubeStep.fs` | `derive` | Model, Ports, Core.YouTubeMusic | orchestration |
| `Adapters/YouTubeMusicHttp.fs` | unchanged role | Ports, Pacer, Catalogue.YouTubeMusicPage, **Core.YouTubeMusic** | effect |

Catalogue and Pipelines stay pure: no new effect, no I/O, no new port. Every new dependency points from a later file to an earlier, pure Core module.

---

## 8. Migration plan `[Accepted]`

Each step builds `src`, `tests` and `integration_tests` and keeps every unit test green. The count starts at 230.

| Step | Change | Tests | Count |
|------|--------|-------|-------|
| 1 | YouTube origin in one place (§6): `Host`, `playlistUrl`, pattern built from `Host`. Used by the `Providers` host map, `YouTubeMusicPage`, `YouTubeMusicHttp` and both browse-URL messages | unchanged | 230 |
| 2 | YouTube pair: add `YouTubeLink`. Replace `YoutubeMusicUrl` + `YoutubeListId` with `YouTube` in `ProviderLinks`, `Record` and `CandidateRecord`. `Derived of YouTubeLink option`; `derive` takes `YouTubeLink option`; delete `storedDerivation`. Validation drops the orphan branch. The codec maps the pair and keeps the orphan block (§5). `applyResolved` keeps the pair as one value | adjust builders. Delete `ValidationTests` "a candidate with a youtube list id and no youtube url is rejected", because that candidate can no longer be built. Make the existing codec orphan test assert the message texts | 229 |
| 3 | Nesting: `Links: ProviderLinks` in `Record` and `CandidateRecord`. Add `Providers.empty`. `isEmpty`, `hasProviders` and Reconcile as in §4.2 | builders change to `x.Links.…` | 229 |
| 4 | Table: public `Provider`, `Keys`, `UrlRule`, `ProviderSpec`, `spec`, `all`; host map built from `all`. Add `<WarningsAsErrors>FS0025</WarningsAsErrors>` to `src/KassettenWechsler.Linkfire.fsproj`, and fix in this step any FS0025 the build already reports | add G2, G3, G4 | 232 |
| 5 | Consumers read the table: `Validation.linkErrors` (both callers), `storedKeys`, DTO attributes from `Keys`, `presentFields`, `applyResolved`, `LiveTests` lines 59 and 84 | add G1 | 233 |
| 6 | Docs (architect): `implementation_architecture.md` §2 (also add the YouTube modules that are missing there today), §3.1, §9 row 3, §12; `youtube_music_design.md` §3.1, §4, §6.1; ADR statuses | - | 233 |

Steps 2 and 3 are mechanical but touch many tests; review them only for "no logic change". The logic is in steps 4 and 5.

## 9. Guards for the single definition `[Accepted]`

| ID | Test (file) | Asserts | Catches |
|----|-------------|---------|---------|
| G1 | stored keys are the encoded keys, in order (`RecordCodecTests`) | Encode one record with every field set and read the object's property names with `JsonDocument`. They equal `storedKeys`, and they equal the keys of the test's hand-written `fullFields` (the schema oracle) | a DTO key with no table entry, or the reverse; key order drift; a schema change nobody reviewed. No reflection |
| G2 | every provider has one table entry (`ProvidersTests`) | The cases from `FSharpType.GetUnionCases typeof<Provider>` equal `all \|> List.map _.Provider`, in the same order | a case missing from `all` (FS0025 already covers `spec`). Reflection in tests only |
| G3 | the table owns every slot (`ProvidersTests`) | A hand-written `full : ProviderLinks` with every slot set (YouTube with a list id). `all \|> List.fold (fun acc s -> s.Keep full acc) empty = full`, and for each `s`, only `s` reads a URL from `s.Keep full empty` | a field without an entry, or a wrong accessor. `full` stops compiling when a field is added |
| G4 | hosts are unique and classify into their slot (`ProvidersTests`) | Hosts are distinct across `all`; for each host `h` of `s`, `s.Url (classify [ $"https://{h}/x" ])` is `Some` | duplicate or misrouted hosts |

## 10. What does not change `[Accepted]`

- **Stored JSON:** keys, key order, explicit nulls, indentation and line endings, timestamp format. The output is byte-identical (existing codec tests plus G1).
- **Logs:** event names, field names, and the values of `fields` and `kept`. The table order equals today's hand-written order: spotify, apple, amazon, deezer, youtube.
- **Messages:** same text and same order per record, with one exception. `candidate N: youtube_list_id is set without youtube_music_url` is removed. It cannot occur today, because `derive` never yields a list id without a URL, and after step 2 such a candidate cannot be built. The codec keeps `record N: youtube_list_id is set without youtube_music_url`.
- **Behaviour:** merge cases (§9 of the architecture), null-preservation (the YouTube pair is kept as one, ADR-55), reuse and 404 rules (ADR-48, ADR-55), classification preference (ADR-56), exit codes. `LinkfireResolver.Resolve` still returns `ProviderLinks` (since ADR-74 it returns `LinkfirePage`: `PageLinks` with the `ProviderLinks`, or `PageGone`).

## 11. Adding a provider after this change

1. Add `Provider.X`. FS0025 then fails `spec`, so add the table entry: key literal, hosts, rule, `Url`, `Keep`.
2. Add `ProviderLinks.XUrl`. This breaks compilation of `empty`, `classify`, `linksOfDto` and the test builders, including G3's `full`.
3. Add `RecordDto.XUrl` with `[<JsonPropertyName(Keys.XUrl)>]` at the table's position. This breaks `toDto`. G1 checks the order; update `fullFields` and `new_spec.md` §2.

After that, validation, required keys, the `fields` and `kept` logs, diffing, the reset, the emptiness check and null-preservation work without further edits.

## 12. Open questions (all answered: `implementation_architecture.md` §14)

| ID | Question | Blocks | Recommendation |
|----|----------|--------|----------------|
| OQ-P1 | `implementation_architecture.md` §3.1 marks the record shape as Accepted. Do you accept the in-memory change to a nested `Links` and the YouTube pair? The stored JSON does not change | Steps 2 and 3 | Yes |
| OQ-P2 | `new_spec.md` §2 still lists nine keys, but the stored file has eleven: the `youtube_music_design.md` §3.4 amendments were never applied. Apply them now? | G1's oracle should match the spec (step 5) | Yes, before step 5. Either the user edits the spec or allows the engineer to |
| OQ-P3 | Split the raw classified YouTube link and the derived browse link into separate types? A playlist URL in the store would then be a compile error, and the field could be called `BrowseUrl` | Nothing in this design | Not now. It changes the catalogue's output type and Discover's flow. Revisit if a second provider needs a derivation step |
