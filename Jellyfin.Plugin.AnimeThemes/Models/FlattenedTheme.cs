namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// A theme flattened across the response hierarchy for selection.
/// </summary>
/// <param name="Theme">The theme.</param>
/// <param name="Entry">The entry (version) of the theme.</param>
/// <param name="Video">The video of the entry.</param>
/// <param name="Audio">The audio of the video, if present in the payload.</param>
/// <param name="Year">The premiere year of the theme's anime.</param>
/// <param name="Season">The premiere season of the theme's anime.</param>
internal sealed record FlattenedTheme(AnimeTheme Theme, AnimeThemeEntry Entry, Video Video, Audio? Audio, int? Year, AnimeSeason? Season);
