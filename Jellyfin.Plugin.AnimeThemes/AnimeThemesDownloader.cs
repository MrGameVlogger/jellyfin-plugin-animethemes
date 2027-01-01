using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Exceptions;
using Jellyfin.Plugin.AnimeThemes.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using MediaType = Jellyfin.Plugin.AnimeThemes.Models.MediaType;
using Video = Jellyfin.Plugin.AnimeThemes.Models.Video;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Class that is responsible for downloading themes.
/// </summary>
public class AnimeThemesDownloader : IDisposable
{
    private const string ThemeMusicFileName = "theme.mp3";
    private const string ThemeMusicDirectory = "theme-music";
    private const string ThemeVideoDirectory = "backdrops";

    /// <summary>
    /// Matches the theme file names created by this plugin: theme name, volume marker, optional
    /// upstream size marker, the <c>-other</c> extra suffix and an optional temporary suffix. Only
    /// files matching this pattern are ever deleted, so files placed in these folders by hand are
    /// left alone.
    /// </summary>
    private static readonly Regex PluginThemeFilePattern = new(
        @"^.+__(?:n|\d+)(?:__\d+)?(?:-other)?(?:\.tmp)?\.(?:mp3|webm)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Matches a theme file name and captures the part that identifies the theme regardless of its
    /// ordering prefix, name or extra suffix: the processing marker and the upstream size. The
    /// name is deliberately not part of the identity, so a name derivation change (e.g. to song
    /// titles) renames existing files into place instead of re-downloading them.
    /// </summary>
    private static readonly Regex ThemeIdentityPattern = new(
        @"^(?:\d+-\d+_)?.+?(?<identity>__(?:n|\d+)__\d+)(?:-other)?\.(?:mp3|webm)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Paces media downloads so bursts of parallel work do not trip the CDN's rate limiting.
    /// </summary>
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    /// <summary>
    /// The external sites a lookup understands, with the provider id keys Jellyfin metadata
    /// sources write for them.
    /// </summary>
    private static readonly (string Site, string[] Keys)[] KnownSites =
    [
        ("ANIDB", ["AniDB"]),
        ("ANILIST", ["AniList"]),
        ("MAL", ["MAL", "MyAnimeList"]),
    ];

    private readonly HttpClient _client;
    private readonly AnimeThemesApi _api;
    private readonly ILogger<AnimeThemesDownloader> _logger;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesDownloader"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Media Encoder to convert OGG files.</param>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="relations">Season relations used to prune franchise siblings.</param>
    public AnimeThemesDownloader(IMediaEncoder mediaEncoder, IHttpClientFactory clientFactory, ILogger<AnimeThemesDownloader> logger, ILibraryManager libraryManager, AnimeRelations relations)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _libraryManager = libraryManager;
        _client = clientFactory.CreateClient("AnimeThemesMedia");
        _api = new AnimeThemesApi(clientFactory, relations, logger);
    }

    /// <summary>
    /// Checks if this item should be processed.
    /// </summary>
    /// <param name="item">Item to check.</param>
    /// <param name="configuration">The configuration that sets the rules.</param>
    /// <returns>Whether item should be processed.</returns>
    public bool ShouldUpdate(BaseItem item, PluginConfiguration configuration)
    {
        // Every anime is re-checked on every run so newly added themes are picked up,
        // obsolete ones removed and replaced content re-downloaded. Items without any
        // provider id still count when title matching is on.
        return GetExternalIds(item).Count > 0 || configuration.MatchByTitle;
    }

    /// <summary>
    /// Logs the announcements the AnimeThemes API publishes, so planned maintenance shows up in
    /// the run log instead of as a mysterious failure.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async ValueTask LogAnnouncementsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var announcement in await _api.GetAnnouncementsAsync(cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("AnimeThemes API announcement: {Announcement}", announcement);
        }
    }

    /// <summary>
    /// Resolves a list of BaseItems to a list of BaseItems with their corresponding anime object.
    /// </summary>
    /// <param name="items">Chunk of items.</param>
    /// <param name="configuration">The configuration that sets the rules.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A filtered list of items to be processed with their corresponding anime.</returns>
    public async IAsyncEnumerable<ItemWithAnime> ResolveItems(BaseItem[] items, PluginConfiguration configuration, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Multi-season series: seasons can carry their own provider ids and count as lookup
        // sources for the series, so no season's themes are missed.
        var seasonIdsByItem = GetSeasonProviderIds(items, cancellationToken);

        var lookupIds = new HashSet<(string Site, int Id)>();
        foreach (var item in items)
        {
            lookupIds.UnionWith(GetExternalIds(item));

            if (seasonIdsByItem.TryGetValue(item.Id, out var seasonIds))
            {
                lookupIds.UnionWith(seasonIds);
            }
        }

        var animeById = await _api.FindByExternalIds(lookupIds, cancellationToken).ConfigureAwait(false);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<(string Site, int Id)> ids = [.. GetExternalIds(item)];
            if (seasonIdsByItem.TryGetValue(item.Id, out var seasonIds))
            {
                ids.AddRange(seasonIds);
            }

            // All matches count: the anime of the item itself and the other seasons of its
            // AnimeThemes series, de-duplicated.
            var matched = new Dictionary<int, Anime>();
            foreach (var id in ids)
            {
                foreach (var anime in animeById.GetValueOrDefault(id) ?? [])
                {
                    matched.TryAdd(anime.Id, anime);
                }
            }

            // Items without any provider id can still match by title when the user opts in. An
            // id-based miss is authoritative and never falls back to titles.
            if (matched.Count == 0 && ids.Count == 0 && configuration.MatchByTitle && !string.IsNullOrWhiteSpace(item.Name))
            {
                foreach (var anime in await _api.FindByTitle(item.Name, item.ProductionYear, cancellationToken).ConfigureAwait(false))
                {
                    matched.TryAdd(anime.Id, anime);
                }
            }

            if (matched.Count == 0)
            {
                continue;
            }

            yield return new ItemWithAnime(item, new ReadOnlyCollection<Anime>([.. matched.Values]));
        }
    }

    /// <summary>
    /// Collects the external ids of the seasons of the given series.
    /// </summary>
    /// <param name="items">The items to inspect.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Season external ids, keyed by the id of the parent item.</returns>
    private Dictionary<Guid, List<(string Site, int Id)>> GetSeasonProviderIds(BaseItem[] items, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, List<(string Site, int Id)>>();
        var series = items.Where(it => it.GetBaseItemKind() == BaseItemKind.Series).ToList();
        if (series.Count == 0)
        {
            return result;
        }

        IReadOnlyList<BaseItem> seasons;
        try
        {
            seasons = _libraryManager.GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Season],
                    Recursive = true,
                },
                series);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Season ids are only extra lookup sources; a hiccup here must not abort the run.
            _logger.LogError(e, "Could not list the seasons of {Count} series(s); continuing without them", series.Count);
            return result;
        }

        foreach (var season in seasons)
        {
            foreach (var id in GetExternalIds(season))
            {
                if (!result.TryGetValue(season.ParentId, out var list))
                {
                    list = [];
                    result[season.ParentId] = list;
                }

                list.Add(id);
            }
        }

        return result;
    }

    /// <summary>
    /// Processes an item, downloading its themes if applicable.
    /// </summary>
    /// <param name="item">The DB item to process.</param>
    /// <param name="animes">The anime belonging to the item, including the other seasons of its series.</param>
    /// <param name="configuration">Configuration of the plugin.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task that runts until item is done processing.</returns>
    public async ValueTask HandleAsync(BaseItem item, IReadOnlyList<Anime> animes, PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        _logger.LogInformation("[{Id}] Attempting to filter themes for: {Name} (AniDB={AniDbId}, AnimeThemes={AnimeThemesId}, {MatchCount} anime match(es))", item.Id, item.Name, animes[0].AniDbId, animes[0].Id, animes.Count);

        bool isMovie = item.GetBaseItemKind() == BaseItemKind.Movie;
        var collectionTypeConfig = isMovie ? configuration.MovieSettings : new CollectionTypeConfiguration { AudioSettings = configuration.AudioSettings, VideoSettings = configuration.VideoSettings };

        // Process videos
        bool videoChanged = await ProcessMediaType(MediaType.Video, animes, item, collectionTypeConfig, cancellationToken).ConfigureAwait(false);

        // Process audios
        bool audioChanged = await ProcessMediaType(MediaType.Audio, animes, item, collectionTypeConfig, cancellationToken).ConfigureAwait(false);

        if (videoChanged || audioChanged)
        {
            _logger.LogInformation("[{Id}] Saving metadata", item.Id);
            try
            {
                await item.RefreshMetadata(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(e, "[{Id}] Metadata refresh failed", item.Id);
            }
        }
        else
        {
            _logger.LogInformation("[{Id}] Finished without changes", item.Id);
        }
    }

    private async ValueTask<bool> ProcessMediaType(MediaType type, IReadOnlyList<Anime> animes, BaseItem item, CollectionTypeConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var settings = type == MediaType.Audio ? configuration.AudioSettings : configuration.VideoSettings;

        // One file per theme *version*: a theme can carry several entries (v1, v2, …) and each is
        // a cut the show actually used, not a replacement for the others. Only the multiple
        // encodes of the same version collapse into the best-rated one.
        var distinctThemes = GetBestThemes(animes, settings).DistinctBy(it => it.Entry.Id);

        // Pick themes according to fetch type
        var requiredThemes = PickThemes(settings.FetchType, distinctThemes, item.Id);

        // Turn them into downloadable links
        var links = ExtractLinks(type, requiredThemes, settings).ToArray();

        if (links.Length == 0)
        {
            var videos = animes
                .SelectMany(anime => anime.Themes ?? new Collection<AnimeTheme>())
                .SelectMany(theme => theme.Entries ?? new Collection<AnimeThemeEntry>())
                .SelectMany(entry => entry.Videos?.Nodes ?? new Collection<Video>())
                .ToList();
            if (videos.Count == 0)
            {
                _logger.LogInformation("[{Id}] {Type}: AnimeThemes has no themes for this anime yet", item.Id, type);
            }
            else if (videos.All(it => it.Audio is null))
            {
                // Every candidate was dropped by unusable API payloads (e.g. a missing audio
                // track). That is a data problem, not the configuration speaking: deleting the
                // existing themes now would lose them over an API glitch.
                _logger.LogWarning("[{Id}] {Type}: keeping existing theme files: all {Count} available theme video(s) were dropped by unusable API payloads", item.Id, type, videos.Count);
                return false;
            }
            else
            {
                _logger.LogInformation("[{Id}] {Type}: none of the {Count} available theme video(s) match the configured filters", item.Id, type, videos.Count);
            }
        }

        var wantedNames = links.Select(it => Path.GetFileName(it.Filepath)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool changesMade = false;
        bool downloadFailed = false;
        foreach (var (url, relativePath) in links)
        {
            // A file from an earlier run with another numbering is renamed into place instead of
            // being downloaded again.
            changesMade |= MigrateLegacyName(item, relativePath, wantedNames);

            // Download if needed
            var (changed, failed) = await Download(type, url, item, relativePath, settings, cancellationToken).ConfigureAwait(false);
            changesMade |= changed;
            downloadFailed |= failed;
        }

        // Clean up only after the downloads, and only when every wanted file made it to disk: a
        // failed download must never remove existing themes (like an older version whose
        // replacement just failed to download).
        if (downloadFailed)
        {
            _logger.LogWarning("[{Id}] {Type}: keeping existing theme files because a download failed this run", item.Id, type);
            return changesMade;
        }

        if (type == MediaType.Audio)
        {
            // We don't need this file because we're using the directory variant.
            changesMade |= RemoveFile(item, ThemeMusicFileName);
        }

        changesMade |= CleanDirectory(item, type, wantedNames);

        return changesMade;
    }

    private IEnumerable<FlattenedTheme> PickThemes(FetchType fetchType, IEnumerable<FlattenedTheme> themes, Guid itemId)
    {
        switch (fetchType)
        {
            case FetchType.None:
                return [];
            case FetchType.Single:
                return themes.Take(1);
            case FetchType.Random:

                // Pseudo-random but stable per item: a re-run keeps the same pick, so the fetch
                // type never churns downloads. The pool is exactly what "All" would fetch.
                return themes.OrderBy(it => StablePick(itemId, it.Entry.Id)).Take(1);
            case FetchType.All:
                return themes;
            default:
                throw new ArgumentOutOfRangeException(nameof(fetchType), fetchType, "Unknown fetch type");
        }
    }

    /// <summary>
    /// A stable pseudo-random value for a theme of an item, so a random fetch type picks the same
    /// theme on every run.
    /// </summary>
    /// <param name="itemId">The id of the item.</param>
    /// <param name="entryId">The id of the theme entry.</param>
    /// <returns>A deterministic hash.</returns>
    private static int StablePick(Guid itemId, int entryId)
    {
        unchecked
        {
            int hash = 17;
            foreach (var b in itemId.ToByteArray())
            {
                hash = (hash * 31) + b;
            }

            return (hash * 31) + entryId;
        }
    }

    private IEnumerable<(string Url, string Filepath)> ExtractLinks(MediaType type, IEnumerable<FlattenedTheme> themes, MediaTypeConfiguration settings)
    {
        bool isAudio = type == MediaType.Audio;

        // Number themes per type so openings run 0-01, 0-02 … before insert songs 1- … and
        // endings 2- …. Within a type they are ordered by season (year, then premiere season),
        // then sequence, then version, then file name. The numbers are unique within the pool,
        // so multi-season series never show doubles or a meaningless 0-00.
        var counters = new Dictionary<int, int>();
        var ordered = themes
            .OrderBy(it => ThemeRank(it.Theme.Type))
            .ThenBy(it => it.Year ?? int.MaxValue)

            // The enum values are in chronological order within a year; unknown seasons sort last.
            .ThenBy(it => it.Season is AnimeSeason season ? (int)season : int.MaxValue)
            .ThenBy(it => it.Theme.Sequence ?? int.MaxValue)
            .ThenBy(it => it.Entry.Version ?? 1)
            .ThenBy(it => it.Video.Filename, StringComparer.Ordinal);

        foreach (var theme in ordered)
        {
            var marker = settings.NormalizeLoudness ? "n" : string.Create(CultureInfo.InvariantCulture, $"{settings.Volume * 100:0}");
            var rank = ThemeRank(theme.Theme.Type);

            if (isAudio)
            {
                var audio = theme.Audio;
                var name = audio is null ? null : ThemeName(theme, audio.Filename);
                if (audio is null || string.IsNullOrEmpty(name))
                {
                    _logger.LogWarning("Skipping theme {Theme}: API response contained no usable theme name", theme.Theme.Id);
                    continue;
                }

                // The -other suffix keeps Sonarr/Radarr from treating theme media as episodes or
                // movies: their disk scans skip files named like extras. Jellyfin classifies theme
                // media by folder, so the suffix does not affect it.
                yield return (audio.Link, CombineRelative(ThemeMusicDirectory, $"{NextOrder(counters, rank)}_{name}__{marker}__{audio.Size ?? 0}-other.mp3"));
            }
            else
            {
                var name = ThemeName(theme, theme.Video.Filename);
                if (string.IsNullOrEmpty(name))
                {
                    _logger.LogWarning("Skipping theme {Theme}: API response contained no usable theme name", theme.Theme.Id);
                    continue;
                }

                yield return (theme.Video.Link, CombineRelative(ThemeVideoDirectory, $"{NextOrder(counters, rank)}_{name}__{marker}__{theme.Video.Size ?? 0}-other.webm"));
            }
        }
    }

    /// <summary>
    /// Builds the next order prefix of a theme type: 0-01, 0-02 … Jellyfin orders theme media by
    /// file name.
    /// </summary>
    /// <param name="counters">Number of themes named per type so far.</param>
    /// <param name="rank">The theme type rank.</param>
    /// <returns>A prefix like <c>0-01</c>.</returns>
    private static string NextOrder(Dictionary<int, int> counters, int rank)
    {
        counters.TryGetValue(rank, out var seen);
        counters[rank] = seen + 1;
        return string.Create(CultureInfo.InvariantCulture, $"{rank}-{seen + 1:00}");
    }

    /// <summary>
    /// Rank of a theme type in playback order: openings, then insert songs, then endings.
    /// </summary>
    /// <param name="type">The theme type.</param>
    /// <returns>The rank.</returns>
    private static int ThemeRank(ThemeType? type) => type switch
    {
        ThemeType.OP => 0,
        ThemeType.IN => 1,
        ThemeType.ED => 2,
        _ => 1,
    };

    /// <summary>
    /// The name component of a theme file: the song title when the API provides one, so theme
    /// media is recognizable, and the source file name otherwise.
    /// </summary>
    /// <param name="theme">The theme to name.</param>
    /// <param name="fallbackFilename">The source file name to fall back to.</param>
    /// <returns>A file name-safe name component.</returns>
    private static string ThemeName(FlattenedTheme theme, string fallbackFilename)
    {
        var song = theme.Theme.Song?.Title?.Romaji;
        return string.IsNullOrWhiteSpace(song) ? Path.GetFileName(fallbackFilename) : SanitizeFileName(song);
    }

    /// <summary>
    /// Strips characters a file name cannot carry and trims trailing dots, so a song title is
    /// safe to use as a name component on every supported file system.
    /// </summary>
    /// <param name="name">The raw name.</param>
    /// <returns>The sanitized name.</returns>
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
    }

    /// <summary>
    /// Combines a root path with a relative path. The relative part must not be rooted,
    /// so untrusted file names cannot escape the intended directory.
    /// </summary>
    /// <param name="root">Root path.</param>
    /// <param name="relative">Relative path below <paramref name="root"/>.</param>
    /// <returns>The combined path.</returns>
    private static string CombineRelative(string root, string relative)
    {
        if (Path.IsPathRooted(relative))
        {
            throw new ArgumentException("Path must be relative.", nameof(relative));
        }

        return root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar + relative;
    }

    /// <summary>
    /// Enumerates the files of a directory without ever throwing: a folder that is missing,
    /// vanishes mid-run or cannot be read must not abort the whole run. Enumeration is
    /// materialized eagerly so I/O errors surface inside the guard.
    /// </summary>
    /// <param name="item">The item the directory belongs to (for logging).</param>
    /// <param name="directory">The directory to enumerate.</param>
    /// <returns>The file paths in the directory, or an empty list when it cannot be read.</returns>
    private List<string> EnumerateFilesSafe(BaseItem item, string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return [.. Directory.EnumerateFiles(directory)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "[{Id}] Could not read directory {Directory}", item.Id, directory);
            return [];
        }
    }

    /// <summary>
    /// Removes theme files created by this plugin that are no longer wanted. Files not matching
    /// the plugin's naming scheme are left alone.
    /// </summary>
    /// <param name="series">The item the themes belong to.</param>
    /// <param name="mediaType">The media type of the themes.</param>
    /// <param name="allowedNames">The file names of the wanted themes.</param>
    /// <returns>Whether any file was removed.</returns>
    private bool CleanDirectory(BaseItem series, MediaType mediaType, IEnumerable<string> allowedNames)
    {
        var directory = mediaType == MediaType.Audio ? ThemeMusicDirectory : ThemeVideoDirectory;

        var path = CombineRelative(series.ContainingFolderPath, directory);

        var allowedNamesSet = allowedNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool removedAny = false;

        foreach (var filepath in EnumerateFilesSafe(series, path))
        {
            var name = Path.GetFileName(filepath);
            if (allowedNamesSet.Contains(name) || !PluginThemeFilePattern.IsMatch(name))
            {
                continue;
            }

            if (TryDeleteFile(filepath))
            {
                _logger.LogInformation("[{Id}] Removing obsolete theme: {Theme}", series.Id, filepath);
                removedAny = true;
            }
        }

        return removedAny;
    }

    private bool RemoveFile(BaseItem series, string filename)
    {
        var path = CombineRelative(series.ContainingFolderPath, filename);
        if (TryDeleteFile(path))
        {
            _logger.LogInformation("[{Id}] Removing obsolete theme: {Path}", series.Id, path);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Renames a theme file that carries another version of this theme's ordering prefix (or none)
    /// into place, so renumbering and upgrading never re-download unchanged files. Themes are
    /// identified by their processing marker and upstream size, so only the same theme's file is
    /// ever renamed, and a name derivation change migrates just as cheaply.
    /// </summary>
    /// <param name="item">The item the theme belongs to.</param>
    /// <param name="relativePath">The wanted file path, relative to the item folder.</param>
    /// <param name="wantedNames">The file names wanted by this run; never renamed away.</param>
    /// <returns>Whether an existing file was renamed into place.</returns>
    private bool MigrateLegacyName(BaseItem item, string relativePath, IReadOnlySet<string> wantedNames)
    {
        var path = CombineRelative(item.ContainingFolderPath, relativePath);
        if (File.Exists(path))
        {
            return false;
        }

        var name = Path.GetFileName(path);
        var identity = ThemeIdentityPattern.Match(name).Groups["identity"].Value;
        if (identity.Length == 0)
        {
            return false;
        }

        var directory = Path.GetDirectoryName(path)!;
        foreach (var candidate in EnumerateFilesSafe(item, directory))
        {
            var candidateName = Path.GetFileName(candidate);
            if (wantedNames.Contains(candidateName))
            {
                continue;
            }

            var candidateIdentity = ThemeIdentityPattern.Match(candidateName).Groups["identity"].Value;
            if (!string.Equals(candidateIdentity, identity, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                File.Move(candidate, path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(e, "Could not rename {Path}", candidate);
                return false;
            }

            _logger.LogInformation("[{Id}] Ordering theme file name: {From} -> {To}", item.Id, candidateName, name);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Deletes a file without throwing, so a single locked or unwritable file cannot abort a run.
    /// </summary>
    /// <param name="path">Path of the file to delete.</param>
    /// <returns>Whether the file was deleted.</returns>
    private bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not delete {Path}", path);
            return false;
        }
    }

    private async ValueTask<(bool Changed, bool Failed)> Download(MediaType type, string url, BaseItem item, string relativePath, MediaTypeConfiguration settings, CancellationToken cancellationToken = default)
    {
        var path = CombineRelative(item.ContainingFolderPath, relativePath);
        if (File.Exists(path))
        {
            // Nothing to do
            return (false, false);
        }

        string? tempFile = null;
        string? tempOutput = null;

        try
        {
            tempFile = Path.GetTempFileName();

            // ffmpeg writes to a temporary name next to the destination and the result is only
            // moved into place on success, so a crash or failure can never leave a corrupt theme
            // behind.
            var extension = Path.GetExtension(path);
            tempOutput = path[..^extension.Length] + ".tmp" + extension;

            // Make sure directory exists
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            {
                _logger.LogInformation("[{Id}] Downloading {Url} to {Path}", item.Id, url, path);

                // Pace the network part: parallel workers queue here so the CDN sees at most
                // one request at a time, with a small gap between them.
                await DownloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                    using var downloadStream = await _client.GetStreamAsync(url, cancellationToken).ConfigureAwait(false);
                    using var fileStream = File.OpenWrite(tempFile);

                    // Download file
                    await downloadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    DownloadGate.Release();
                }
            }

            // Convert OGG
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,

                    // Must consume both or ffmpeg may hang due to deadlocks.
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    FileName = _mediaEncoder.EncoderPath,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    ErrorDialog = false,

                    // -y: a leftover temp file from a crashed run must be overwritten without
                    // asking; stdin is not redirected, so the prompt would fail or hang.
                    ArgumentList = { "-y", "-i", tempFile }
                },
                EnableRaisingEvents = true
            };

            // Update arguments
            var arguments = process.StartInfo.ArgumentList;
            if (type == MediaType.Video)
            {
                // Copy video stream
                arguments.Add("-c:v");
                arguments.Add("copy");
            }

            if (!settings.NormalizeLoudness && settings.Volume < 0.01 && type == MediaType.Video)
            {
                // Mute videos when volume is low enough
                arguments.Add("-an");
            }
            else if (settings.NormalizeLoudness)
            {
                // Normalize perceived loudness so themes sit at a consistent level next to
                // dialogue no matter how loud the source master is.
                arguments.Add("-filter:a");
                arguments.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
            }
            else
            {
                arguments.Add("-filter:a");
                arguments.Add(string.Create(CultureInfo.InvariantCulture, $"volume={settings.Volume:0.00}"));
            }

            arguments.Add(tempOutput);

            process.Start();

            // Must consume both or ffmpeg may hang due to deadlocks.
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            await outputTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                var commandInfo = $"Command line: {process.StartInfo.FileName} {string.Join(" ", arguments)}";
                throw new ConversionException(process.ExitCode, commandInfo + "\n" + error);
            }

            File.Move(tempOutput, path, true);
            _logger.LogInformation("[{Id}] {Type}: theme downloaded successfully", item.Id, type);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Timeouts surface as TaskCanceledException too, but only real user cancellation
            // propagates; everything else is a per-file failure.
            _logger.LogError(e, "[{Id}] Download failed for {Path}", item.Id, path);
            return (false, true);
        }
        finally
        {
            if (tempFile is not null)
            {
                TryDeleteFile(tempFile);
            }

            if (tempOutput is not null)
            {
                TryDeleteFile(tempOutput);
            }
        }

        return (true, false);
    }

    /// <summary>
    /// Reads the external ids of an item for every site the lookup understands.
    /// </summary>
    /// <param name="item">The item to read.</param>
    /// <returns>The external ids found on the item.</returns>
    private static List<(string Site, int Id)> GetExternalIds(BaseItem item)
    {
        var result = new List<(string Site, int Id)>();
        foreach (var (site, keys) in KnownSites)
        {
            foreach (var key in keys)
            {
                if (item.TryGetProviderId(key, out var idAsString)
                    && int.TryParse(idAsString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
                {
                    result.Add((site, parsedId));
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Gets themes roughly sorted by relevance and filtered as needed.
    /// </summary>
    /// <param name="animes">The anime in question, including the other seasons of their series.</param>
    /// <param name="settings">The configuration that sets the rules.</param>
    /// <returns>A filtered and sorted and flattened enumerable of themes.</returns>
    private IEnumerable<FlattenedTheme> GetBestThemes(IReadOnlyList<Anime> animes, MediaTypeConfiguration settings)
    {
        return animes.SelectMany(anime => (anime.Themes ?? new Collection<AnimeTheme>()).SelectMany(theme => (theme.Entries ?? new Collection<AnimeThemeEntry>()).SelectMany(entry => (entry.Videos?.Nodes ?? new Collection<Video>()).Select(video => Wrap(anime, theme, entry, video)))))
            .Where(it =>
            {
                if (it.Audio is not null)
                {
                    return true;
                }

                _logger.LogWarning("Skipping theme {Theme}: API response contained no audio track", it.Theme.Id);
                return false;
            })
            .OrderBy(Rate)

            // Resolution and popularity break score ties: the sharper and more loved encode
            // wins when the penalties are equal.
            .ThenByDescending(it => it.Video.Resolution ?? 0)
            .ThenByDescending(it => it.Entry.FavoritesCount)
            .Where(it => !settings.IgnoreOverlapping || it.Video.Overlap is null or OverlapType.None)
            .Where(it => !settings.IgnoreThemesWithCredits || it.Video.Creditless)
            .Where(it => !settings.IgnoreEDs || it.Theme.Type != ThemeType.ED)
            .Where(it => !settings.IgnoreOPs || it.Theme.Type != ThemeType.OP);
    }

    private FlattenedTheme Wrap(Anime anime, AnimeTheme theme, AnimeThemeEntry entry, Video video)
    {
        return new FlattenedTheme(theme, entry, video, video.Audio, anime.Year, anime.Season);
    }

    private double Rate(FlattenedTheme theme)
    {
        double score = 0;

        if (theme.Entry.Nsfw)
        {
            score += 10;
        }

        if (theme.Entry.Spoiler)
        {
            // Huge penalty for spoilers
            score += 50;
        }

        // Big penalties for overlap
        switch (theme.Video.Overlap)
        {
            case OverlapType.Over:
                score += 20;
                break;
            case OverlapType.Transition:
                score += 15;
                break;
        }

        // Small penalties for source
        switch (theme.Video.Source)
        {
            case VideoSource.LD:
            case VideoSource.VHS:
                score += 10;
                break;
            case VideoSource.WEB:
            case VideoSource.RAW:
                score += 5;
                break;
        }

        // Medium penalty for credits
        if (!theme.Video.Creditless)
        {
            score += 10;
        }

        // Prefer clean encodes: censored, subtitled and lyric-video variants are the worse
        // pick at otherwise equal quality.
        if (!theme.Video.Uncen)
        {
            score += 8;
        }

        if (theme.Video.Subbed)
        {
            score += 6;
        }

        if (theme.Video.Lyrics)
        {
            score += 6;
        }

        // Small penalty per later version of a theme: they are additional cuts, not improved
        // replacements, so the original wins whenever quality is otherwise equal.
        score += Math.Max(0, (theme.Entry.Version ?? 1) - 1);

        return score;
    }

    /// <summary>
    /// Dispose.
    /// </summary>
    /// <param name="disposing">Whether we're disposing.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _api.Dispose();
            _client.Dispose();
        }
    }

    /// <summary>
    /// Dispose.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
