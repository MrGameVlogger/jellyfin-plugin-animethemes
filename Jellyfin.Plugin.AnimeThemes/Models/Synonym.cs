using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// An alternate title of an anime. Subset of the <c>Synonym</c> GraphQL type.
/// </summary>
/// <param name="Text">The synonym text.</param>
public record Synonym(
    [property: JsonPropertyName("text")] string? Text);
