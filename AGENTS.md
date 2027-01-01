# AGENTS.md

Jellyfin plugin (C#/.NET 10) that downloads anime opening and ending themes from AnimeThemes into
`theme-music/` / `backdrops/` next to each series or movie. Fork of `EusthEnoptEron/jellyfin-plugin-animethemes`;
issues/PRs from upstream are a useful source of feature ideas (many already implemented here).

## Commands

```sh
dotnet build Jellyfin.Plugin.AnimeThemes.sln -c Release     # 0 warnings: TreatWarningsAsErrors + AllEnabledByDefault
dotnet format Jellyfin.Plugin.AnimeThemes.sln --verify-no-changes
```

- Formatting: `prettier --write .` (Prettier defaults; the agent harness runs it on save). Keep
  files prettier-clean instead of working around the formatter. `manifest.json` is excluded in
  `.prettierignore` because jprm owns its layout.
- Requires the **.NET 10 SDK** (`net10.0`). On macOS it may live in `~/.dotnet` and not be on `PATH`.
- There is **no unit test suite** (`test.yaml` only builds). Verify behavior against the live
  AnimeThemes GraphQL API (`https://graphql.animethemes.moe/`, POST to `/`) with a scratch console
  app that references the plugin project. Useful probes: introspect `__type(name: "...")` for schema
  details; call `filterAnimeByExternalSite` with real AniDB ids (for example `69` = One Piece, a
  worst-case franchise) and assert deserialization, series expansion and `size` binding.
- **End-to-end check**: run a native Jellyfin server (macOS build under
  `repo.jellyfin.org/files/server/macos/latest-stable/arm64/`) with isolated `-d/-c/-C/-l` dirs.
  Jellyfin 12 loads plugins from **`<data>/plugins/<Name>/`** and the folder **must contain
  `meta.json`** (from the release zip); a bare DLL is silently ignored. First run:
  `POST /Startup/User` then `POST /Startup/Complete`; authenticate with
  `Authorization: MediaBrowser Token="…"`. The AniDB plugin is not needed for testing: patch the
  series with `POST /Items/{id}` body `{"Name": …, "ProviderIds": {"AniDB": "69"}}`, trigger
  `POST /ScheduledTasks/Running/{id}` for `Search For Anime Themes`, and expect
  `theme-music/*.mp3` beside the series folder. Jellyfin 12 ships Polly itself and the plugin
  binds the server's copies at runtime, so the zip carries only the DLL and `meta.json`.
- **Before pushing**: build and `dotnet format` clean, then let CodeQL run and confirm **0 open
  code-scanning alerts**. `cs/catch-of-all-exceptions` has reappeared after refactorings before,
  so re-check after any change to catch blocks.
- Build/test/CodeQL workflows `paths-ignore` `**/*.md` on pushes, so docs-only pushes are
  CI-silent. Pull requests always run both CodeQL workflows so the PR decoration sees every
  scanning configuration.

## Architecture

Single project (`Jellyfin.Plugin.AnimeThemes`), no test project. Execution flow:

1. `Tasks/ScheduledThemeSearchTask` (`IScheduledTask`, auto-discovered by Jellyfin, so no DI
   registration is needed; 12 h interval trigger) calls `BaseThemeSearchTask.FindAndProcessAsync`.
2. Libraries are filtered by include/exclude **regexes** from config against library names
   (`GetApplicableItems`), then `Series` and `Movie` items are queried (`InternalItemsQuery`,
   `IsVirtualItem = false`, `Recursive = true`, scoped to the matched libraries).
3. Items are chunked (50) into `AnimeThemesDownloader.ResolveItems`:
    - collects the item's external ids for the supported sites (AniDB, AniList, MAL; provider id
      keys `AniDB` / `AniList` / `MAL` or `MyAnimeList`, **case-insensitive** dictionary) and any
      **child seasons'** ids; with `MatchByTitle` on, items without any id fall back to a title
      search (`search` query, gated by the season-matching title rules and the year window)
    - `AnimeThemesApi.FindByExternalIds` batches ids (25 per request per site) and expands each match with the
      sibling anime in its AnimeThemes `series` group that are **seasons of the same show**. The
      series grouping is franchise-wide (spin-offs, movies, remakes; remakes share the exact title,
      and only the year separates them), so siblings pass two gates: `IsSameShow` (same format and
      title match after stripping season markers and premiere year within 10) and `AnimeRelations`
      (AniList prequel/sequel reachability; seasons chain through these, while
      `SPIN_OFF`/`ALTERNATIVE` do not). AniList ids come from the AnimeThemes resources; relations
      are cached in `animethemes-relations.json` beside the plugin config and unknown data falls
      back to the title heuristic
    - yields per-item theme pools (`ItemWithAnime`) covering all matched anime
4. `AnimeThemesDownloader.HandleAsync` processes items through `Parallel.ForEachAsync`
   (parallelism config, clamped ≥ 1): theme selection (`GetBestThemes` filters and `Rate()`
   scoring, `DistinctBy(Entry.Id)`, one file per theme **version**), then per media type the
   file lifecycle (rename-migration, download with ffmpeg, cleanup), then `RefreshMetadata` when
   anything changed.

Other pieces:

- `AnimeThemesApi.cs`: GraphQL client. `filterAnimeByExternalSite(site: ANIDB, id: [Int!])`
  (renamed from `findAnimeByExternalSite` in the 2026 schema update) is purpose-built for this
  plugin; the JSON:API it used to call is **deprecated and will be
  removed**. Do not use it. GraphQL errors arrive as HTTP 200 with `errors[]`.
- `AnimeRelations.cs`: AniList relation lookups (prequel/sequel graph) used to tell seasons from
  spin-offs; batched at 15 ids per request with 500 ms pacing because AniList rate-limits by query
  cost.
- `PluginServiceRegistrator.cs`: DI; two named HttpClients (`AnimeThemes` for the API,
  `AnimeThemesMedia` for CDNs), both behind `PollyResilienceHandler` (retries 408/429/5xx,
  honors `Retry-After`). `AnimeThemesDownloader` is a **singleton** (it is captured by the
  singleton scheduled task).
- `Models/`: GraphQL DTOs, **one type per file** (StyleCop SA1402). Everything binds via
  `JsonPropertyName`. Only many-to-many relations are `{ nodes: [...] }` connections
  (`VideoConnection`, `SeriesConnection`, `AnimeConnection`); one-to-many relations are plain
  lists (`Anime.themes`, `Theme.entries`, `Anime.resourcesV2`). The 2026 schema update renamed
  `findAnimeByExternalSite` to `filterAnimeByExternalSite`, `animethemes` to `themes`,
  `animethemeentries` to `entries`, `resources` to `resourcesV2`, and `Series.name` to
  `Series.title.romaji`; the C# types keep the old `AnimeTheme`/`AnimeThemeEntry` names. Later
  additions in use: `Video.resolution`/`uncen`/`subbed`/`lyrics` (encode scoring),
  `Theme.song.title.romaji` (file naming), `Anime.synonyms` (`IsSameShow` matching) and
  `Entry.favoritesCount` (ordering tie-break).
- `Configuration/configPage.html`: legacy Jellyfin web config page (emby-* elements, `ApiClient`
  globals). This is still the supported mechanism on Jellyfin 12; keep that style.

## Models and GraphQL shape gotchas

- `Anime.title` is a nested `AnimeTitle`; the display name is `title.romaji` (see `Anime.Name`).
- `AnimeThemeEntry` is a **version** of a theme (`version` 1, 2, 3 …; for example Bakemonogatari's
  ED1 has three), not an alternate encode; a `Video` is an encode of a version. Versions are all
  wanted ("the show has several OPs"), so selection keeps **every entry** and only collapses the
  encodes of one entry into the best-rated `Video`.
- Enums use `[JsonConverter(typeof(JsonStringEnumConverter))]` on the enum type itself. The API's
  `VideoOverlap` values are `NONE`/`TRANS`/`OVER`; `OverlapType.Transition` is aliased to `TRANS`
  via `[JsonStringEnumMemberName("TRANS")]`; `ThemeType` gained `IN` (insert songs).
- Nullable per schema even though C# types say otherwise: `Video.Overlap`, `Resource.ExternalId`,
  `Video.Audio`. Handle nulls (a missing `audio` means the theme is skipped, not crashed).
- `Models.Video` and `MediaBrowser.Model.Entities.Video` collide; the downloader aliases
  `Video = Jellyfin.Plugin.AnimeThemes.Models.Video` (and `MediaType`). Do not remove the aliases.

## Theme file naming is the state machine

`{order}_{name}__{marker}__{size}-other.ext` in `theme-music/` (`.mp3`) or `backdrops/` (`.webm`):

- `order` is the theme-type rank and a **per-type 1-based counter** (`0-01`, `0-02` … for openings,
  `1-` for insert songs, `2-` for endings), numbered in (year, season, sequence, version, name)
  order.
  Numbers are unique within the pool. Never reuse the per-anime `sequence` (multi-season pools
  produced duplicate `0-01`s and `0-00` for null sequences)
- `name` is the song title (`Theme.song.title.romaji`, sanitized) when the API provides one, and
  the source file name otherwise
- `marker` is `n` (loudnorm mode) or volume×100
- `size` is the upstream byte size, so a changed file is a _new_ file (auto-refresh)
- `-other` is the extra-file suffix so Sonarr/Radarr skip theme media in disk scans (their
  `ExcludedExtraFilesRegex` matches `-(other|trailer|…)` before the extension). Jellyfin classifies
  theme media by **folder** (`backdrops`/`theme-music` win before suffix rules in
  `ExtraRuleResolver`), so the suffix is invisible to it

Existence of the wanted name means "current". `CleanDirectory` deletes only names matching
`PluginThemeFilePattern` (`^.+__(?:n|\d+)(?:__\d+)?(?:-other)?(?:\.tmp)?\.(?:mp3|webm)$`), and
hand-made files are never touched. **Any naming change must update the regex, `MigrateLegacyName`
(rename-based migration; identity is marker and size only, with the `\d+-\d+_` prefix and the
`-other` suffix stripped — the name is deliberately not part of it, so name-derivation changes
migrate by rename), and `PluginThemeFilePattern` together**, or upgrades will re-download or
mis-attribute files. ffmpeg writes to a `*.tmp.*` name and is `File.Move`d into place on success
only. A partial file must never count as valid.

Note on playback order: jellyfin-web requests theme media with `sortBy=Random`
(`src/components/themeMediaPlayer.js`). Background playback is shuffled **by design**, and there is
no supported server-side option to change it (shadowing the `ItemSortBy.Random` comparer is
possible via DI but would break Shuffle everywhere). The numbering only governs theme lists and
clients that keep list order; `jellyfin-ordered-theme-playback.user.js` in the repo root strips
`sortBy=Random` in the browser for ordered web playback.

## Config surface (PluginConfiguration)

- `DegreeOfParallelism` (1 to 8, clamped ≥ 1), `IncludeLibraries` / `ExcludeLibraries` (regexes),
  `MatchByTitle` (opt-in title matching for items without provider ids), and per-media-type
  `MediaTypeConfiguration`: `FetchType` (None/Single/Random/All; Random is pseudo-random but
  stable per item, so runs never churn downloads), ignore flags, `Volume` (baked in),
  `NormalizeLoudness` (ffmpeg `loudnorm` instead of fixed volume).
- Series use the **global** Audio/Video settings; Movies use `MovieSettings` (a separate
  `CollectionTypeConfiguration`). See `HandleAsync`.
- The config page posts numbers as strings; Jellyfin's `JsonDefaults` (`AllowReadingFromString`,
  string enums) coerces them. `FetchType` values are the enum names (`None`/`Single`/`Random`/`All`).

## API etiquette (AnimeThemes)

- **90 requests per minute** (`X-RateLimit-*` headers, 429 + `Retry-After` when exceeded); query
  depth ≤ 15; complexity ≤ 200 (their words: experimental and debatable). Series expansion makes
  queries heavier, so keep batch sizes sane and verify worst cases (One Piece, AniDB `69`)
  against the live API when changing query shape.
- A **User-Agent is required** (403 without one). Use the product token set in
  `PluginServiceRegistrator`. UAs containing the substring `jellyfin` get 403 on top of that
  (case-sensitive Cloudflare rule), which is why the token is spelled `jf-plugin-animethemes`.
- The media CDNs (`v./a.animethemes.moe`) shed parallel load with **503 bursts**. Downloads are
  retried (Polly, honors `Retry-After`) and paced through a global `DownloadGate` (500 ms).

## Patterns that must not change

- Never `Path.Combine` with untrusted relative paths. Use `CombineRelative` (CodeQL
  `cs/path-combine`; rooted input must throw).
- Never an unfiltered `catch (Exception)`. CodeQL `cs/catch-of-all-exceptions` flags it. The
  house pattern distinguishes user cancellation from timeouts (timeouts surface as
  `TaskCanceledException`):

    ```csharp
    catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    ```

- Cleanup runs **after** downloads and is skipped entirely when a download failed or when all
  candidates were dropped by unusable API payloads. A failure must never remove existing themes.
  Its deletions count as "changes" so metadata refreshes.
- Disposables get `using` (`cs/local-not-disposed`): ffmpeg `Process`, `SemaphoreSlim`.
- Workflow `uses:` pins are commit SHAs with version comments (CodeQL `actions/unpinned-tag`);
  every job declares `permissions:` (`actions/missing-workflow-permissions`).

## CI and GitHub

9 workflows (`build`, `test`, `check-jprm`, `check-meta-plugins`, `scan-codeql` for C#,
`scan-codeql-actions` for Actions and JS, `dependency-review`, `sync-labels`, `publish`) plus
Dependabot (`.github/dependabot.yml`:
weekly nuget and github-actions, `dependencies`/`nuget`/`github-actions` labels). Renovate was
removed to avoid duplicate PRs. Workflows are fork-aware (`${{ github.repository }}` gates) and call
reusable `jellyfin/jellyfin-meta-plugins` workflows at SHA pins. `check-meta-plugins` (weekly and on
changes to the workflows that hold the pin) diffs the pin against upstream `master` in the job
summary and opens a bump PR only when the delta is more than submodule-pointer churn; Dependabot
cannot track branch-SHA pins, so without it the pin drifts silently. Both bump bots
(`check-meta-plugins`, `check-jprm`) push their branches with the `META_PLUGINS_BOT_TOKEN`
repository secret — a fine-grained PAT scoped to this repo with Contents, Pull requests, Workflows
and Issues: write — because `GITHUB_TOKEN` can never push `.github/workflows/` changes (no
`permissions:` block helps). Without the secret, a drift run opens or updates a
`chore: … pin drift` issue instead and closes it once the pin is current again.

`publish.yaml` runs on GitHub release. JPRM builds the zip, the assets (md5 and sha256 checksums)
go to the release, and `jprm repo add ./manifest.json <zip> --plugin-url …` updates `manifest.json`
(checksum, newest-first order) and opens a PR with the update. `manifest.json` is
machine-maintained: never hand-edit entries. That PR needs the repo setting _Allow GitHub Actions
to create and approve pull requests_ on the _Actions_ page (`can_approve_pull_request_reviews`);
without it the job fails right after pushing its branch. The `jprm==<version>` pip pin lives inline
where Dependabot cannot see it; `check-jprm` (weekly and on changes to `publish.yaml`) validates it
against PyPI and opens a bump PR when it falls behind.

## Releasing (see README "Development and releasing" for the full flow)

- **Everything lands through a pull request.** `main` is ruleset-protected ("Protect main": no
  force-push or deletion, PR required, admins may bypass). Fixes, releases and automation all
  follow this; merge your own PRs once CI is green. **Squash-merge** PRs so each change is one
  commit titled `title (#N)`, matching the existing history; merge commits leave the branch commit
  plus a near-duplicate merge commit in the log.
- Version is `major.minor.patch.0`, set in **both** `Directory.Build.props` (3 fields) and
  `build.yaml` (`version:`). The git tag equals the version exactly (`7.3.1.0`).
- Keep `targetAbi: "12.0.0.0"`. It is the minimum server version, not the current one.
- `build.yaml` `changelog:` becomes the manifest entry text at release time.
- Release by merging the version-bump PR, then running `gh release create <version> --target main
--title <version> --notes '...'`. The publish workflow does the rest and opens a PR with the
  `manifest.json` update. Merge it too. Never re-cut a published version; ship a patch bump.
- jprm gotchas when dry-running locally: run **from the repo root** (it finds `build.yaml`
  there), `python -m jprm plugin build . --dotnet-framework net10.0 --output <existing dir>`,
  and `repo add` needs `./manifest.json` (a bare `manifest.json` fails its path check).

## Log vocabulary (users quote these in bug reports)

- `Skipping N of M item(s) without a supported provider id (AniDB/AniList/MAL)`: no metadata plugin wrote an id; install one and refresh metadata, or enable `MatchByTitle`.
- `AnimeThemes API announcement: …`: the API published a notice (e.g. planned maintenance); logged at warning level at the start of each run with the link title and resolved URL.
- `Title search for … matched …`: the title fallback ran for an item without provider ids.
- `{Type}: AnimeThemes has no themes for this anime yet`: the series exists upstream and no openings or endings are published.
- `{Type}: none of the N available theme video(s) match the configured filters`: relax the ignore flags.
- `keeping existing theme files because a download failed this run`: cleanup was skipped; the next run retries the download and then cleans up.
- `keeping existing theme files: all N available theme video(s) were dropped by unusable API payloads`: an upstream data problem (for example missing `audio`), not the config; themes survive until the API is healthy.
- `Download failed … 503`: CDN rate limiting; retries and the next run recover (keep parallelism low).
