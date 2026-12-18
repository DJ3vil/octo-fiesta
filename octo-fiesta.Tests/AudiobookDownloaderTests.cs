using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Audiobooks;

namespace octo_fiesta.Tests;

public class AudiobookDownloaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "abdl-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly TestTime _time = new(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
    private readonly AudiobookWishlistStore _store;
    private readonly Mock<IDownloadService> _download = new();
    private readonly Mock<IMusicMetadataService> _metadata = new();
    private readonly AudiobookDownloader _downloader;
    private int _downloadCalls;
    private int _failOnCall;
    private Func<Task>? _onDownload;

    public AudiobookDownloaderTests()
    {
        _root = Path.Combine(_dir, "hoerspiele");
        Directory.CreateDirectory(_root);
        _store = new AudiobookWishlistStore(Path.Combine(_dir, "wishes.json"), _time);

        _metadata.Setup(m => m.GetAlbumAsync("deezer", "633218621"))
            .ReturnsAsync(() => NewAlbum("633218621", 4));
        _download.Setup(d => d.DownloadTrackToFolderAsync("deezer", It.IsAny<Song>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, Song song, string folder, CancellationToken _) =>
            {
                var call = Interlocked.Increment(ref _downloadCalls);
                if (_onDownload != null) await _onDownload();
                if (call == _failOnCall) throw new IOException("boom");
                var path = Path.Combine(folder, $"{song.Track:D2} - {song.Title}.mp3");
                await File.WriteAllTextAsync(path, "x");
                return path;
            });

        _downloader = new TestDownloader(this, _store, _download.Object, _metadata.Object,
            Options.Create(new AudiobookSettings { DownloadPath = _root }),
            NullLogger<AudiobookDownloader>.Instance);
    }

    private sealed class TestDownloader(AudiobookDownloaderTests t, AudiobookWishlistStore store, IDownloadService dl,
        IMusicMetadataService md, IOptions<AudiobookSettings> o, Microsoft.Extensions.Logging.ILogger<AudiobookDownloader> log)
        : AudiobookDownloader(store, dl, md, o, log)
    {
        protected override void MoveDirectory(string source, string destination)
        {
            if (t._failFirstMove) { t._failFirstMove = false; throw new IOException("cross-device"); }
            base.MoveDirectory(source, destination);
        }

        protected override void CopyFile(string source, string destination)
        {
            if (++t._copyCalls == t._failCopyOn) throw new IOException("copy failed");
            base.CopyFile(source, destination);
        }
    }

    private bool _failFirstMove;
    private int _copyCalls;
    private int _failCopyOn;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Album NewAlbum(string id, int songs) => new()
    {
        Id = "ext-deezer-album-" + id, ExternalProvider = "deezer", ExternalId = id,
        Title = "Folge 133: Rüsselchens Rettung", Artist = "Paw Patrol",
        // Deliberately unordered to prove the sorting
        Songs = Enumerable.Range(1, songs).Reverse().Select(i => new Song
        {
            ExternalId = i.ToString(), Title = "Kapitel " + i, Track = i, DiscNumber = 1
        }).ToList()
    };

    private void Wish(string owner, string album = "633218621") => _store.Add(new AudiobookWish
    {
        Owner = owner, Provider = "deezer", AlbumId = album, Title = "Folge 133: Rüsselchens Rettung",
        Artist = "Paw Patrol", FirstSongId = "1", Duration = 100,
        AddedUtc = _time.Now.UtcDateTime, NextAttemptUtc = _time.Now.UtcDateTime
    });

    private string Target => Path.Combine(_root, "Paw Patrol", "Paw Patrol", "133 - Rüsselchens Rettung");
    private string Work => Path.Combine(_root, ".laden", "633218621");

    [Fact]
    public async Task ProcessNext_DownloadsAllChapters_AndMovesFolderIntoPlace()
    {
        Wish("tggl");

        Assert.True(await _downloader.ProcessNextAsync(default));

        Assert.Equal(4, Directory.GetFiles(Target).Length);
        Assert.False(Directory.Exists(Work));
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task ProcessNext_NumbersChaptersByPosition_AcrossDiscs()
    {
        var album = NewAlbum("633218621", 4);
        album.Songs[0].DiscNumber = 2; // was track 4 -> now on disc 2
        album.Songs[3].DiscNumber = 2; // was track 1 -> now on disc 2
        _metadata.Setup(m => m.GetAlbumAsync("deezer", "633218621")).ReturnsAsync(album);
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        var names = Directory.GetFiles(Target).Select(Path.GetFileName).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "01 - Kapitel 2.mp3", "02 - Kapitel 3.mp3", "03 - Kapitel 1.mp3", "04 - Kapitel 4.mp3" }, names);
    }

    [Fact]
    public async Task ProcessNext_ChaptersAppearOnlyWhenComplete()
    {
        _failOnCall = 3;
        Wish("tggl");

        Assert.True(await _downloader.ProcessNextAsync(default));

        Assert.False(Directory.Exists(Target));
        Assert.False(Directory.Exists(Work));
        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal(WishState.Waiting, wish.State);
        Assert.Equal(1, wish.Attempts);
        Assert.Contains("boom", wish.Error);
    }

    [Fact]
    public async Task ProcessNext_ExistingFolder_CountsAsDone_WithoutDownloading()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "01 - Alt.mp3"), "x");
        Wish("tggl");

        Assert.True(await _downloader.ProcessNextAsync(default));

        Assert.Equal(0, _downloadCalls);
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task ProcessNext_ExistingEmptyFolder_IsFilled()
    {
        Directory.CreateDirectory(Target);
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        Assert.Equal(4, Directory.GetFiles(Target).Length);
        Assert.False(Directory.Exists(Work));
    }

    [Fact]
    public async Task ProcessNext_SameAlbumWishedByTwoUsers_DownloadsOnce_AndClearsBoth()
    {
        Wish("tggl");
        Wish("anna");

        Assert.True(await _downloader.ProcessNextAsync(default));
        Assert.False(await _downloader.ProcessNextAsync(default));

        Assert.Equal(4, _downloadCalls);
        Assert.Empty(_store.For("tggl"));
        Assert.Empty(_store.For("anna"));
    }

    [Fact]
    public async Task ProcessNext_LeftoverWorkFolderFromRestart_IsReplaced()
    {
        Directory.CreateDirectory(Work);
        File.WriteAllText(Path.Combine(Work, "99 - Altlast.mp3"), "x");
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        var files = Directory.GetFiles(Target).Select(Path.GetFileName).ToList();
        Assert.Equal(4, files.Count);
        Assert.DoesNotContain("99 - Altlast.mp3", files);
    }

    [Fact]
    public async Task ProcessNext_ReturnsFalse_WhenNothingIsDue()
    {
        Assert.False(await _downloader.ProcessNextAsync(default));
    }

    [Fact]
    public async Task ProcessNext_AlbumNotFound_MarksFailed()
    {
        _metadata.Setup(m => m.GetAlbumAsync("deezer", "633218621")).ReturnsAsync((Album?)null);
        Wish("tggl");

        Assert.True(await _downloader.ProcessNextAsync(default));

        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal(1, wish.Attempts);
        Assert.Equal("album not found", wish.Error);
    }

    [Fact]
    public async Task ProcessNext_Cancelled_LeavesWishForRestart_AndNoWorkFolder()
    {
        using var cts = new CancellationTokenSource();
        _onDownload = () => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
        Wish("tggl");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _downloader.ProcessNextAsync(cts.Token));

        Assert.False(Directory.Exists(Work));
        Assert.False(Directory.Exists(Target));
        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal(WishState.Downloading, wish.State);
        Assert.Equal(0, wish.Attempts);

        _store.ResetInterrupted();
        Assert.Equal(WishState.Waiting, Assert.Single(_store.For("tggl")).State);
    }

    [Fact]
    public async Task ProcessNext_LongErrorMessage_IsShortened()
    {
        _onDownload = () => throw new InvalidOperationException(new string('x', 500));
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        Assert.True(Assert.Single(_store.For("tggl")).Error!.Length <= 200);
    }

    private string Partial => Path.Combine(_root, "Paw Patrol", "Paw Patrol", ".133 - Rüsselchens Rettung.partial");

    [Fact]
    public async Task ProcessNext_MoveFailsWithIOException_FallsBackToCopyAndRename()
    {
        _failFirstMove = true;
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        Assert.Equal(4, Directory.GetFiles(Target).Length);
        Assert.False(Directory.Exists(Partial));
        Assert.False(Directory.Exists(Work));
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task ProcessNext_FallbackCopyFailsInTheMiddle_LeavesNoTargetNorSibling()
    {
        _failFirstMove = true;
        _failCopyOn = 3;
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        Assert.False(Directory.Exists(Target));
        Assert.False(Directory.Exists(Partial));
        Assert.False(Directory.Exists(Work));
        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal(WishState.Waiting, wish.State);
        Assert.Equal(1, wish.Attempts);
    }

    [Fact]
    public async Task ProcessNext_ExistingTargetWithoutAudio_KeepsExtraFiles()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "cover.jpg"), "img");
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        Assert.Equal(5, Directory.GetFiles(Target).Length);
        Assert.True(File.Exists(Path.Combine(Target, "cover.jpg")));
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task ProcessNext_ErrorWithUrl_StoresNoUrl()
    {
        _onDownload = () => throw new HttpRequestException("GET https://cdn.example/a.mp3?token=SECRET failed");
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        var error = Assert.Single(_store.For("tggl")).Error!;
        Assert.DoesNotContain("SECRET", error);
        Assert.Contains("<url>", error);
    }

    [Fact]
    public async Task ProcessNext_AlbumWithoutSongs_FailsWithoutCreatingTarget()
    {
        _metadata.Setup(m => m.GetAlbumAsync("deezer", "633218621")).ReturnsAsync(NewAlbum("633218621", 0));
        Wish("tggl");

        await _downloader.ProcessNextAsync(default);

        Assert.False(Directory.Exists(Target));
        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal("album has no chapters", wish.Error);
        Assert.Equal(1, wish.Attempts);
    }

    [Fact]
    public async Task ProcessNext_NonNumericAlbumId_FailsWithoutTouchingFileSystem()
    {
        Wish("tggl", "../evil");

        Assert.True(await _downloader.ProcessNextAsync(default));

        Assert.Equal("invalid album id", Assert.Single(_store.For("tggl")).Error);
        Assert.False(Directory.Exists(Path.Combine(_root, ".laden")));
        _metadata.Verify(m => m.GetAlbumAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
