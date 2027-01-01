using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AnimeThemes.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        // set default options here
        DegreeOfParallelism = 1;
        IncludeLibraries = "^.*$";
        ExcludeLibraries = string.Empty;
        MatchByTitle = false;

        AudioSettings = new MediaTypeConfiguration()
        {
            FetchType = FetchType.Single,
            IgnoreOverlapping = true,
            IgnoreThemesWithCredits = false,
            IgnoreOPs = false,
            IgnoreEDs = false,
            Volume = 0.5,
        };

        VideoSettings = new MediaTypeConfiguration()
        {
            FetchType = FetchType.None,
            IgnoreOverlapping = true,
            IgnoreThemesWithCredits = true,
            IgnoreOPs = false,
            IgnoreEDs = false,
            Volume = 0.0,
        };

        MovieSettings = new CollectionTypeConfiguration();
    }

    /// <summary>
    /// Gets or sets how many themes are downloaded in parallel.
    /// </summary>
    public int DegreeOfParallelism { get; set; }

    /// <summary>
    /// Gets or sets a regex for libraries to consider.
    /// </summary>
    public string IncludeLibraries { get; set; }

    /// <summary>
    /// Gets or sets a regex for libraries to exclude from consideration.
    /// </summary>
    public string ExcludeLibraries { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether items without a supported provider id may be
    /// matched by title. Title matching can mis-attribute remakes and similarly named shows.
    /// </summary>
    public bool MatchByTitle { get; set; }

    /// <summary>
    /// Gets or sets the audio settings.
    /// </summary>
    public MediaTypeConfiguration AudioSettings { get; set; }

    /// <summary>
    /// Gets or sets the video settings.
    /// </summary>
    public MediaTypeConfiguration VideoSettings { get; set; }

    /// <summary>
    /// Gets or sets the download settings for the movie type.
    /// </summary>
    public CollectionTypeConfiguration MovieSettings { get; set; }
}
