using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// The song a theme is cut from. Subset of the <c>Song</c> GraphQL type.
/// </summary>
/// <param name="Title">The title of the song.</param>
public record Song(
    [property: JsonPropertyName("title")] AnimeTitle? Title);
