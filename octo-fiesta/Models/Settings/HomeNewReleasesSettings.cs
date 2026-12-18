using octo_fiesta.Services.Common;

namespace octo_fiesta.Models.Settings;

/// <summary>
/// "New Releases" on the home screen of chosen apps: recent provider releases of the user's top
/// artists come first. Bound from the "HomeNewReleases" section (environment variables HomeNewReleases__*).
/// </summary>
public class HomeNewReleasesSettings
{
    public const string SectionName = "HomeNewReleases";

    /// <summary>Comma separated Subsonic users. Empty (the default) turns the feature off.</summary>
    public string Users { get; set; } = "";

    /// <summary>Comma separated app names, as the apps send them in the c parameter. Empty (the default) turns the feature off.</summary>
    public string Clients { get; set; } = "";

    /// <summary>
    /// Comma separated app names that get the releases without the external mark, like library
    /// albums: an app that leaves external albums out of its home rows (Narjo) then shows them.
    /// Empty (the default) keeps the mark for every app.
    /// </summary>
    public string UnmarkedClients { get; set; } = "";

    /// <summary>Most releases kept per user.</summary>
    public int MaxReleases { get; set; } = 15;

    /// <summary>Oldest release kept, in days before today.</summary>
    public int MaxAgeDays { get; set; } = 180;

    /// <summary>Number of top artists whose releases are looked up.</summary>
    public int TopArtists { get; set; } = 25;

    /// <summary>Hours a user's list stays fresh before a request of that user refreshes it.</summary>
    public double RefreshHours { get; set; } = 6;

    /// <summary>True when both the user and the app are listed.</summary>
    public bool AppliesTo(string? user, string? client) =>
        NameList.Contains(Users, user) && NameList.Contains(Clients, client);
}
