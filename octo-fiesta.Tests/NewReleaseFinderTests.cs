using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Services;
using octo_fiesta.Services.Home;

namespace octo_fiesta.Tests;

public class NewReleaseFinderTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);
    private readonly Mock<IMusicMetadataService> _metadata = new();
    private readonly HashSet<string> _library = new();

    private NewReleaseFinder Finder() => new(_metadata.Object, NullLogger<NewReleaseFinder>.Instance);

    private Task<List<Album>?> Find(params string[] artists) =>
        Finder().FindAsync(artists, _library, Today, 180, 10, CancellationToken.None);

    private void ArtistOnDeezer(string name, string id, params Album[] albums)
    {
        _metadata.Setup(m => m.SearchArtistsAsync(name, 5)).ReturnsAsync(new List<Artist>
        {
            new() { Id = $"ext-deezer-artist-{id}", Name = name, ExternalProvider = "deezer", ExternalId = id }
        });
        _metadata.Setup(m => m.GetArtistAlbumsAsync("deezer", id)).ReturnsAsync(albums.ToList());
    }

    private static Album Rel(string id, string title, string type, string date, bool? explicitFlag = null,
        string artist = "") => new()
    {
        Id = $"ext-deezer-album-{id}",
        ExternalProvider = "deezer",
        ExternalId = id,
        Title = title,
        Artist = artist,
        ReleaseType = type,
        ReleaseDate = DateOnly.Parse(date),
        IsExplicit = explicitFlag,
    };

    [Fact]
    public async Task Find_KeepsAlbumsEpsAndSinglesOfTheLastDays()
    {
        ArtistOnDeezer("Poppy", "1",
            Rel("a", "Album", "album", "2026-12-01"),
            Rel("b", "Ep", "EP", "2026-07-01"),
            Rel("c", "Old Single", "single", "2026-06-01"),
            Rel("d", "Compilation", "compile", "2026-12-10"),
            Rel("e", "Future", "album", "2026-12-25"));

        var result = await Find("Poppy");

        Assert.Equal(new[] { "Album", "Ep" }, result!.Select(a => a.Title));
    }

    [Fact]
    public async Task Find_SkipsArtistWithoutExactMatch()
    {
        _metadata.Setup(m => m.SearchArtistsAsync("Avril Lavigne", 5)).ReturnsAsync(new List<Artist>
        {
            new() { Id = "ext-deezer-artist-9", Name = "Avril Lavigne Tribute", ExternalId = "9" }
        });

        var result = await Find("Avril Lavigne");

        Assert.Empty(result!);
        _metadata.Verify(m => m.GetArtistAlbumsAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Find_MatchesNormalizedNames()
    {
        _metadata.Setup(m => m.SearchArtistsAsync("BABYMETAL", 5)).ReturnsAsync(new List<Artist>
        {
            new() { Id = "ext-deezer-artist-5", Name = "Babymetal", ExternalId = "5" }
        });
        _metadata.Setup(m => m.GetArtistAlbumsAsync("deezer", "5"))
            .ReturnsAsync(new List<Album> { Rel("x", "Metal Forth", "album", "2026-11-01") });

        var result = await Find("BABYMETAL");

        var album = Assert.Single(result!);
        Assert.Equal("Babymetal", album.Artist);
    }

    [Fact]
    public async Task Find_DropsWhatTheLibraryHas()
    {
        ArtistOnDeezer("Linkin Park", "7",
            Rel("f", "From Zero", "album", "2026-11-14"),
            Rel("g", "Other", "album", "2026-11-15"));
        _library.Add(HomeLibraryReader.AlbumKey("Linkin Park", "From Zero"));

        var result = await Find("Linkin Park");

        Assert.Equal(new[] { "Other" }, result!.Select(a => a.Title));
    }

    [Fact]
    public async Task Find_KeepsOneVersionPerTitle_PreferringExplicit()
    {
        ArtistOnDeezer("Bad Omens", "8",
            Rel("clean", "Hey Kid", "single", "2026-12-01", false),
            Rel("expl", "Hey Kid", "single", "2026-12-01", true));

        var result = await Find("Bad Omens");

        Assert.Equal("ext-deezer-album-expl", Assert.Single(result!).Id);
    }

    [Fact]
    public async Task Find_SortsNewestFirstAndCaps()
    {
        ArtistOnDeezer("Poppy", "1",
            Rel("1", "A", "album", "2026-10-01"),
            Rel("2", "B", "album", "2026-12-10"),
            Rel("3", "C", "album", "2026-11-01"),
            Rel("4", "D", "album", "2026-12-15"),
            Rel("5", "E", "album", "2026-09-01"));

        var result = await Finder().FindAsync(["Poppy"], _library, Today, 180, 3, CancellationToken.None);

        Assert.Equal(new[] { "D", "B", "C" }, result!.Select(a => a.Title));
    }

    [Fact]
    public async Task Find_FillsArtistAndSongCount()
    {
        ArtistOnDeezer("Poppy", "123", Rel("z", "New", "album", "2026-12-01"));
        _metadata.Setup(m => m.GetAlbumAsync("deezer", "z")).ReturnsAsync(new Album
        {
            Songs = Enumerable.Range(0, 12).Select(i => new Song { Title = $"T{i}" }).ToList()
        });

        var result = await Find("Poppy");

        var album = Assert.Single(result!);
        Assert.Equal("Poppy", album.Artist);
        Assert.Equal("ext-deezer-artist-123", album.ArtistId);
        Assert.Equal(12, album.SongCount);
    }

    [Fact]
    public async Task Find_DeezerFindsNoArtistAtAll_IsNull()
    {
        _metadata.Setup(m => m.SearchArtistsAsync(It.IsAny<string>(), 5)).ReturnsAsync(new List<Artist>());

        Assert.Null(await Find("A", "B", "C"));
    }

    [Fact]
    public async Task Find_NoFoundArtistHasAnyAlbum_IsNull()
    {
        // Deezer finds the artists but answers every album list empty (quota, partial outage)
        ArtistOnDeezer("A", "1");
        ArtistOnDeezer("B", "2");
        ArtistOnDeezer("C", "3");

        Assert.Null(await Find("A", "B", "C"));
    }

    [Fact]
    public async Task Find_OnlyOldAlbums_IsEmptyNotNull()
    {
        ArtistOnDeezer("A", "1", Rel("old", "Old Album", "album", "2025-01-01"));
        ArtistOnDeezer("B", "2");
        ArtistOnDeezer("C", "3");

        var result = await Find("A", "B", "C");

        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task Find_OneArtistThrows_OthersStillCount()
    {
        _metadata.Setup(m => m.SearchArtistsAsync("Broken", 5)).ThrowsAsync(new HttpRequestException("secret"));
        ArtistOnDeezer("Poppy", "1", Rel("a", "Album", "album", "2026-12-01"));
        ArtistOnDeezer("Muse", "2");
        _metadata.Setup(m => m.SearchArtistsAsync("Nobody", 5)).ReturnsAsync(new List<Artist>());

        var result = await Find("Broken", "Poppy", "Muse", "Nobody");

        Assert.Equal("Album", Assert.Single(result!).Title);
    }

    [Fact]
    public async Task Find_TimeoutOfOneArtist_IsSkipped()
    {
        _metadata.Setup(m => m.SearchArtistsAsync("Slow", 5)).ReturnsAsync(new List<Artist>
        {
            new() { Id = "ext-deezer-artist-3", Name = "Slow", ExternalId = "3" }
        });
        _metadata.Setup(m => m.GetArtistAlbumsAsync("deezer", "3")).ThrowsAsync(new TaskCanceledException());
        ArtistOnDeezer("Poppy", "1", Rel("a", "Album", "album", "2026-12-01"));

        var result = await Find("Slow", "Poppy");

        Assert.Equal("Album", Assert.Single(result!).Title);
    }

    [Fact]
    public async Task Find_TimeoutOnSongCount_KeepsReleaseAsIs()
    {
        var album = Rel("a", "Album", "album", "2026-12-01");
        album.SongCount = 7;
        ArtistOnDeezer("Poppy", "1", album);
        _metadata.Setup(m => m.GetAlbumAsync("deezer", "a")).ThrowsAsync(new TaskCanceledException());

        var result = await Find("Poppy");

        Assert.Equal(7, Assert.Single(result!).SongCount);
    }

    [Fact]
    public async Task Find_CancelledToken_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Finder().FindAsync(["Poppy"], _library, Today, 180, 10, cts.Token));
    }
}
