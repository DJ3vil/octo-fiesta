using octo_fiesta.Models.Domain;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.Home;

public interface INewReleaseFinder
{
    /// <summary>
    /// Recent Deezer releases of the given artists, newest first. Null when Deezer looks disturbed
    /// (no artist found at all, or several found and not one album of any of them), so callers
    /// keep what they had.
    /// </summary>
    Task<List<Album>?> FindAsync(
        IReadOnlyList<string> artists,
        IReadOnlySet<string> libraryAlbumKeys,
        DateOnly today,
        int maxAgeDays,
        int maxReleases,
        CancellationToken ct);
}

/// <summary>
/// Looks up the latest albums, EPs and singles of artists on Deezer that the library does not hold yet.
/// </summary>
public class NewReleaseFinder(IMusicMetadataService metadata, ILogger<NewReleaseFinder> logger) : INewReleaseFinder
{
    private const string Provider = "deezer";
    private const int MinArtistsForOutage = 3;
    private static readonly string[] ReleaseTypes = ["album", "ep", "single"];

    public async Task<List<Album>?> FindAsync(
        IReadOnlyList<string> artists,
        IReadOnlySet<string> libraryAlbumKeys,
        DateOnly today,
        int maxAgeDays,
        int maxReleases,
        CancellationToken ct)
    {
        var oldest = today.AddDays(-maxAgeDays);
        var candidates = new List<Album>();
        var found = 0;
        var withAlbums = 0;

        foreach (var name in artists)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var artist = await FindArtistAsync(name);
                if (artist is null) continue;
                found++;

                var albums = await metadata.GetArtistAlbumsAsync(Provider, artist.ExternalId!);
                if (albums.Count > 0) withAlbums++;
                var recent = new List<Album>();
                foreach (var album in albums)
                {
                    if (string.IsNullOrEmpty(album.Artist)) album.Artist = artist.Name;
                    if (string.IsNullOrEmpty(album.ArtistId)) album.ArtistId = artist.Id;

                    if (album.ReleaseType is null
                        || !ReleaseTypes.Contains(album.ReleaseType, StringComparer.OrdinalIgnoreCase)
                        || album.ReleaseDate is not { } date
                        || date < oldest || date > today
                        || libraryAlbumKeys.Contains(HomeLibraryReader.AlbumKey(album.Artist, album.Title)))
                    {
                        continue;
                    }

                    recent.Add(album);
                }

                candidates.AddRange(recent
                    .GroupBy(a => StringNormalizer.CreateComparisonKey(a.Title))
                    .Select(g => g.FirstOrDefault(a => a.IsExplicit == true) ?? g.First()));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("New releases of {Artist} could not be read ({ErrorType})", name, ex.GetType().Name);
            }
        }

        // Found artists without a single album, before any filtering, mean the album lists failed
        if ((artists.Count >= MinArtistsForOutage && found == 0)
            || (found >= MinArtistsForOutage && withAlbums == 0))
        {
            return null;
        }

        var selected = candidates
            .GroupBy(a => a.Id)
            .Select(g => g.First())
            .OrderByDescending(a => a.ReleaseDate)
            .ThenBy(a => a.Artist, StringComparer.Ordinal)
            .ThenBy(a => a.Title, StringComparer.Ordinal)
            .Take(maxReleases)
            .ToList();

        foreach (var album in selected)
        {
            await FillSongCountAsync(album, ct);
        }

        return selected;
    }

    private async Task<Artist?> FindArtistAsync(string name)
    {
        var key = StringNormalizer.CreateComparisonKey(name);
        var hits = await metadata.SearchArtistsAsync(name, 5);
        return hits.FirstOrDefault(a => StringNormalizer.CreateComparisonKey(a.Name) == key
            && !string.IsNullOrEmpty(a.ExternalId));
    }

    private async Task FillSongCountAsync(Album album, CancellationToken ct)
    {
        try
        {
            var full = await metadata.GetAlbumAsync(Provider, album.ExternalId ?? "");
            if (full is null) return;
            album.SongCount = full.Songs.Count > 0 ? full.Songs.Count : (full.SongCount ?? album.SongCount);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Track count of {Artist} - {Title} could not be read ({ErrorType})",
                album.Artist, album.Title, ex.GetType().Name);
        }
    }
}
