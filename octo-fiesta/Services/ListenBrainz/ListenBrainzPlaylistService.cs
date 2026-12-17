using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;

namespace octo_fiesta.Services.ListenBrainz;

/// <summary>
/// Keeps, for each Subsonic user with a ListenBrainz user, the playlists ListenBrainz makes for
/// them and their fresh releases, with each track found in the library or, failing that, at the
/// provider. Songs the library already holds are played from there, so nothing is downloaded
/// twice; songs only the provider has are downloaded when played, like any search result.
/// Refreshing takes a while (a library search and a provider search per track), so it runs in
/// the background (<see cref="ListenBrainzRefreshService"/>) and requests only read the result.
/// </summary>
public class ListenBrainzPlaylistService
{
    /// <summary>Song fields that describe the user who searched, not the playlist's owner.</summary>
    private static readonly string[] UserFields = { "starred", "userRating", "playCount", "played", "bookmarkPosition" };

    private static readonly string[] RecurringKinds =
    {
        ListenBrainzSettings.WeeklyExploration, ListenBrainzSettings.WeeklyJams, ListenBrainzSettings.DailyJams
    };

    private readonly ListenBrainzClient _client;
    private readonly IMusicMetadataService _metadataService;
    private readonly ILocalLibraryService _library;
    private readonly ListenBrainzSettings _settings;
    private readonly ILogger<ListenBrainzPlaylistService> _logger;
    private readonly ConcurrentDictionary<string, IReadOnlyList<VirtualPlaylist>> _playlists = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pause between two tracks, to go easy on the library and the provider.</summary>
    internal TimeSpan PauseBetweenTracks { get; set; } = TimeSpan.FromMilliseconds(250);

    public ListenBrainzPlaylistService(
        ListenBrainzClient client,
        IMusicMetadataService metadataService,
        ILocalLibraryService library,
        IOptions<ListenBrainzSettings> settings,
        ILogger<ListenBrainzPlaylistService> logger)
    {
        _client = client;
        _metadataService = metadataService;
        _library = library;
        _settings = settings.Value;
        _logger = logger;
    }

    public bool Enabled => _settings.Enabled;

    /// <summary>Hours between two refreshes, never less than a quarter of an hour.</summary>
    public TimeSpan RefreshInterval => TimeSpan.FromHours(Math.Max(0.25, _settings.RefreshHours));

    /// <summary>The playlists made for a Subsonic user, empty until the first refresh is done.</summary>
    public IReadOnlyList<VirtualPlaylist> GetPlaylists(string? subsonicUser) =>
        !string.IsNullOrEmpty(subsonicUser) && _playlists.TryGetValue(subsonicUser, out var playlists)
            ? playlists
            : Array.Empty<VirtualPlaylist>();

    /// <summary>A playlist by its ID, when it was made for that Subsonic user.</summary>
    public VirtualPlaylist? GetPlaylist(string id, string? subsonicUser) =>
        GetPlaylists(subsonicUser).FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The cover a playlist shows, whoever asks: that of its first song with one.</summary>
    public string? GetCoverArtId(string id) =>
        _playlists.Values.SelectMany(p => p)
            .FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))?.CoverArt;

    /// <summary>Sets a user's playlists as a refresh would.</summary>
    internal void Store(string subsonicUser, IReadOnlyList<VirtualPlaylist> playlists) => _playlists[subsonicUser] = playlists;

    /// <summary>
    /// Refreshes every user's playlists, one user after the other. A user whose playlists could
    /// not be refreshed keeps the previous ones. Returns false when any could not, so the caller
    /// tries again sooner.
    /// </summary>
    public async Task<bool> RefreshAllAsync(CancellationToken cancellationToken)
    {
        var allRefreshed = true;
        foreach (var (subsonicUser, listenBrainzUser) in _settings.Users)
        {
            if (string.IsNullOrWhiteSpace(subsonicUser) || string.IsNullOrWhiteSpace(listenBrainzUser))
            {
                continue;
            }

            try
            {
                allRefreshed &= await RefreshUserAsync(subsonicUser.Trim(), listenBrainzUser.Trim(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ListenBrainz playlists of {User} could not be refreshed", subsonicUser);
                allRefreshed = false;
            }
        }

        return allRefreshed;
    }

    /// <summary>
    /// Refreshes one user's playlists. Returns false, keeping the previous ones, when ListenBrainz
    /// or the library could not be asked.
    /// </summary>
    public async Task<bool> RefreshUserAsync(string subsonicUser, string listenBrainzUser, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var validUntil = now + RefreshInterval;
        var playlists = new List<VirtualPlaylist>();

        var wanted = RecurringKinds.Where(k => _settings.NameOf(k) != null).ToList();
        if (wanted.Count > 0)
        {
            var createdFor = await _client.GetCreatedForPlaylistsAsync(listenBrainzUser, cancellationToken);
            if (createdFor == null)
            {
                return false;
            }

            var latest = ListenBrainzClient.SelectLatest(createdFor);
            foreach (var kind in wanted)
            {
                if (!latest.TryGetValue(kind, out var info))
                {
                    continue;
                }

                var tracks = await _client.GetPlaylistTracksAsync(info.Mbid, cancellationToken);
                if (tracks == null)
                {
                    return false;
                }

                var entries = await ResolveTracksAsync(tracks, kind, subsonicUser, cancellationToken);
                if (entries == null)
                {
                    return false;
                }

                if (entries.Count > 0)
                {
                    playlists.Add(new VirtualPlaylist
                    {
                        Id = PlaylistIdHelper.CreateListenBrainzPlaylistId(listenBrainzUser, kind),
                        Name = _settings.NameOf(kind)!,
                        Comment = Describe(info.Title, listenBrainzUser),
                        Owner = subsonicUser,
                        Created = info.Created,
                        Changed = info.Changed ?? info.Created,
                        ValidUntil = validUntil,
                        Entries = entries
                    });
                }
            }
        }

        if (_settings.NameOf(ListenBrainzSettings.FreshReleases) is { } freshName)
        {
            var days = Math.Clamp(_settings.FreshReleasesDays, 1, 90);
            var releases = await _client.GetFreshReleasesAsync(listenBrainzUser, days, cancellationToken);
            if (releases == null)
            {
                return false;
            }

            var entries = await ResolveReleasesAsync(releases, subsonicUser, cancellationToken);
            if (entries == null)
            {
                return false;
            }

            if (entries.Count > 0)
            {
                playlists.Add(new VirtualPlaylist
                {
                    Id = PlaylistIdHelper.CreateListenBrainzPlaylistId(listenBrainzUser, ListenBrainzSettings.FreshReleases),
                    Name = freshName,
                    Comment = $"ListenBrainz fresh releases of the last {days} days",
                    Owner = subsonicUser,
                    Created = now,
                    Changed = now,
                    ValidUntil = validUntil,
                    Entries = entries
                });
            }
        }

        _playlists[subsonicUser] = playlists;
        return true;
    }

    /// <summary>
    /// Finds each track of a ListenBrainz playlist, in the library first, then at the provider.
    /// Tracks found nowhere are left out, and so is a second copy of a track. Returns null when
    /// the library could not be searched.
    /// </summary>
    internal async Task<List<PlaylistEntry>?> ResolveTracksAsync(
        IReadOnlyList<ListenBrainzTrack> tracks, string kind, string subsonicUser, CancellationToken cancellationToken)
    {
        var entries = new List<PlaylistEntry>();
        var seen = new List<TrackInfo>();
        int fromLibrary = 0, fromProvider = 0, notFound = 0;

        foreach (var track in tracks)
        {
            var info = new TrackInfo(track.Title, track.Artist, track.Duration, ArtistNames: track.Artists.Count > 0 ? track.Artists : null);
            if (seen.Any(s => TrackMatcher.IsMatch(info, s)))
            {
                continue;
            }

            var lookup = await _library.FindLibrarySongAsync(info, cancellationToken);
            if (!lookup.Searched)
            {
                _logger.LogWarning("Library could not be searched, ListenBrainz playlists of {User} are refreshed later", subsonicUser);
                return null;
            }

            if (lookup.Song is { } song)
            {
                entries.Add(PlaylistEntry.FromLibrary(WithoutUserFields(song)));
                fromLibrary++;
            }
            else if (await FindProviderSongAsync(info) is { } external)
            {
                entries.Add(PlaylistEntry.FromProvider(external));
                fromProvider++;
            }
            else
            {
                notFound++;
            }

            seen.Add(info);
            await PauseAsync(cancellationToken);
        }

        _logger.LogInformation(
            "ListenBrainz {Kind} of {User}: {Library} from the library, {Provider} from the provider, {NotFound} not found",
            kind, subsonicUser, fromLibrary, fromProvider, notFound);
        return entries;
    }

    /// <summary>
    /// One song per release, newest release first: the title track of a single, the first song
    /// of anything else, from the library when it holds it. Returns null when the library could
    /// not be searched.
    /// </summary>
    internal async Task<List<PlaylistEntry>?> ResolveReleasesAsync(
        IReadOnlyList<ListenBrainzRelease> releases, string subsonicUser, CancellationToken cancellationToken)
    {
        var entries = new List<PlaylistEntry>();
        var seen = new List<TrackInfo>();
        int fromLibrary = 0, fromProvider = 0, notFound = 0;

        foreach (var release in releases)
        {
            var song = await FindReleaseSongAsync(release);
            if (song == null)
            {
                notFound++;
                await PauseAsync(cancellationToken);
                continue;
            }

            var info = ProviderTrackFinder.ToTrackInfo(song);
            if (seen.Any(s => TrackMatcher.IsMatch(info, s)))
            {
                continue;
            }

            var lookup = await _library.FindLibrarySongAsync(info, cancellationToken);
            if (!lookup.Searched)
            {
                _logger.LogWarning("Library could not be searched, ListenBrainz playlists of {User} are refreshed later", subsonicUser);
                return null;
            }

            if (lookup.Song is { } librarySong)
            {
                entries.Add(PlaylistEntry.FromLibrary(WithoutUserFields(librarySong)));
                fromLibrary++;
            }
            else
            {
                entries.Add(PlaylistEntry.FromProvider(song));
                fromProvider++;
            }

            seen.Add(info);
            await PauseAsync(cancellationToken);
        }

        _logger.LogInformation(
            "ListenBrainz {Kind} of {User}: {Library} from the library, {Provider} from the provider, {NotFound} not found",
            ListenBrainzSettings.FreshReleases, subsonicUser, fromLibrary, fromProvider, notFound);
        return entries;
    }

    private async Task<Song?> FindProviderSongAsync(TrackInfo track)
    {
        try
        {
            return await ProviderTrackFinder.FindSongAsync(_metadataService, track);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Provider search failed for {Artist} - {Title}", track.Artist, track.Title);
            return null;
        }
    }

    /// <summary>
    /// The provider's album of a release, found by artist and title, and the song that stands
    /// for it.
    /// </summary>
    private async Task<Song?> FindReleaseSongAsync(ListenBrainzRelease release)
    {
        try
        {
            var query = $"{TrackMatcher.PrimaryArtist(release.Artist)} {release.Name}".Trim();
            var titleKey = TrackMatcher.CreateTitleKey(release.Name);
            var artistKeys = TrackMatcher.CreateArtistKeys(release.Artist);

            var album = (await _metadataService.SearchAlbumsAsync(query, 10)).FirstOrDefault(a =>
                !string.IsNullOrEmpty(a.ExternalId)
                && TrackMatcher.CreateTitleKey(a.Title) == titleKey
                && TrackMatcher.CreateArtistKeys(a.Artist).Overlaps(artistKeys));
            if (album == null)
            {
                return null;
            }

            if (album.Songs.Count == 0)
            {
                album = await _metadataService.GetAlbumAsync(album.ExternalProvider!, album.ExternalId!) ?? album;
            }

            return PickReleaseSong(album, release);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Provider search failed for release {Artist} - {Name}", release.Artist, release.Name);
            return null;
        }
    }

    internal static Song? PickReleaseSong(Album album, ListenBrainzRelease release)
    {
        var songs = album.Songs.Where(s => !string.IsNullOrEmpty(s.ExternalId)).ToList();
        if (songs.Count == 0)
        {
            return null;
        }

        var isSingle = songs.Count == 1 || string.Equals(release.PrimaryType, "Single", StringComparison.OrdinalIgnoreCase);
        var titleKey = TrackMatcher.CreateTitleKey(release.Name);
        return isSingle
            ? songs.FirstOrDefault(s => TrackMatcher.CreateTitleKey(s.Title) == titleKey) ?? songs[0]
            : songs[0];
    }

    /// <summary>"Weekly Exploration for rob, week of 2026-12-14 Mon" becomes "ListenBrainz Weekly Exploration, week of 2026-12-14 Mon".</summary>
    internal static string Describe(string title, string listenBrainzUser) =>
        "ListenBrainz " + title.Replace($" for {listenBrainzUser}", "", StringComparison.OrdinalIgnoreCase).Trim();

    /// <summary>
    /// The library song without the fields that belong to whoever searched (starred, rating,
    /// play count), which are not the playlist owner's.
    /// </summary>
    internal static JsonElement WithoutUserFields(JsonElement song)
    {
        if (JsonNode.Parse(song.GetRawText()) is not JsonObject node)
        {
            return song;
        }

        foreach (var field in UserFields)
        {
            node.Remove(field);
        }

        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private Task PauseAsync(CancellationToken cancellationToken) =>
        PauseBetweenTracks > TimeSpan.Zero ? Task.Delay(PauseBetweenTracks, cancellationToken) : Task.CompletedTask;
}
