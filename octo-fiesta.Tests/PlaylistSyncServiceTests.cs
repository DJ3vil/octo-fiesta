using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Models.Download;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class PlaylistSyncServiceTests : IDisposable
{
    private readonly Mock<ILogger<PlaylistSyncService>> _mockLogger;
    private readonly IConfiguration _configuration;
    private readonly IOptions<SubsonicSettings> _subsonicSettings;
    private readonly string _tempDir;

    // Folder of this test's own files in the shared cache directory
    private readonly string _cacheDir = Path.Combine(PathHelper.GetCachePath(), "playlist-sync-tests-" + Guid.NewGuid().ToString("N"));
    
    public PlaylistSyncServiceTests()
    {
        // Create temp directory for downloads/playlists
        _tempDir = Path.Combine(Path.GetTempPath(), "octo-fiesta-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        
        _mockLogger = new Mock<ILogger<PlaylistSyncService>>();
        
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "Library:DownloadPath", _tempDir }
            })
            .Build();
        
        _subsonicSettings = Options.Create(new SubsonicSettings
        {
            PlaylistsDirectory = "playlists",
            EnableExternalPlaylists = true
        });
    }
    
    public void Dispose()
    {
        foreach (var dir in new[] { _tempDir, _cacheDir })
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
    
    private PlaylistSyncService CreateService(
        IEnumerable<IMusicMetadataService>? metadataServices = null,
        IEnumerable<IDownloadService>? downloadServices = null)
    {
        return new PlaylistSyncService(
            metadataServices ?? Array.Empty<IMusicMetadataService>(),
            downloadServices ?? Array.Empty<IDownloadService>(),
            _configuration,
            _subsonicSettings,
            _mockLogger.Object);
    }

    #region Fake Implementations
    
    /// <summary>
    /// Fake Deezer metadata service - GetType().Name contains "Deezer"
    /// </summary>
    private class FakeDeezerMetadataService : IMusicMetadataService
    {
        public ExternalPlaylist? PlaylistToReturn { get; set; }
        public List<Song>? TracksToReturn { get; set; }
        public int GetPlaylistCallCount { get; private set; }
        public string? LastPlaylistProvider { get; private set; }
        public string? LastPlaylistExternalId { get; private set; }
        
        public Task<List<Song>> SearchSongsAsync(string query, int limit = 20) => Task.FromResult(new List<Song>());
        public Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20) => Task.FromResult(new List<Album>());
        public Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20) => Task.FromResult(new List<Artist>());
        public Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20) 
            => Task.FromResult(new SearchResult());
        public Task<Song?> GetSongAsync(string externalProvider, string externalId) => Task.FromResult<Song?>(null);
        public Task<Album?> GetAlbumAsync(string externalProvider, string externalId) => Task.FromResult<Album?>(null);
        public Task<Artist?> GetArtistAsync(string externalProvider, string externalId) => Task.FromResult<Artist?>(null);
        public Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId) => Task.FromResult(new List<Album>());
        public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20) => Task.FromResult(new List<ExternalPlaylist>());
        
        public Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
        {
            GetPlaylistCallCount++;
            LastPlaylistProvider = externalProvider;
            LastPlaylistExternalId = externalId;
            return Task.FromResult(PlaylistToReturn);
        }
        
        public Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
            => Task.FromResult(TracksToReturn ?? new List<Song>());
    }
    
    /// <summary>
    /// Fake Qobuz metadata service - GetType().Name contains "Qobuz"
    /// </summary>
    private class FakeQobuzMetadataService : IMusicMetadataService
    {
        public ExternalPlaylist? PlaylistToReturn { get; set; }
        public List<Song>? TracksToReturn { get; set; }
        public int GetPlaylistCallCount { get; private set; }
        
        public Task<List<Song>> SearchSongsAsync(string query, int limit = 20) => Task.FromResult(new List<Song>());
        public Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20) => Task.FromResult(new List<Album>());
        public Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20) => Task.FromResult(new List<Artist>());
        public Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20) 
            => Task.FromResult(new SearchResult());
        public Task<Song?> GetSongAsync(string externalProvider, string externalId) => Task.FromResult<Song?>(null);
        public Task<Album?> GetAlbumAsync(string externalProvider, string externalId) => Task.FromResult<Album?>(null);
        public Task<Artist?> GetArtistAsync(string externalProvider, string externalId) => Task.FromResult<Artist?>(null);
        public Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId) => Task.FromResult(new List<Album>());
        public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20) => Task.FromResult(new List<ExternalPlaylist>());
        
        public Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
        {
            GetPlaylistCallCount++;
            return Task.FromResult(PlaylistToReturn);
        }
        
        public Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
            => Task.FromResult(TracksToReturn ?? new List<Song>());
    }
    
    /// <summary>
    /// Fake Tidal metadata service - GetType().Name contains "Tidal"
    /// </summary>
    private class FakeTidalMetadataService : IMusicMetadataService
    {
        public ExternalPlaylist? PlaylistToReturn { get; set; }
        public List<Song>? TracksToReturn { get; set; }
        public int GetPlaylistCallCount { get; private set; }
        
        public Task<List<Song>> SearchSongsAsync(string query, int limit = 20) => Task.FromResult(new List<Song>());
        public Task<List<Album>> SearchAlbumsAsync(string query, int limit = 20) => Task.FromResult(new List<Album>());
        public Task<List<Artist>> SearchArtistsAsync(string query, int limit = 20) => Task.FromResult(new List<Artist>());
        public Task<SearchResult> SearchAllAsync(string query, int songLimit = 20, int albumLimit = 20, int artistLimit = 20) 
            => Task.FromResult(new SearchResult());
        public Task<Song?> GetSongAsync(string externalProvider, string externalId) => Task.FromResult<Song?>(null);
        public Task<Album?> GetAlbumAsync(string externalProvider, string externalId) => Task.FromResult<Album?>(null);
        public Task<Artist?> GetArtistAsync(string externalProvider, string externalId) => Task.FromResult<Artist?>(null);
        public Task<List<Album>> GetArtistAlbumsAsync(string externalProvider, string externalId) => Task.FromResult(new List<Album>());
        public Task<List<ExternalPlaylist>> SearchPlaylistsAsync(string query, int limit = 20) => Task.FromResult(new List<ExternalPlaylist>());
        
        public Task<ExternalPlaylist?> GetPlaylistAsync(string externalProvider, string externalId)
        {
            GetPlaylistCallCount++;
            return Task.FromResult(PlaylistToReturn);
        }
        
        public Task<List<Song>> GetPlaylistTracksAsync(string externalProvider, string externalId)
            => Task.FromResult(TracksToReturn ?? new List<Song>());
    }

    #endregion

    #region Constructor / Provider Resolution Tests

    [Fact]
    public void Constructor_WithAllProviders_ResolvesAllMetadataServices()
    {
        // Arrange & Act
        var service = CreateService(metadataServices: new IMusicMetadataService[]
        {
            new FakeDeezerMetadataService(),
            new FakeQobuzMetadataService(),
            new FakeTidalMetadataService()
        });
        
        // Assert - service was created without errors
        Assert.NotNull(service);
    }

    [Fact]
    public void Constructor_WithOnlyTidal_ResolvesCorrectly()
    {
        // Arrange & Act
        var service = CreateService(metadataServices: new IMusicMetadataService[]
        {
            new FakeTidalMetadataService()
        });
        
        // Assert
        Assert.NotNull(service);
    }

    [Fact]
    public void Constructor_WithNoProviders_CreatesServiceWithNullMetadata()
    {
        // Arrange & Act
        var service = CreateService();
        
        // Assert
        Assert.NotNull(service);
    }

    #endregion

    #region GetMetadataServiceForProvider Tests (via DownloadFullPlaylistAsync)

    [Fact]
    public async Task DownloadFullPlaylist_WithDeezerProvider_UsesDeezerMetadataService()
    {
        // Arrange
        var deezerService = new FakeDeezerMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Test Playlist", ExternalId = "12345" },
            TracksToReturn = new List<Song>()
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[] { deezerService });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-deezer-12345");
        
        // Assert - verify the Deezer metadata service was called
        Assert.Equal(1, deezerService.GetPlaylistCallCount);
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithQobuzProvider_UsesQobuzMetadataService()
    {
        // Arrange
        var qobuzService = new FakeQobuzMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Qobuz Playlist", ExternalId = "67890" },
            TracksToReturn = new List<Song>()
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[] { qobuzService });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-qobuz-67890");
        
        // Assert
        Assert.Equal(1, qobuzService.GetPlaylistCallCount);
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithTidalProvider_UsesTidalMetadataService()
    {
        // Arrange - THIS is the key test for issue #144 fix
        var tidalService = new FakeTidalMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Tidal Playlist", ExternalId = "99999" },
            TracksToReturn = new List<Song>()
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[] { tidalService });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-tidal-99999");
        
        // Assert
        Assert.Equal(1, tidalService.GetPlaylistCallCount);
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithUnsupportedProvider_ThrowsNotSupportedException()
    {
        // Arrange - no metadata services registered
        var service = CreateService();
        
        // Act & Assert
        await Assert.ThrowsAsync<NotSupportedException>(
            () => service.DownloadFullPlaylistAsync("pl-deezer-12345"));
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithTidalNotRegistered_ThrowsNotSupportedException()
    {
        // Arrange - only Deezer registered, but trying Tidal playlist
        var deezerService = new FakeDeezerMetadataService();
        var service = CreateService(metadataServices: new IMusicMetadataService[] { deezerService });
        
        // Act & Assert - before the fix, this would fail because Tidal wasn't resolved
        await Assert.ThrowsAsync<NotSupportedException>(
            () => service.DownloadFullPlaylistAsync("pl-tidal-99999"));
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithAllProvidersRegistered_RoutesToCorrectService()
    {
        // Arrange - all three providers registered, request Tidal
        var deezerService = new FakeDeezerMetadataService();
        var qobuzService = new FakeQobuzMetadataService();
        var tidalService = new FakeTidalMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Tidal Playlist", ExternalId = "99999" },
            TracksToReturn = new List<Song>()
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[]
        {
            deezerService, qobuzService, tidalService
        });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-tidal-99999");
        
        // Assert - only Tidal should have been called
        Assert.Equal(0, deezerService.GetPlaylistCallCount);
        Assert.Equal(0, qobuzService.GetPlaylistCallCount);
        Assert.Equal(1, tidalService.GetPlaylistCallCount);
    }

    #endregion

    #region Track Playlist Cache Tests

    [Fact]
    public void AddTrackToPlaylistCache_StoresTrackCorrectly()
    {
        // Arrange
        var service = CreateService();
        var trackId = "ext-deezer-12345";
        var playlistId = "pl-deezer-67890";
        
        // Act
        service.AddTrackToPlaylistCache(trackId, playlistId);
        
        // Assert
        var result = service.GetPlaylistIdForTrack(trackId);
        Assert.Equal(playlistId, result);
    }

    [Fact]
    public void GetPlaylistIdForTrack_WithNonExistentTrack_ReturnsNull()
    {
        // Arrange
        var service = CreateService();
        
        // Act
        var result = service.GetPlaylistIdForTrack("ext-deezer-nonexistent");
        
        // Assert
        Assert.Null(result);
    }

    [Fact]
    public void AddTrackToPlaylistCache_OverwritesExistingEntry()
    {
        // Arrange
        var service = CreateService();
        var trackId = "ext-deezer-12345";
        
        // Act
        service.AddTrackToPlaylistCache(trackId, "pl-deezer-first");
        service.AddTrackToPlaylistCache(trackId, "pl-deezer-second");
        
        // Assert - should have the latest value
        var result = service.GetPlaylistIdForTrack(trackId);
        Assert.Equal("pl-deezer-second", result);
    }

    [Fact]
    public void GetPlaylistIdForTrack_WithTidalTrack_ReturnsCorrectPlaylistId()
    {
        // Arrange
        var service = CreateService();
        var trackId = "ext-tidal-track-12345";
        var playlistId = "pl-tidal-67890";
        
        // Act
        service.AddTrackToPlaylistCache(trackId, playlistId);
        
        // Assert
        var result = service.GetPlaylistIdForTrack(trackId);
        Assert.Equal(playlistId, result);
    }

    #endregion

    #region DownloadFullPlaylist Integration Tests

    [Fact]
    public async Task DownloadFullPlaylist_WithInvalidPlaylistId_ReturnsEarly()
    {
        // Arrange
        var deezerService = new FakeDeezerMetadataService();
        var service = CreateService(metadataServices: new IMusicMetadataService[] { deezerService });
        
        // Act - should not throw, just return early
        await service.DownloadFullPlaylistAsync("not-a-playlist-id");
        
        // Assert - no metadata service should have been called
        Assert.Equal(0, deezerService.GetPlaylistCallCount);
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithNullPlaylist_ReturnsEarly()
    {
        // Arrange
        var deezerService = new FakeDeezerMetadataService
        {
            PlaylistToReturn = null // playlist not found
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[] { deezerService });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-deezer-12345");
        
        // Assert
        Assert.Equal(1, deezerService.GetPlaylistCallCount);
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithEmptyTracks_ReturnsEarly()
    {
        // Arrange
        var deezerService = new FakeDeezerMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Empty Playlist", ExternalId = "12345" },
            TracksToReturn = new List<Song>()
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[] { deezerService });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-deezer-12345");
        
        // Assert
        Assert.Equal(1, deezerService.GetPlaylistCallCount);
    }

    [Fact]
    public async Task DownloadFullPlaylist_WithDeezerProvider_PassesCorrectProviderAndId()
    {
        // Arrange
        var deezerService = new FakeDeezerMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Test", ExternalId = "12345" },
            TracksToReturn = new List<Song>()
        };
        var service = CreateService(metadataServices: new IMusicMetadataService[] { deezerService });
        
        // Act
        await service.DownloadFullPlaylistAsync("pl-deezer-12345");
        
        // Assert - verify correct provider and ID were passed
        Assert.Equal("deezer", deezerService.LastPlaylistProvider);
        Assert.Equal("12345", deezerService.LastPlaylistExternalId);
    }

    #endregion

    #region Audiobooks in M3U files

    /// <summary>
    /// Fake Deezer download service - GetType().Name contains "Deezer". Serves fixed paths per track.
    /// </summary>
    private class FakeDeezerDownloadService : IDownloadService
    {
        public Dictionary<string, string> Paths { get; } = new();

        public Task<string> DownloadSongAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
            => Task.FromResult(Paths[externalId]);
        public Task<string> DownloadSongToPermanentAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
            => Task.FromResult(Paths[externalId]);
        public Task<string?> GetLocalPathIfExistsAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
            => Task.FromResult(Paths.GetValueOrDefault(externalId));
        public Task<(Stream Stream, string FilePath)> DownloadAndStreamAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public void UpgradeQualityInBackground(string externalProvider, string externalId) { }
        public void DownloadRemainingAlbumTracksInBackground(string externalProvider, string albumExternalId, string excludeTrackExternalId) { }
        public void DownloadFullAlbumInBackground(string externalProvider, string albumExternalId) { }
        public void DownloadFullAlbumInBackgroundToPermanent(string externalProvider, string albumExternalId) { }
        public DownloadInfo? GetDownloadStatus(string songId) => null;
        public Task<bool> PermanentizeCachedSongAsync(string externalProvider, string externalId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<bool> IsAvailableAsync() => Task.FromResult(true);
        public Task<string> DownloadTrackToFolderAsync(string externalProvider, Song song, string folder, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static Song PlaylistTrack(string id, string title) =>
        new() { ExternalProvider = "deezer", ExternalId = id, Title = title, Artist = "Artist", Duration = 60 };

    private static string CreateFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    /// <summary>
    /// A playlist with a music track in the library and an audiobook track that is only ever in the cache.
    /// </summary>
    private (PlaylistSyncService Service, Song Music, string MusicPath, string AudiobookPath) CreateMixedPlaylist(StorageMode storageMode)
    {
        var musicPath = CreateFile(Path.Combine(_tempDir, "Artist", "Album", "01 - Song.flac"));
        var audiobookPath = CreateFile(Path.Combine(_cacheDir, "Narrator", "Folge 1", "01 - Kapitel 1.flac"));
        var music = PlaylistTrack("1", "Song");
        var metadata = new FakeDeezerMetadataService
        {
            PlaylistToReturn = new ExternalPlaylist { Name = "Mix", ExternalId = "77" },
            TracksToReturn = [music, PlaylistTrack("2", "Kapitel 1")]
        };
        var downloads = new FakeDeezerDownloadService();
        downloads.Paths["1"] = musicPath;
        downloads.Paths["2"] = audiobookPath;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "Library:DownloadPath", _tempDir },
                { "Audiobooks:DownloadPath", Path.Combine(_tempDir, "audiobooks") }
            })
            .Build();
        var service = new PlaylistSyncService(
            new IMusicMetadataService[] { metadata },
            new IDownloadService[] { downloads },
            configuration,
            Options.Create(new SubsonicSettings { PlaylistsDirectory = "playlists", EnableExternalPlaylists = true, StorageMode = storageMode }),
            _mockLogger.Object);
        return (service, music, musicPath, audiobookPath);
    }

    private string ReadM3U() => File.ReadAllText(Path.Combine(_tempDir, "playlists", "Mix.m3u"));

    private string M3ULine(string path) => Path.GetRelativePath(Path.Combine(_tempDir, "playlists"), path).Replace('\\', '/');

    [Fact]
    public async Task DownloadFullPlaylist_PermanentModeWithAudiobooks_LeavesCachedAudiobookOutOfTheM3U()
    {
        var (service, _, musicPath, audiobookPath) = CreateMixedPlaylist(StorageMode.Permanent);

        await service.DownloadFullPlaylistAsync("pl-deezer-77");
        await service.StopCleanupAsync();

        var m3u = ReadM3U();
        Assert.Contains(M3ULine(musicPath), m3u);
        Assert.DoesNotContain(M3ULine(audiobookPath), m3u);
        Assert.DoesNotContain("Kapitel 1", m3u);
    }

    [Fact]
    public async Task AddTrackToM3U_PermanentModeWithAudiobooks_RebuildLeavesCachedAudiobookOut()
    {
        var (service, music, musicPath, audiobookPath) = CreateMixedPlaylist(StorageMode.Permanent);

        await service.AddTrackToM3UAsync("pl-deezer-77", music, musicPath);
        await service.StopCleanupAsync();

        var m3u = ReadM3U();
        Assert.Contains(M3ULine(musicPath), m3u);
        Assert.DoesNotContain(M3ULine(audiobookPath), m3u);
        Assert.DoesNotContain("Kapitel 1", m3u);
    }

    [Fact]
    public async Task AddTrackToM3U_CacheModeWithAudiobooks_KeepsCachedTracks()
    {
        // In Cache mode every track is a cache file: nothing changes there
        var (service, music, musicPath, audiobookPath) = CreateMixedPlaylist(StorageMode.Cache);

        await service.AddTrackToM3UAsync("pl-deezer-77", music, musicPath);
        await service.StopCleanupAsync();

        var m3u = ReadM3U();
        Assert.Contains(M3ULine(musicPath), m3u);
        Assert.Contains(M3ULine(audiobookPath), m3u);
    }

    #endregion
}
