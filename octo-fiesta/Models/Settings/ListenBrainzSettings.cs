namespace octo_fiesta.Models.Settings;

/// <summary>
/// Playlists ListenBrainz makes for a listener (Weekly Exploration, Weekly Jams, Daily Jams)
/// and the listener's fresh releases, shown to the matching Subsonic user as read-only playlists.
/// Bound from the "ListenBrainz" section (environment variables ListenBrainz__*).
/// </summary>
public class ListenBrainzSettings
{
    /// <summary>Key of the playlist ListenBrainz builds every Monday from tracks new to the listener.</summary>
    public const string WeeklyExploration = "weekly-exploration";

    /// <summary>Key of the weekly playlist of tracks the listener already likes.</summary>
    public const string WeeklyJams = "weekly-jams";

    /// <summary>Key of the daily playlist of tracks the listener already likes.</summary>
    public const string DailyJams = "daily-jams";

    /// <summary>Key of the playlist of recent releases by artists the listener plays.</summary>
    public const string FreshReleases = "fresh-releases";

    /// <summary>
    /// Subsonic user name to ListenBrainz user name. Empty (the default) turns the feature off.
    /// The playlists are public on ListenBrainz, so no token is needed.
    /// Environment variable per user: ListenBrainz__Users__{subsonicUser}={listenBrainzUser}
    /// </summary>
    public Dictionary<string, string> Users { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Base URL of the ListenBrainz API (default: https://api.listenbrainz.org).
    /// Environment variable: ListenBrainz__ApiUrl
    /// </summary>
    public string ApiUrl { get; set; } = "https://api.listenbrainz.org";

    /// <summary>
    /// Name shown for each playlist, by key. An empty name leaves that playlist out.
    /// Environment variable per playlist: ListenBrainz__PlaylistNames__{key}={name}
    /// </summary>
    public Dictionary<string, string> PlaylistNames { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [WeeklyExploration] = "Weekly Exploration",
        [WeeklyJams] = "Weekly Jams",
        [DailyJams] = "Daily Jams",
        [FreshReleases] = "Fresh Releases"
    };

    /// <summary>
    /// Days back the fresh releases reach (default: 14, ListenBrainz allows 1 to 90).
    /// Environment variable: ListenBrainz__FreshReleasesDays
    /// </summary>
    public int FreshReleasesDays { get; set; } = 14;

    /// <summary>
    /// Hours between two refreshes of the playlists (default: 6).
    /// Environment variable: ListenBrainz__RefreshHours
    /// </summary>
    public double RefreshHours { get; set; } = 6;

    /// <summary>True when at least one Subsonic user has a ListenBrainz user.</summary>
    public bool Enabled => Users.Any(u => !string.IsNullOrWhiteSpace(u.Key) && !string.IsNullOrWhiteSpace(u.Value));

    /// <summary>Name shown for a playlist, or null when it is left out.</summary>
    public string? NameOf(string key) =>
        PlaylistNames.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;
}
