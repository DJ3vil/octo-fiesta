using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

/// <summary>
/// Tracks of an audiobook album never go into the music library: no library file, no mapping,
/// no library scan, no album download. They are only ever played from the cache.
/// </summary>
public class BaseDownloadServiceAudiobookTests : IDisposable
{
    private const string Provider = "fake";
    private const string AlbumId = "album";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly byte[] FlacHeader = "fLaC"u8.ToArray().Concat(new byte[12]).ToArray();
    private static readonly List<int> AudiobookGenres = [457];
    private static readonly List<int> MusicGenres = [132];

    // Unique per test, so cache lookups by file name never find another test's files
    private readonly string _artist = "AudiobookTestArtist" + Guid.NewGuid().ToString("N");
    private readonly string _libraryPath = Path.Combine(Path.GetTempPath(), "octo-fiesta-audiobook-tests-" + Guid.NewGuid());
    private readonly string _cachePath = PathHelper.GetCachePath();
    private readonly Mock<ILocalLibraryService> _localLibrary = new();
    private readonly Mock<IMusicMetadataService> _metadata = new();
    private readonly TaskCompletionSource _albumLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<BaseDownloadService> _services = new();
    private readonly List<string> _cacheFiles = new();

    public BaseDownloadServiceAudiobookTests()
    {
        Directory.CreateDirectory(_libraryPath);
    }

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }
        foreach (var path in new[] { _libraryPath, Path.Combine(_cachePath, _artist) })
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        foreach (var file in _cacheFiles)
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task DownloadTrackToFolderAsync_WritesNumberedFile_WithTags()
    {
        var folder = Path.Combine(_libraryPath, ".laden", "album");
        var song = new Song { ExternalId = "1", Track = 3, Title = "Kapitel 03: Rüsselchens Rettung (Folge 133)", Album = "Folge 133: Rüsselchens Rettung", Artist = "Paw Patrol" };
        var service = CreateService();
        service.Payload = (".mp3", Mp3Frames());

        var path = await service.DownloadTrackToFolderAsync(Provider, song, folder).WaitAsync(Timeout);

        Assert.Equal(Path.Combine(folder, "03 - Kapitel 03_ Rüsselchens Rettung (Folge 133).mp3"), path);
        Assert.Equal([path], Directory.GetFileSystemEntries(folder));
        using var tagged = TagLib.File.Create(path);
        Assert.Equal(song.Title, tagged.Tag.Title);
        Assert.Equal(song.Album, tagged.Tag.Album);
        _localLibrary.Verify(l => l.RegisterDownloadedSongAsync(It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        _localLibrary.Verify(l => l.TriggerLibraryScanAsync(), Times.Never);
    }

    [Fact]
    public async Task DownloadTrackToFolderAsync_LeavesNoFileBehind_WhenTheDownloadFails()
    {
        var folder = Path.Combine(_libraryPath, ".laden", "album");
        var song = new Song { ExternalId = "1", Track = 1, Title = "Kapitel 1", Artist = "Paw Patrol" };
        var service = CreateService();
        service.FailWith = new HttpRequestException("provider down");

        await Assert.ThrowsAsync<HttpRequestException>(() => service.DownloadTrackToFolderAsync(Provider, song, folder));

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public async Task DownloadTrackToFolderAsync_LeavesNoFileBehind_WhenTheStreamBreaks()
    {
        var folder = Path.Combine(_libraryPath, ".laden", "album");
        var song = new Song { ExternalId = "1", Track = 1, Title = "Kapitel 1", Artist = "Paw Patrol" };
        var service = CreateService();
        service.BreakStream = true;

        await Assert.ThrowsAsync<IOException>(() => service.DownloadTrackToFolderAsync(Provider, song, folder));

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public async Task DownloadSongAsync_AudiobookTrack_GoesToCache_NotLibrary()
    {
        SetupAlbum(AudiobookGenres, "111");
        var service = CreateService();

        var path = await service.DownloadSongAsync(Provider, "111").WaitAsync(Timeout);

        Assert.StartsWith(_cachePath, path);
        AssertNothingInTheLibrary();
    }

    [Theory]
    [InlineData(StorageMode.Permanent)]
    [InlineData(StorageMode.Cache)]
    public async Task DownloadSongToPermanentAsync_AudiobookTrack_NeverLandsInTheLibrary(StorageMode storageMode)
    {
        // Star and playlist downloads ask for the library; the controller does not download starred
        // audiobooks at all, this guards every other caller
        SetupAlbum(AudiobookGenres, "111");
        var service = CreateService(storageMode);

        var path = await service.DownloadSongToPermanentAsync(Provider, "111").WaitAsync(Timeout);

        Assert.StartsWith(_cachePath, path);
        AssertNothingInTheLibrary();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadAndStreamAsync_AudiobookTrack_GoesToCache_NotLibrary(bool streamWhileDownloading)
    {
        SetupAlbum(AudiobookGenres, "111");
        var service = CreateService(streamWhileDownloading: streamWhileDownloading);

        var (stream, path) = await service.DownloadAndStreamAsync(Provider, "111").WaitAsync(Timeout);
        await stream.DisposeAsync();

        Assert.StartsWith(_cachePath, path);
        AssertNothingInTheLibrary();
    }

    [Fact]
    public async Task DownloadSongAsync_AudiobookTrack_DoesNotDownloadTheRestOfTheAlbum()
    {
        SetupAlbum(AudiobookGenres, "111", "222");
        var service = CreateService(downloadMode: DownloadMode.Album);

        await service.DownloadSongAsync(Provider, "111").WaitAsync(Timeout);
        await Task.Delay(300);

        Assert.Equal(["111"], service.RequestedTracks);
        Assert.Null(service.GetDownloadStatus($"ext-{Provider}-222"));
    }

    [Fact]
    public async Task DownloadFullAlbumInBackgroundToPermanent_AudiobookAlbum_DownloadsNothing()
    {
        SetupAlbum(AudiobookGenres, "111", "222");
        var service = CreateService(StorageMode.Cache);

        service.DownloadFullAlbumInBackgroundToPermanent(Provider, AlbumId);
        await _albumLoaded.Task.WaitAsync(Timeout);
        await Task.Delay(300);

        Assert.Empty(service.RequestedTracks);
        AssertNothingInTheLibrary();
    }

    [Fact]
    public async Task DownloadFullAlbumInBackground_AudiobookAlbum_DownloadsNothing()
    {
        SetupAlbum(AudiobookGenres, "111", "222");
        var service = CreateService();

        service.DownloadFullAlbumInBackground(Provider, AlbumId);
        await _albumLoaded.Task.WaitAsync(Timeout);
        await Task.Delay(300);

        Assert.Empty(service.RequestedTracks);
        AssertNothingInTheLibrary();
    }

    [Fact]
    public async Task PermanentizeCachedSongAsync_AudiobookTrack_StaysInTheCache()
    {
        var trackId = "cached" + Guid.NewGuid().ToString("N");
        SetupAlbum(AudiobookGenres, trackId);
        Directory.CreateDirectory(_cachePath);
        var cachedPath = Path.Combine(_cachePath, $"{Provider}_{trackId}.flac");
        await File.WriteAllBytesAsync(cachedPath, FlacHeader);
        _cacheFiles.Add(cachedPath);
        var service = CreateService(StorageMode.Cache);

        var permanentized = await service.PermanentizeCachedSongAsync(Provider, trackId).WaitAsync(Timeout);

        Assert.False(permanentized);
        Assert.True(File.Exists(cachedPath));
        AssertNothingInTheLibrary();
    }

    [Fact]
    public async Task DownloadSongToPermanentAsync_WhileTheAudiobookPlays_SharesItsCachedDownload()
    {
        SetupAlbum(AudiobookGenres, "111");
        var service = CreateService(streamWhileDownloading: true);
        service.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var playback = service.DownloadAndStreamAsync(Provider, "111");
        await WaitUntilAsync(() => service.RequestedTracks.Contains("111"));
        var starred = service.DownloadSongToPermanentAsync(Provider, "111");
        await Task.Delay(100);
        service.Gate.SetResult();

        var (stream, playedPath) = await playback.WaitAsync(Timeout);
        await stream.DisposeAsync();
        var starredPath = await starred.WaitAsync(Timeout);

        Assert.Single(service.RequestedTracks);
        Assert.Equal(playedPath, starredPath);
        Assert.StartsWith(_cachePath, starredPath);
        AssertNothingInTheLibrary();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadSongAsync_PlaylistM3U_LeavesOutAudiobookTracks(bool audiobook)
    {
        SetupAlbum(audiobook ? AudiobookGenres : MusicGenres, "111");
        var config = CreateConfiguration(audiobooks: true);
        var playlistSync = new PlaylistSyncService(
            Array.Empty<IMusicMetadataService>(),
            Array.Empty<IDownloadService>(),
            config,
            Options.Create(new SubsonicSettings()),
            NullLogger<PlaylistSyncService>.Instance);
        playlistSync.AddTrackToPlaylistCache($"ext-{Provider}-111", "pl-deezer-1");
        var serviceProvider = new Mock<IServiceProvider>();
        serviceProvider.Setup(x => x.GetService(typeof(PlaylistSyncService))).Returns(playlistSync);
        var logger = new ListLogger();
        var service = CreateService(serviceProvider: serviceProvider.Object, logger: logger);

        try
        {
            await service.DownloadSongAsync(Provider, "111").WaitAsync(Timeout);
        }
        finally
        {
            await playlistSync.StopCleanupAsync();
        }

        Assert.Equal(!audiobook, logger.Messages.Any(m => m.Contains("adding to M3U")));
    }

    [Fact]
    public async Task DownloadSongAsync_MusicTrack_Unchanged_WhenAudiobooksEnabled()
    {
        SetupAlbum(MusicGenres, "111");
        var service = CreateService();

        var path = await service.DownloadSongAsync(Provider, "111").WaitAsync(Timeout);

        Assert.StartsWith(_libraryPath, path);
        _localLibrary.Verify(l => l.RegisterDownloadedSongAsync(It.IsAny<Song>(), path, It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData("deezer", 1)]
    [InlineData(Provider, 0)]
    public async Task DownloadSongAsync_SongWithoutGenres_IsMusic_AndOnlyDeezerWarns(string provider, int warnings)
    {
        _metadata
            .Setup(x => x.GetSongAsync(provider, "111"))
            .ReturnsAsync(() => new Song
            {
                ExternalProvider = provider, ExternalId = "111", Title = $"Track 111 {_artist}", Artist = _artist,
                AlbumArtist = _artist, Album = "Album", Track = 1
            });
        var logger = new ListLogger();
        var service = CreateService(logger: logger, provider: provider);

        var path = await service.DownloadSongAsync(provider, "111").WaitAsync(Timeout);

        Assert.StartsWith(_libraryPath, path);
        Assert.Equal(warnings, logger.Messages.Count(m => m.Contains("has no genres")));
    }

    [Fact]
    public async Task DownloadSongAsync_AudiobookTrack_GoesToLibrary_WhenFeatureOff()
    {
        SetupAlbum(AudiobookGenres, "111");
        var service = CreateService(audiobooks: false);

        var path = await service.DownloadSongAsync(Provider, "111").WaitAsync(Timeout);

        Assert.StartsWith(_libraryPath, path);
        _localLibrary.Verify(l => l.RegisterDownloadedSongAsync(It.IsAny<Song>(), path, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task DownloadSongAsync_MetadataLookupFails_BehavesAsBefore()
    {
        var existing = SetupTrackOnDiskWithoutMetadata("111");
        var service = CreateService();

        var path = await service.DownloadSongAsync(Provider, "111").WaitAsync(Timeout);

        Assert.Equal(existing, path);
        Assert.Empty(service.RequestedTracks);
    }

    [Fact]
    public async Task DownloadAndStreamAsync_MetadataLookupFails_BehavesAsBefore()
    {
        var existing = SetupTrackOnDiskWithoutMetadata("111");
        var service = CreateService(streamWhileDownloading: true);

        var (stream, path) = await service.DownloadAndStreamAsync(Provider, "111").WaitAsync(Timeout);
        await stream.DisposeAsync();

        Assert.Equal(existing, path);
        Assert.Empty(service.RequestedTracks);
    }

    /// <summary>
    /// A track already in the library while the provider's metadata cannot be reached: the
    /// audiobook check fails, and the track is treated as music.
    /// </summary>
    private string SetupTrackOnDiskWithoutMetadata(string id)
    {
        var existing = Path.Combine(_libraryPath, _artist, "Album", $"01 - Track {id}.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllBytes(existing, FlacHeader);
        _localLibrary
            .Setup(x => x.GetMappingForExternalSongAsync(Provider, id))
            .ReturnsAsync(new LocalSongMapping { ExternalProvider = Provider, ExternalId = id, LocalPath = existing, DownloadedQuality = "FLAC" });
        _metadata
            .Setup(x => x.GetSongAsync(Provider, id))
            .ThrowsAsync(new HttpRequestException("metadata service unreachable"));
        return existing;
    }

    /// <summary>A few silent MPEG-1 Layer III frames, enough for TagLib to open and tag the file.</summary>
    private static byte[] Mp3Frames()
    {
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        return Enumerable.Range(0, 20).SelectMany(_ => frame).ToArray();
    }

    private void AssertNothingInTheLibrary()
    {
        _localLibrary.Verify(l => l.RegisterDownloadedSongAsync(It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        _localLibrary.Verify(l => l.TriggerLibraryScanAsync(), Times.Never);
        Assert.Empty(Directory.GetFiles(_libraryPath, "*", SearchOption.AllDirectories));
    }

    /// <summary>
    /// An album whose tracks inherit its genres, like the provider's full album listing. Every
    /// lookup returns fresh objects, as the download service may change the ones it gets.
    /// </summary>
    private void SetupAlbum(List<int> genreIds, params string[] trackIds)
    {
        Song Track(string id) => new()
        {
            ExternalProvider = Provider,
            ExternalId = id,
            Title = $"Chapter {id} {_artist}",
            Artist = _artist,
            AlbumArtist = _artist,
            Album = "Folge 1",
            AlbumId = AlbumId,
            Track = Array.IndexOf(trackIds, id) + 1,
            GenreIds = genreIds.ToList()
        };

        _metadata
            .Setup(x => x.GetAlbumAsync(Provider, AlbumId))
            .Callback(() => _albumLoaded.TrySetResult())
            .ReturnsAsync(() => new Album
            {
                Id = AlbumId,
                Title = "Folge 1",
                Artist = _artist,
                GenreIds = genreIds.ToList(),
                Songs = trackIds.Select(Track).ToList()
            });
        foreach (var id in trackIds)
        {
            _metadata
                .Setup(x => x.GetSongAsync(Provider, id))
                .ReturnsAsync(() => Track(id));
        }
    }

    private IConfiguration CreateConfiguration(bool audiobooks)
    {
        var values = new Dictionary<string, string?> { ["Library:DownloadPath"] = _libraryPath };
        if (audiobooks)
        {
            values["Audiobooks:DownloadPath"] = Path.Combine(_libraryPath, "audiobooks-unused");
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private FakeDownloadService CreateService(
        StorageMode storageMode = StorageMode.Permanent,
        bool audiobooks = true,
        DownloadMode downloadMode = DownloadMode.Track,
        bool streamWhileDownloading = false,
        IServiceProvider? serviceProvider = null,
        ILogger? logger = null,
        string provider = Provider)
    {
        var service = new FakeDownloadService(
            new Mock<IHttpClientFactory>().Object,
            CreateConfiguration(audiobooks),
            _localLibrary.Object,
            _metadata.Object,
            new SubsonicSettings
            {
                StorageMode = storageMode,
                DownloadMode = downloadMode,
                StreamWhileDownloading = streamWhileDownloading
            },
            serviceProvider ?? new Mock<IServiceProvider>().Object,
            logger ?? NullLogger.Instance)
        {
            Name = provider
        };
        _services.Add(service);
        return service;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time");
            }
            await Task.Delay(10);
        }
    }

    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class FakeDownloadService : BaseDownloadService
    {
        public ConcurrentQueue<string> RequestedTracks { get; } = new();

        /// <summary>When set, provider downloads wait for it before sending any bytes.</summary>
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>When set, provider downloads throw it.</summary>
        public Exception? FailWith { get; set; }

        /// <summary>When set, the provider stream fails after its first bytes.</summary>
        public bool BreakStream { get; set; }

        /// <summary>When set, the provider delivers this file (extension, bytes) instead of the FLAC header.</summary>
        public (string Extension, byte[] Bytes)? Payload { get; set; }

        /// <summary>The provider it stands in for.</summary>
        public string Name { get; init; } = Provider;

        protected override string ProviderName => Name;

        public FakeDownloadService(
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILocalLibraryService localLibraryService,
            IMusicMetadataService metadataService,
            SubsonicSettings subsonicSettings,
            IServiceProvider serviceProvider,
            ILogger logger)
            : base(httpClientFactory, configuration, localLibraryService, metadataService, subsonicSettings, serviceProvider, logger)
        {
        }

        public override Task<bool> IsAvailableAsync() => Task.FromResult(true);

        protected override string? ExtractExternalIdFromAlbumId(string albumId) => albumId;

        protected override string? GetTargetQuality() => null;

        protected override async Task<DownloadResult> DownloadTrackAsync(string trackId, Song song, CancellationToken cancellationToken)
        {
            RequestedTracks.Enqueue(trackId);
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            if (FailWith != null)
            {
                throw FailWith;
            }
            var (extension, bytes) = Payload ?? (".flac", FlacHeader);
            Stream stream = BreakStream ? new BrokenStream(bytes) : new MemoryStream(bytes.ToArray());
            return new DownloadResult(stream, extension, "FLAC");
        }
    }

    /// <summary>Delivers its bytes, then fails like a dropped connection.</summary>
    private sealed class BrokenStream(byte[] bytes) : MemoryStream(bytes.ToArray())
    {
        public override int Read(byte[] buffer, int offset, int count) => Fail(base.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Fail(base.Read(buffer));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Fail(base.Read(buffer.Span)));

        private static int Fail(int read) => read > 0 ? read : throw new IOException("connection reset");
    }
}
