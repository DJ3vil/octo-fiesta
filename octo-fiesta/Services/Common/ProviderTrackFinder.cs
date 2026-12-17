using octo_fiesta.Models.Domain;

namespace octo_fiesta.Services.Common;

/// <summary>
/// Finds the provider's recording of a track known only by its tags, such as a library song or
/// a track another service recommends.
/// </summary>
public static class ProviderTrackFinder
{
    /// <summary>
    /// The provider's recording of a track, matched by ISRC or by title and artist (and duration
    /// when both are known), or null when its search has none.
    /// </summary>
    public static async Task<Song?> FindSongAsync(IMusicMetadataService metadataService, TrackInfo track, int candidates = 10)
    {
        var query = $"{TrackMatcher.PrimaryArtist(track.Artist)} {TrackMatcher.CleanTitle(track.Title)}".Trim();
        if (query.Length == 0)
        {
            return null;
        }

        var found = await metadataService.SearchSongsAsync(query, candidates);
        return found.FirstOrDefault(c => !string.IsNullOrEmpty(c.ExternalId) && TrackMatcher.IsMatch(ToTrackInfo(c), track));
    }

    /// <summary>The tags of a provider song, as <see cref="TrackMatcher"/> compares them.</summary>
    public static TrackInfo ToTrackInfo(Song song) =>
        new(song.Title, song.Artist, song.Duration, song.Isrc, song.Artists.Select(a => a.Name).ToList());
}
