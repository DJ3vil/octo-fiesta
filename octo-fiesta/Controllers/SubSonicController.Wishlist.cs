using Microsoft.AspNetCore.Mvc;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Controllers;

/// <summary>
/// The audiobook wishlist: a playlist per Subsonic user that octo-fiesta keeps. Only that user
/// sees and changes it; songs added to it wish their whole episode, which the audiobook
/// downloader then fetches. Playing an audiobook song wishes its episode as well.
/// </summary>
public partial class SubsonicController
{
    /// <summary>The wish started by the last stream of this request, so tests can wait for it.</summary>
    internal Task PlayedAudiobookWish { get; private set; } = Task.CompletedTask;

    private bool WishlistEnabled => _wishlist?.Enabled == true;

    /// <summary>The playlists octo-fiesta adds for a user: the wishlist first, then the others.</summary>
    private IReadOnlyList<VirtualPlaylist> WithWishlist(string? user, IReadOnlyList<VirtualPlaylist> playlists) =>
        WishlistEnabled && !string.IsNullOrEmpty(user)
            ? playlists.Prepend(_wishlist!.GetPlaylist(user)).ToList()
            : playlists;

    /// <summary>True when the feature is on and the parameter names a wishlist, whoever's it is.</summary>
    private bool NamesWishlist(Dictionary<string, string> parameters, string key) =>
        WishlistEnabled && PlaylistIdHelper.IsWishlistPlaylist(parameters.GetValueOrDefault(key)?.Trim());

    /// <summary>The user asking, when the wishlist the parameter names is theirs; otherwise null.</summary>
    private static string? WishlistUser(Dictionary<string, string> parameters, string key)
    {
        var user = parameters.GetValueOrDefault("u");
        var owner = PlaylistIdHelper.WishlistOwner(parameters.GetValueOrDefault(key)?.Trim());
        return !string.IsNullOrEmpty(user) && string.Equals(owner, user, StringComparison.OrdinalIgnoreCase) ? user : null;
    }

    private IActionResult WishlistNotFound(string format) => _responseBuilder.CreateError(format, 70, "Playlist not found");

    private IActionResult GetWishlist(Dictionary<string, string> parameters)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        var user = WishlistUser(parameters, "id");
        return user == null
            ? WishlistNotFound(format)
            : _responseBuilder.CreateVirtualPlaylistResponse(format, _wishlist!.GetPlaylist(user));
    }

    /// <summary>
    /// updatePlaylist on the wishlist: removals first, as the positions refer to the list the
    /// client shows, then the songs to add. A new name or comment is ignored. A refused removal
    /// changes nothing.
    /// </summary>
    private async Task<IActionResult> UpdateWishlistAsync(Dictionary<string, string> parameters)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        var user = WishlistUser(parameters, "playlistId");
        if (user == null)
        {
            return WishlistNotFound(format);
        }

        if (parameters.TryGetValue("songIndexToRemove", out var rawIndexes))
        {
            var indexes = SplitIds(rawIndexes)
                .Select(i => int.TryParse(i, out var index) ? index : -1)
                .Where(i => i >= 0);
            if (!_wishlist!.RemoveAt(user, indexes))
            {
                return _responseBuilder.CreateError(format, 50, "A wish that is downloading cannot be removed");
            }
        }

        await AddToWishlistAsync(user, parameters, "songIdToAdd");
        return _responseBuilder.CreateOkResponse(format);
    }

    /// <summary>createPlaylist on the wishlist adds its songs; the wishes already there stay.</summary>
    private async Task<IActionResult> CreateOnWishlistAsync(Dictionary<string, string> parameters)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        var user = WishlistUser(parameters, "playlistId");
        if (user == null)
        {
            return WishlistNotFound(format);
        }

        await AddToWishlistAsync(user, parameters, "songId");
        return _responseBuilder.CreateVirtualPlaylistResponse(format, _wishlist!.GetPlaylist(user));
    }

    private async Task AddToWishlistAsync(string user, Dictionary<string, string> parameters, string key)
    {
        if (parameters.TryGetValue(key, out var rawIds) && !string.IsNullOrWhiteSpace(rawIds))
        {
            await _wishlist!.AddSongsAsync(user, SplitIds(rawIds), HttpContext.RequestAborted);
        }
    }

    private IActionResult WishlistCannotBeDeleted(Dictionary<string, string> parameters)
    {
        var format = parameters.GetValueOrDefault("f", "xml");
        return WishlistUser(parameters, "id") == null
            ? WishlistNotFound(format)
            : _responseBuilder.CreateError(format, 50, "The wishlist cannot be deleted");
    }

    /// <summary>
    /// Playing an external audiobook song wishes its whole episode for the user playing it
    /// (unless the audiobook folder has it already). Runs in the background: playback never
    /// waits for it, and a failure is only logged.
    /// </summary>
    private void WishPlayedAudiobookInBackground(Dictionary<string, string> parameters, string provider, string externalId)
    {
        var user = parameters.GetValueOrDefault("u");
        // Only Deezer songs can be wished; skip the lookup for anything else
        if (!WishlistEnabled || string.IsNullOrEmpty(user) || !string.Equals(provider, "deezer", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var stopping = _hostApplicationLifetime.ApplicationStopping;
        PlayedAudiobookWish = Task.Run(async () =>
        {
            try
            {
                if (await IsAudiobookSongAsync(provider, externalId))
                {
                    await _wishlist!.AddSongsAsync(user, new[] { $"ext-{provider}-song-{externalId}" }, stopping);
                }
            }
            catch (Exception ex)
            {
                // Only the exception type: provider messages may carry request details
                _logger.LogWarning("Could not wish the episode of played song {Provider}:{ExternalId} ({Error})",
                    provider, externalId, ex.GetType().Name);
            }
        });
    }
}
