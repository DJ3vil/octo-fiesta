namespace octo_fiesta.Services.Common;

/// <summary>
/// Helper class for handling external playlist IDs.
/// Playlist IDs use the format "ext-{provider}-playlist-{externalId}",
/// e.g. "ext-deezer-playlist-123456". The legacy format "pl-{provider}-{externalId}"
/// is still accepted, so IDs already cached by clients keep working.
///
/// The "ext-" prefix matters: clients that support the octoFiesta OpenSubsonic
/// extension recognise external items by it, and drop or misplace search results
/// that do not carry it.
/// </summary>
public static class PlaylistIdHelper
{
    private const string LegacyPrefix = "pl-";
    private const string ExternalPrefix = "ext-";
    private const string PlaylistType = "playlist";

    // Known external providers for playlists
    private static readonly string[] KnownProviders = { "deezer", "qobuz", "tidal", "yandex", "applemusic", "youtubemusic" };

    /// <summary>
    /// Checks if an ID represents an external playlist, in the current
    /// ("ext-{provider}-playlist-{externalId}") or legacy ("pl-{provider}-{externalId}") format.
    /// </summary>
    public static bool IsExternalPlaylist(string? id) => TryParse(id, out _, out _);

    /// <summary>
    /// Parses a playlist ID to extract provider and external ID.
    /// </summary>
    /// <param name="id">The playlist ID, in the current or legacy format</param>
    /// <returns>A tuple containing (provider, externalId)</returns>
    /// <exception cref="ArgumentException">Thrown if the ID format is invalid</exception>
    public static (string provider, string externalId) ParsePlaylistId(string id)
    {
        if (!TryParse(id, out var provider, out var externalId))
        {
            throw new ArgumentException(
                $"Invalid playlist ID format. Expected 'ext-{{provider}}-playlist-{{externalId}}' or 'pl-{{provider}}-{{externalId}}', got '{id}'",
                nameof(id));
        }

        return (provider, externalId);
    }

    /// <summary>
    /// Creates a playlist ID from provider and external ID.
    /// </summary>
    /// <param name="provider">The provider name (e.g., "deezer", "qobuz")</param>
    /// <param name="externalId">The external ID from the provider</param>
    /// <returns>A playlist ID in format "ext-{provider}-playlist-{externalId}"</returns>
    public static string CreatePlaylistId(string provider, string externalId)
    {
        if (string.IsNullOrEmpty(provider))
        {
            throw new ArgumentException("Provider cannot be null or empty", nameof(provider));
        }

        if (string.IsNullOrEmpty(externalId))
        {
            throw new ArgumentException("External ID cannot be null or empty", nameof(externalId));
        }

        return $"{ExternalPrefix}{provider.ToLowerInvariant()}-{PlaylistType}-{externalId}";
    }

    private const string ListenBrainzPrefix = "ext-listenbrainz-playlist-";

    /// <summary>
    /// Checks if an ID is one of the ListenBrainz playlists made up for a Subsonic user,
    /// "ext-listenbrainz-playlist-{listenBrainzUser}.{kind}". They are not provider playlists:
    /// <see cref="IsExternalPlaylist"/> is false for them.
    /// </summary>
    public static bool IsListenBrainzPlaylist(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length > ListenBrainzPrefix.Length
        && id.StartsWith(ListenBrainzPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the ID of a ListenBrainz playlist. It stays the same from one week to the next,
    /// so clients keep it pinned while its songs change.
    /// </summary>
    public static string CreateListenBrainzPlaylistId(string listenBrainzUser, string kind)
    {
        if (string.IsNullOrWhiteSpace(listenBrainzUser))
        {
            throw new ArgumentException("ListenBrainz user cannot be null or empty", nameof(listenBrainzUser));
        }

        if (string.IsNullOrWhiteSpace(kind))
        {
            throw new ArgumentException("Playlist kind cannot be null or empty", nameof(kind));
        }

        return $"{ListenBrainzPrefix}{listenBrainzUser}.{kind.ToLowerInvariant()}";
    }

    private const string WishlistPrefix = "ext-wishlist-playlist-";

    /// <summary>
    /// The ID of a Subsonic user's audiobook wishlist, "ext-wishlist-playlist-{user}". It is not a
    /// provider playlist: <see cref="IsExternalPlaylist"/> is false for it.
    /// </summary>
    public static string WishlistPlaylistId(string user)
    {
        if (string.IsNullOrWhiteSpace(user))
        {
            throw new ArgumentException("User cannot be null or empty", nameof(user));
        }

        return WishlistPrefix + user;
    }

    /// <summary>Checks if an ID is the audiobook wishlist of a user.</summary>
    public static bool IsWishlistPlaylist(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length > WishlistPrefix.Length
        && id.StartsWith(WishlistPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The user a wishlist ID names, or null for any other ID.</summary>
    public static string? WishlistOwner(string? id) => IsWishlistPlaylist(id) ? id![WishlistPrefix.Length..] : null;

    private static bool TryParse(string? id, out string provider, out string externalId)
    {
        provider = "";
        externalId = "";
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        foreach (var known in KnownProviders)
        {
            var current = $"{ExternalPrefix}{known}-{PlaylistType}-";
            var legacy = $"{LegacyPrefix}{known}-";
            var prefix = id.StartsWith(current, StringComparison.OrdinalIgnoreCase) ? current
                : id.StartsWith(legacy, StringComparison.OrdinalIgnoreCase) ? legacy
                : null;
            if (prefix == null)
            {
                continue;
            }

            externalId = id.Substring(prefix.Length);
            if (externalId.Length == 0)
            {
                return false;
            }

            provider = known;
            return true;
        }

        return false;
    }
}
