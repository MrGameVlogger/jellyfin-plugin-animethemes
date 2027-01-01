using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// A collection of related anime (e.g. the seasons of a show). Subset of the <c>Series</c> GraphQL type.
/// </summary>
/// <param name="Anime">The anime belonging to this series.</param>
public record AnimeSeries(
    [property: JsonPropertyName("anime")] AnimeConnection Anime);
