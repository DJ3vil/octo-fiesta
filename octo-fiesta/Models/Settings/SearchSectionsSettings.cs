using octo_fiesta.Services.Common;

namespace octo_fiesta.Models.Settings;

/// <summary>
/// Search behaviour for chosen apps. Bound from the "SearchSections" section (environment
/// variables SearchSections__*). Every user and app not listed keeps the plain answer.
/// </summary>
public class SearchSectionsSettings
{
    public const string SectionName = "SearchSections";

    /// <summary>Comma separated Subsonic users. Empty (the default) turns the feature off.</summary>
    public string Users { get; set; } = "";

    /// <summary>Comma separated app names, as the apps send them in the c parameter. Empty (the default) turns the feature off.</summary>
    public string Clients { get; set; } = "";

    /// <summary>When true, provider hits in search3 are marked as library items so the app lists them in its normal sections.</summary>
    public bool InlineExternal { get; set; }

    /// <summary>
    /// When above 0, the provider playlists a search3 finds are left out of its albums and listed
    /// once by the next getPlaylists of the same user and app within this many seconds.
    /// 0 (the default) changes nothing.
    /// </summary>
    public int PlaylistSeconds { get; set; }

    /// <summary>
    /// When true, getPlaylists appends the search text to the name of each provider playlist whose
    /// name lacks it, for apps that filter their playlists by the search text. Needs PlaylistSeconds.
    /// </summary>
    public bool PlaylistNamesWithQuery { get; set; }

    /// <summary>
    /// Comma separated app names that are not told they talk through octo-fiesta:
    /// getOpenSubsonicExtensions leaves the octoFiesta extension out for them, so they treat
    /// provider items like library items. Works for every user. Empty (the default) changes nothing.
    /// </summary>
    public string HideProxyClients { get; set; } = "";

    /// <summary>True when both the user and the app are listed.</summary>
    public bool AppliesTo(string? user, string? client) =>
        NameList.Contains(Users, user) && NameList.Contains(Clients, client);
}
