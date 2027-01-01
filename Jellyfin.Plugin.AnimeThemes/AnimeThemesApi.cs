using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeThemes.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Represents the AnimeThemes GraphQL API.
/// </summary>
/// <remarks>
/// See <see href="https://api-docs.animethemes.moe"/>. The API is limited to 90 requests per minute;
/// themes are therefore resolved in batched queries.
/// </remarks>
public sealed class AnimeThemesApi : IDisposable
{
    /// <summary>
    /// Number of external ids resolved per request. Every match also pulls in the full theme tree of
    /// its series (the seasons of the show), so this is kept well below the API's query complexity
    /// limit while staying small enough that a run stays under the 90 requests/minute budget.
    /// </summary>
    private const int QueryBatchSize = 25;

    /// <summary>
    /// Number of candidates a title search may return before the title rules gate them.
    /// </summary>
    private const int SearchResultCount = 10;

    /// <summary>
    /// Base of the AnimeThemes website, used to resolve the site-relative links announcements
    /// carry.
    /// </summary>
    private const string SiteBaseUrl = "https://animethemes.moe/";

    /// <summary>
    /// Largest premiere-year gap between a show and one of its seasons. Remakes of a show share
    /// its title but premiere many years later; no season of one show stands this far apart.
    /// </summary>
    private const int MaxSeasonYearGap = 10;

    private const string FilterAnimeByExternalSiteQuery = """
        query ($site: ResourceSite!, $ids: [Int!]!) {
            filterAnimeByExternalSite(site: $site, id: $ids) {
                ...AnimeDetails
                series {
                    nodes {
                        anime {
                            nodes {
                                ...AnimeDetails
                            }
                        }
                    }
                }
            }
        }
        """;

    private const string SearchAnimeQuery = """
        query ($search: String!, $first: Int!) {
            results: search(search: $search, first: $first) {
                anime {
                    data {
                        ...AnimeDetails
                        series {
                            nodes {
                                anime {
                                    nodes {
                                        ...AnimeDetails
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        """;

    private const string AnnouncementsQuery = """
        query {
            currentAnnouncements {
                content
            }
        }
        """;

    private const string AnimeDetailsFragment = """
        fragment AnimeDetails on Anime {
            id
            slug
            year
            season
            format
            title {
                romaji
            }
            synonyms {
                text
            }
            resourcesV2 {
                site
                externalId
            }
            themes {
                id
                type
                sequence
                slug
                song {
                    title {
                        romaji
                    }
                }
                group {
                    name
                }
                entries {
                    id
                    version
                    episodes
                    nsfw
                    spoiler
                    favoritesCount
                    videos {
                        nodes {
                            id
                            basename
                            filename
                            size
                            source
                            overlap
                            nc
                            resolution
                            uncen
                            subbed
                            lyrics
                            link
                            audio {
                                id
                                path
                                filename
                                mimetype
                                size
                                link
                            }
                        }
                    }
                }
            }
        }
        """;

    private readonly HttpClient _client;
    private readonly AnimeRelations _relations;
    private readonly ILogger<AnimeThemesDownloader> _logger;

    /// <summary>
    /// Season markers found in anime titles ("2nd Season", "Season 3", "Part 2", "II", "The Final").
    /// </summary>
    private static readonly Regex SeasonMarkerPattern = new(
        @"\s+\d+(?:st|nd|rd|th)\s+Season\b"
        + @"|\s+Season\s+\d+\b"
        + @"|\s+(?:Part|Cour)\s+\d+\b"
        + @"|\s+(?:The\s+)?Final(?:\s+Season)?\b"
        + @"|\s+(?:X|IX|VI{0,3}|IV|V|I{1,3})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WhitespacePattern = new(@"\s{2,}", RegexOptions.Compiled);

    /// <summary>
    /// HTML markup in announcement content, stripped before logging.
    /// </summary>
    private static readonly Regex PlainTextPattern = new(@"<[^>]+>", RegexOptions.Compiled);

    /// <summary>
    /// The first link in announcement content, capturing its target and inner markup.
    /// </summary>
    private static readonly Regex AnchorPattern = new("<a\\b[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// Image descriptions in announcement content, used when the markup carries no visible text.
    /// </summary>
    private static readonly Regex AltPattern = new("alt=\"([^\"]*)\"", RegexOptions.Compiled);

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApi"/> class.
    /// </summary>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="relations">Season relations used to prune franchise siblings.</param>
    /// <param name="logger">Logger.</param>
    public AnimeThemesApi(IHttpClientFactory clientFactory, AnimeRelations relations, ILogger<AnimeThemesDownloader> logger)
    {
        _logger = logger;
        _relations = relations;
        _client = clientFactory.CreateClient("AnimeThemes");
    }

    /// <summary>
    /// Finds anime with all their themes by their external ids (AniDB, AniList or MAL). Each
    /// result also contains the other anime of the same AnimeThemes series (the seasons of the
    /// show).
    /// </summary>
    /// <param name="ids">External ids to look up, tagged with their site.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A dictionary with an entry for each passed <paramref name="ids"/>.</returns>
    public async ValueTask<Dictionary<(string Site, int Id), Anime[]>> FindByExternalIds(IReadOnlyCollection<(string Site, int Id)> ids, CancellationToken cancellationToken = default)
    {
        var idList = ids.Distinct().ToArray();

        _logger.LogInformation("Looking up {Count} shows in the AnimeThemes db...", idList.Length);

        var found = new List<Anime>();
        foreach (var siteGroup in idList.GroupBy(it => it.Site))
        {
            foreach (var batch in siteGroup.Select(it => it.Id).ToArray().Chunk(QueryBatchSize))
            {
                var response = await QueryBatchAsync(siteGroup.Key, batch, cancellationToken).ConfigureAwait(false);

                if (response?.Errors is { Count: > 0 })
                {
                    _logger.LogError("AnimeThemes API returned errors: {Errors}", string.Join("; ", response.Errors.Select(it => it.Message)));
                }

                found.AddRange(response?.Data?.Anime ?? []);
            }
        }

        // Index the matches by every requested id they were found through, so a match found via
        // its AniList id answers the request for that id and nothing else.
        var requested = idList.ToDictionary(it => (it.Site.ToUpperInvariant(), it.Id), it => it);
        var byId = new Dictionary<(string Site, int Id), List<Anime>>();
        foreach (var anime in found)
        {
            foreach (var resource in anime.Resources ?? [])
            {
                if (resource.ExternalId is not int externalId || string.IsNullOrEmpty(resource.Site))
                {
                    continue;
                }

                if (!requested.TryGetValue((resource.Site.ToUpperInvariant(), externalId), out var key))
                {
                    continue;
                }

                if (!byId.TryGetValue(key, out var list))
                {
                    list = [];
                    byId[key] = list;
                }

                list.Add(anime);
            }
        }

        // Every requested id maps to its matches plus the seasons of their series.
        var result = new Dictionary<(string Site, int Id), Anime[]>(idList.Length);
        foreach (var id in idList)
        {
            result[id] = await ExpandSeasonsAsync(byId.GetValueOrDefault(id) ?? [], cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Of a total of {TotalCount} shows, we were able to find entries for {FinalCount} shows", idList.Length, result.Values.Count(it => it.Length > 0));

        return result;
    }

    /// <summary>
    /// Finds anime by title when an item carries no supported provider id. Candidates are gated
    /// by the same title rules used for season matching and, when known, by the premiere-year
    /// window, so remakes and similarly named shows do not match.
    /// </summary>
    /// <param name="name">The item name to search for.</param>
    /// <param name="year">The premiere year of the item, if known.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The matching anime, including the seasons of their series.</returns>
    public async ValueTask<Anime[]> FindByTitle(string name, int? year, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Searching the AnimeThemes db by title for \"{Name}\"...", name);

        var payload = new { query = SearchAnimeQuery + "\n\n" + AnimeDetailsFragment, variables = new { search = name, first = SearchResultCount } };

        try
        {
            using var result = await _client.PostAsJsonAsync("/", payload, cancellationToken).ConfigureAwait(false);
            result.EnsureSuccessStatusCode();

            using var document = await JsonDocument.ParseAsync(await result.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            var candidates = JsonSerializer.Deserialize<Collection<Anime>>(document.RootElement.GetProperty("data").GetProperty("results").GetProperty("anime").GetProperty("data")) ?? [];

            var matches = candidates
                .Where(anime => TitleMatches(name, anime))
                .Where(anime => year is not int y || anime.Year is not int ay || Math.Abs(ay - y) <= MaxSeasonYearGap)
                .ToList();

            var expanded = new Dictionary<int, Anime>();
            foreach (var match in matches)
            {
                foreach (var anime in await ExpandSeasonsAsync([match], cancellationToken).ConfigureAwait(false))
                {
                    expanded.TryAdd(anime.Id, anime);
                }
            }

            _logger.LogInformation("Title search for \"{Name}\" matched {Count} anime", name, expanded.Count);
            return [.. expanded.Values];
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A title lookup failure must not abort the run; the affected item is simply skipped.
            _logger.LogError(e, "Could not search the AnimeThemes db by title for \"{Name}\"", name);
            return [];
        }
    }

    /// <summary>
    /// Reads the announcements the AnimeThemes API publishes, e.g. planned maintenance.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The announcement texts; empty when there are none.</returns>
    public async ValueTask<IReadOnlyList<string>> GetAnnouncementsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var result = await _client.PostAsJsonAsync("/", new { query = AnnouncementsQuery }, cancellationToken).ConfigureAwait(false);
            result.EnsureSuccessStatusCode();

            using var document = await JsonDocument.ParseAsync(await result.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return document.RootElement.GetProperty("data").GetProperty("currentAnnouncements").EnumerateArray()
                .Select(it => ToPlainText(it.GetProperty("content").GetString()))
                .Where(it => !string.IsNullOrWhiteSpace(it))
                .Select(it => it!)
                .ToList();
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Announcements are informational only and never worth failing a run over.
            _logger.LogWarning(e, "Could not read AnimeThemes API announcements");
            return [];
        }
    }

    /// <summary>
    /// Turns an announcement's HTML into a single log-friendly line: the link title and its
    /// resolved URL, since announcement links are site-relative.
    /// </summary>
    /// <param name="content">The announcement content.</param>
    /// <returns>The plain text, or null when there is nothing to log.</returns>
    private static string? ToPlainText(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var anchor = AnchorPattern.Match(content);
        var title = anchor.Success
            ? StripMarkup(anchor.Groups[2].Value)
            : StripMarkup(content);
        if (title.Length == 0 && anchor.Success)
        {
            title = string.Join(" ", AltPattern.Matches(anchor.Groups[2].Value).Select(it => it.Groups[1].Value).Where(it => !string.IsNullOrWhiteSpace(it)));
        }

        if (!anchor.Success)
        {
            return title.Length > 0 ? title : null;
        }

        var url = Uri.TryCreate(new Uri(SiteBaseUrl), anchor.Groups[1].Value, out var resolved)
            ? resolved.ToString()
            : anchor.Groups[1].Value;
        return title.Length > 0 ? $"{title} ({url})" : url;
    }

    /// <summary>
    /// Reduces HTML markup to its visible text on a single line.
    /// </summary>
    /// <param name="markup">The markup to strip.</param>
    /// <returns>The visible text.</returns>
    private static string StripMarkup(string markup)
    {
        return WhitespacePattern.Replace(PlainTextPattern.Replace(markup, string.Empty), " ").Trim();
    }

    /// <summary>
    /// Expands a set of matches with the seasons of their series.
    /// </summary>
    /// <param name="roots">The matched anime.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The matches and their seasons, de-duplicated.</returns>
    private async ValueTask<Anime[]> ExpandSeasonsAsync(IReadOnlyList<Anime> roots, CancellationToken cancellationToken)
    {
        var expanded = new Dictionary<int, Anime>();
        foreach (var root in roots)
        {
            // Series groups are franchise-wide: the title/format/year filter keeps same-show
            // candidates and AniList relations then separate seasons from the rest.
            var candidates = ExpandWithSeries(root).ToList();
            var seasons = await _relations.PruneToSeasonsAsync(root, candidates, cancellationToken).ConfigureAwait(false);

            foreach (var anime in seasons)
            {
                expanded.TryAdd(anime.Id, anime);
            }
        }

        return [.. expanded.Values];
    }

    /// <summary>
    /// Yields the anime itself plus the other anime of its series that are seasons of the same
    /// show. A series groups a whole franchise (spin-offs, movies, remakes), so siblings are
    /// filtered down to same-format entries whose title matches after season markers are stripped
    /// (or that extend the root title) and whose premiere year is close to the root's.
    /// </summary>
    /// <param name="anime">The matched anime.</param>
    /// <returns>The anime and its seasons.</returns>
    private static IEnumerable<Anime> ExpandWithSeries(Anime anime)
    {
        yield return anime;

        foreach (var series in anime.Series?.Nodes ?? [])
        {
            foreach (var sibling in (series.Anime?.Nodes ?? []).Where(sibling => IsSameShow(anime, sibling)))
            {
                yield return sibling;
            }
        }
    }

    /// <summary>
    /// Tells seasons of a show apart from franchise spin-offs and remakes.
    /// </summary>
    /// <param name="root">The matched anime.</param>
    /// <param name="sibling">A candidate from the same series.</param>
    /// <returns>Whether the candidate is a season of the root's show.</returns>
    private static bool IsSameShow(Anime root, Anime sibling)
    {
        if (sibling.Id == root.Id)
        {
            return true;
        }

        // Movies, OVAs, specials and shorts are spin-off material, not seasons.
        if (string.IsNullOrEmpty(root.Format)
            || !string.Equals(sibling.Format, root.Format, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TitlesMatchAny(root, sibling))
        {
            return false;
        }

        // Remakes carry the same title but premiere many years later (Fruits Basket 2001 vs
        // 2019); seasons of one show never stand that far apart.
        return root.Year is not int ry
            || sibling.Year is not int sy
            || Math.Abs(sy - ry) <= MaxSeasonYearGap;
    }

    /// <summary>
    /// Whether any name of the root matches any name of the sibling under the title rules.
    /// Alternate titles count, so a synonym can bridge a localized or abbreviated name.
    /// </summary>
    /// <param name="root">The matched anime.</param>
    /// <param name="sibling">A candidate from the same series.</param>
    /// <returns>Whether any name pair matches.</returns>
    private static bool TitlesMatchAny(Anime root, Anime sibling)
    {
        return NamesOf(root).Any(rootName => NamesOf(sibling).Any(siblingName => TitlesMatch(rootName, siblingName)));
    }

    /// <summary>
    /// Whether an anime goes by the given name under the title rules.
    /// </summary>
    /// <param name="name">The name to match.</param>
    /// <param name="anime">The anime to check.</param>
    /// <returns>Whether any name of the anime matches.</returns>
    private static bool TitleMatches(string name, Anime anime)
    {
        return NamesOf(anime).Any(candidate => TitlesMatch(name, candidate));
    }

    /// <summary>
    /// The names an anime goes by: its romaji title plus its synonyms.
    /// </summary>
    /// <param name="anime">The anime to read.</param>
    /// <returns>The non-empty names.</returns>
    private static IEnumerable<string> NamesOf(Anime anime)
    {
        if (!string.IsNullOrWhiteSpace(anime.Title?.Romaji))
        {
            yield return anime.Title.Romaji;
        }

        foreach (var synonym in anime.Synonyms ?? [])
        {
            if (!string.IsNullOrWhiteSpace(synonym.Text))
            {
                yield return synonym.Text;
            }
        }
    }

    /// <summary>
    /// Whether two titles belong to the same show: equal once season markers are stripped, or one
    /// extends the other at a word boundary (e.g. a subtitle sequel).
    /// </summary>
    /// <param name="root">The root title.</param>
    /// <param name="sibling">The candidate title.</param>
    /// <returns>Whether the titles refer to the same show.</returns>
    private static bool TitlesMatch(string? root, string? sibling)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(sibling))
        {
            return false;
        }

        if (string.Equals(NormalizeTitle(root), NormalizeTitle(sibling), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var shorter = root.Length <= sibling.Length ? root : sibling;
        var longer = root.Length <= sibling.Length ? sibling : root;
        return longer.Length > shorter.Length
            && longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase)
            && !char.IsLetterOrDigit(longer[shorter.Length]);
    }

    /// <summary>
    /// Strips season markers ("2nd Season", "Part 2", "II", "The Final", …) from a title.
    /// </summary>
    /// <param name="title">The title to normalize.</param>
    /// <returns>The title without season markers.</returns>
    private static string NormalizeTitle(string title)
    {
        var normalized = SeasonMarkerPattern.Replace(title, string.Empty);
        normalized = WhitespacePattern.Replace(normalized, " ");
        return normalized.Trim().TrimEnd(':', '-', '–', '—').Trim();
    }

    private async ValueTask<AnimeResponse?> QueryBatchAsync(string site, int[] ids, CancellationToken cancellationToken)
    {
        var payload = new { query = FilterAnimeByExternalSiteQuery + "\n\n" + AnimeDetailsFragment, variables = new { site, ids } };

        try
        {
            _logger.LogInformation("Querying the AnimeThemes GraphQL API for {Count} ids on {Site}", ids.Length, site);
            var result = await _client.PostAsJsonAsync("/", payload, cancellationToken).ConfigureAwait(false);
            result.EnsureSuccessStatusCode();

            return await result.Content.ReadFromJsonAsync<AnimeResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A lookup failure must not abort the whole run; the affected items are simply
            // skipped and picked up again on the next run. Timeouts surface as
            // TaskCanceledException too, but only real user cancellation propagates.
            _logger.LogError(e, "AnimeThemes API lookup failed");
            return null;
        }
    }

    /// <summary>
    /// Disposes of the client.
    /// </summary>
    /// <param name="disposing">Whether the object is currently being disposed.</param>
    private void Dispose(bool disposing)
    {
        if (disposing)
        {
            _client.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
    }
}
