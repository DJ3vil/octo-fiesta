using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Services.Audiobooks;

/// <summary>
/// The audiobook wishlist of each Subsonic user, shown as a playlist the user can change. Adding
/// a song wishes its whole album (the episode); the entries show the episodes with their status.
/// Owners are compared without case: "Tggl" and "tggl" share one list.
/// </summary>
public class AudiobookWishlistService
{
    private const string Provider = "deezer";
    private const int MaxErrorLength = 80;

    private readonly AudiobookWishlistStore _store;
    private readonly IMusicMetadataService _metadataService;
    private readonly ILocalLibraryService _localLibraryService;
    private readonly AudiobookSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<AudiobookWishlistService> _logger;

    public AudiobookWishlistService(
        AudiobookWishlistStore store,
        IMusicMetadataService metadataService,
        ILocalLibraryService localLibraryService,
        IOptions<AudiobookSettings> settings,
        TimeProvider time,
        ILogger<AudiobookWishlistService> logger)
    {
        _store = store;
        _metadataService = metadataService;
        _localLibraryService = localLibraryService;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>True when the audiobook feature is configured.</summary>
    public bool Enabled => _settings.Enabled;

    /// <summary>
    /// The owner's wishlist, also when empty, newest wish first. Each wish is shown as the first
    /// chapter of its episode, titled with the episode and its status.
    /// </summary>
    public VirtualPlaylist GetPlaylist(string owner)
    {
        var key = Key(owner);
        var wishes = Shown(key);
        var now = _time.GetUtcNow().UtcDateTime;
        return new VirtualPlaylist
        {
            Id = PlaylistIdHelper.WishlistPlaylistId(key),
            Name = _settings.PlaylistName,
            Owner = owner,
            ReadOnly = false,
            Created = wishes.Count > 0 ? wishes[^1].AddedUtc : now,
            // The status of the entries changes without any other trace: always changed
            Changed = now,
            Entries = wishes.Select(ToEntry).ToList()
        };
    }

    /// <summary>
    /// Wishes the albums of external Deezer songs for the owner. Returns how many wishes are new
    /// and how many songs could not be wished. Any album counts, genre or not: the wish is the
    /// intention. Library songs, other providers, albums the owner already wishes and episodes the
    /// audiobook folder already holds are left out, which is no failure. A song that cannot be
    /// looked up, has no album or whose album is not found is logged and counted as failed; the
    /// wishes stay as they were for it.
    /// </summary>
    public async Task<(int Added, int Failed)> AddSongsAsync(string owner, IEnumerable<string> songIds, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(owner))
        {
            return (0, 0);
        }

        var key = Key(owner);
        var seenAlbums = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        var failed = 0;
        foreach (var songId in songIds)
        {
            ct.ThrowIfCancellationRequested();
            var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(songId.Trim());
            if (!isExternal || string.IsNullOrEmpty(externalId) || !externalId.All(char.IsAsciiDigit)
                || !string.Equals(type, "song", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(provider, Provider, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                switch (await AddAlbumOfAsync(key, externalId, seenAlbums))
                {
                    case Outcome.Added:
                        added++;
                        break;
                    case Outcome.Failed:
                        failed++;
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Only the exception type: provider messages may carry request details
                _logger.LogWarning("Could not wish the album of song {Provider}:{ExternalId} ({Error})",
                    Provider, externalId, ex.GetType().Name);
                failed++;
            }
        }

        return (added, failed);
    }

    /// <summary>
    /// Removes the owner's wishes at the given positions of the list as <see cref="GetPlaylist"/>
    /// shows it. False, removing none, when one of them is being downloaded. Positions outside the
    /// list are ignored.
    /// </summary>
    public bool RemoveAt(string owner, IEnumerable<int> indexes)
    {
        var key = Key(owner);
        var wishes = Shown(key);
        var albumIds = indexes
            .Where(i => i >= 0 && i < wishes.Count)
            .Select(i => wishes[i].AlbumId)
            .Distinct()
            .ToList();
        return albumIds.Count == 0 || _store.RemoveAll(key, albumIds);
    }

    private enum Outcome { Added, Skipped, Failed }

    private async Task<Outcome> AddAlbumOfAsync(string key, string songExternalId, HashSet<string> seenAlbums)
    {
        var song = await _metadataService.GetSongAsync(Provider, songExternalId);
        if (song == null)
        {
            _logger.LogWarning("Song {Provider}:{ExternalId} not found, not wished", Provider, songExternalId);
            return Outcome.Failed;
        }

        var albumId = AlbumIdOf(song);
        if (albumId == null)
        {
            _logger.LogWarning("Song {Provider}:{ExternalId} has no album id, not wished", Provider, songExternalId);
            return Outcome.Failed;
        }

        // Wished already, unless it failed: wishing it again starts it over (the store does that)
        if (!seenAlbums.Add(albumId)
            || _store.For(key).Any(w => w.AlbumId == albumId && w.State != WishState.Failed))
        {
            return Outcome.Skipped;
        }

        var album = await _metadataService.GetAlbumAsync(Provider, albumId);
        if (album == null)
        {
            _logger.LogWarning("Album {Provider}:{AlbumId} not found, not wished", Provider, albumId);
            return Outcome.Failed;
        }

        var folder = Path.Combine(_settings.DownloadPath!, AudiobookFolderNamer.RelativeFolder(album.Artist, album.Title));
        if (AudiobookDownloader.HasAudioFiles(folder))
        {
            _logger.LogInformation("Audiobook {AlbumId} is already in the audiobook folder, not wished", albumId);
            return Outcome.Skipped;
        }

        var firstChapter = album.Songs
            .OrderBy(s => s.DiscNumber ?? 1)
            .ThenBy(s => s.Track ?? 0)
            .FirstOrDefault(s => !string.IsNullOrEmpty(s.ExternalId));
        var now = _time.GetUtcNow().UtcDateTime;
        var added = _store.Add(new AudiobookWish
        {
            Owner = key,
            Provider = Provider,
            AlbumId = albumId,
            Title = album.Title,
            Artist = album.Artist,
            FirstSongId = firstChapter?.ExternalId ?? songExternalId,
            Duration = album.Songs.Sum(s => s.Duration ?? 0),
            CoverArtUrl = album.CoverArtUrl,
            State = WishState.Waiting,
            AddedUtc = now,
            NextAttemptUtc = now
        });
        if (added)
        {
            _logger.LogInformation("Audiobook {AlbumId} wished", albumId);
        }

        return added ? Outcome.Added : Outcome.Skipped;
    }

    /// <summary>The owner's wishes as the list shows them: newest first.</summary>
    private IReadOnlyList<AudiobookWish> Shown(string key) =>
        _store.For(key).OrderByDescending(w => w.AddedUtc).ToList();

    /// <summary>The Deezer id of a song's album, digits only (it becomes a folder name), or null.</summary>
    private string? AlbumIdOf(Song song)
    {
        var albumId = song.AlbumId;
        if (string.IsNullOrEmpty(albumId))
        {
            return null;
        }

        if (albumId.StartsWith("ext-", StringComparison.Ordinal))
        {
            var (isExternal, provider, type, externalId) = _localLibraryService.ParseExternalId(albumId);
            albumId = isExternal && string.Equals(provider, Provider, StringComparison.OrdinalIgnoreCase)
                      && string.Equals(type, "album", StringComparison.OrdinalIgnoreCase)
                ? externalId
                : null;
        }

        return !string.IsNullOrEmpty(albumId) && albumId.All(char.IsAsciiDigit) ? albumId : null;
    }

    private PlaylistEntry ToEntry(AudiobookWish wish) => PlaylistEntry.FromProvider(new Song
    {
        Title = $"{wish.Title} – {Status(wish)}",
        Album = wish.Title,
        // The Hausmusik collector recognises the wish by it
        AlbumId = $"ext-{wish.Provider}-album-{wish.AlbumId}",
        Artist = wish.Artist,
        Duration = wish.Duration,
        CoverArtUrl = wish.CoverArtUrl,
        IsLocal = false,
        ExternalProvider = wish.Provider,
        ExternalId = wish.FirstSongId
    });

    private string Status(AudiobookWish wish) => wish.State switch
    {
        WishState.Downloading => _settings.StatusDownloading,
        WishState.Failed when !string.IsNullOrWhiteSpace(wish.Error) => $"{_settings.StatusFailed}: {Shorten(wish.Error)}",
        WishState.Failed => _settings.StatusFailed,
        // Waiting for the next attempt: show why the last one failed
        WishState.Waiting when wish.Attempts > 0 && !string.IsNullOrWhiteSpace(wish.Error)
            => $"{_settings.StatusWaiting} ({_settings.StatusFailed}: {Shorten(wish.Error)})",
        _ => _settings.StatusWaiting
    };

    private static string Shorten(string error)
    {
        var text = error.ReplaceLineEndings(" ").Trim();
        return text.Length <= MaxErrorLength ? text : text[..(MaxErrorLength - 1)] + "…";
    }

    private static string Key(string owner) => owner.ToLowerInvariant();
}
