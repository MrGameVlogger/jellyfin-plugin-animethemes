using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// The season an anime premiered in. Maps the <c>AnimeSeason</c> GraphQL enum.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnimeSeason
{
    /// <summary>
    /// Winter season.
    /// </summary>
    WINTER,

    /// <summary>
    /// Spring season.
    /// </summary>
    SPRING,

    /// <summary>
    /// Summer season.
    /// </summary>
    SUMMER,

    /// <summary>
    /// Fall season.
    /// </summary>
    FALL
}
