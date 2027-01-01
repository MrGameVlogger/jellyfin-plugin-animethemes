using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// Represents an anime theme. Subset of the <c>Theme</c> GraphQL type.
/// </summary>
/// <param name="Id">The primary key of the resource.</param>
/// <param name="Type">The type of the sequence [OP, ED, IN].</param>
/// <param name="Sequence">The numeric ordering of the theme.</param>
/// <param name="Group">Used to distinguish sequence belongs to dubs, rebroadcasts, etc.</param>
/// <param name="Slug">The URL slug &amp; route key of the resource.</param>
/// <param name="Song">The song this theme is cut from.</param>
/// <param name="Entries">Entries of the theme.</param>
public record AnimeTheme(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("type")] ThemeType? Type,
    [property: JsonPropertyName("sequence")]
    int? Sequence,
    [property: JsonPropertyName("group")] ThemeGroup? Group,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("song")] Song? Song,
    [property: JsonPropertyName("entries")]
    Collection<AnimeThemeEntry> Entries);
