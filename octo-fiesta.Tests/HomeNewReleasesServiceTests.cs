using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Home;
using octo_fiesta.Services.ListenBrainz;

namespace octo_fiesta.Tests;

/// <summary>
/// The list of recent releases each user gets: who gets one, when it is refreshed in the
/// background and what is kept when a refresh fails.
/// </summary>
public class HomeNewReleasesServiceTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "home-new-releases-" + Guid.NewGuid().ToString("N"));
    private readonly TestTime _time = new(Start);
    private readonly Mock<IHomeLibraryReader> _reader = new();
    private readonly Mock<INewReleaseFinder> _finder = new();
    private readonly TidalStubHandler _listenBrainzHttp = new();
    private readonly ListenBrainzSettings _listenBrainzSettings = new() { ApiUrl = "http://lb" };
    private readonly RecordingLogger<HomeNewReleasesService> _log = new();
    private readonly List<HomeNewReleasesService> _services = new();
    private HomeNewReleasesStore? _store;

    public HomeNewReleasesServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Listening("Poppy"));
        FinderReturns(Release("1", "New Album"));
    }

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }

        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private string StoreFile => Path.Combine(_dir, ".home-new-releases.json");

    private HomeNewReleasesStore Store => _store ??= new HomeNewReleasesStore(StoreFile);

    private HomeNewReleasesService Service()
    {
        var settings = new HomeNewReleasesSettings { Users = "dj3vil, tggl", Clients = "Narjo,Tempus" };
        var listenBrainz = new ListenBrainzClient(TidalTestFactory.HttpClientFactory(_listenBrainzHttp),
            Options.Create(_listenBrainzSettings), NullLogger<ListenBrainzClient>.Instance);
        var service = new HomeNewReleasesService(Options.Create(settings), Options.Create(_listenBrainzSettings),
            _reader.Object, _finder.Object, listenBrainz, Store, _time, _log);
        _services.Add(service);
        return service;
    }

    private static Dictionary<string, string> Request(string? user = "dj3vil", string? client = "Narjo")
    {
        var request = new Dictionary<string, string>
        {
            ["t"] = "tok", ["s"] = "salt", ["v"] = "1.16.1", ["f"] = "json", ["type"] = "byYear"
        };
        if (user != null) request["u"] = user;
        if (client != null) request["c"] = client;
        return request;
    }

    /// <summary>Touches and waits for the refresh it started, if any.</summary>
    private static async Task TouchAndWait(HomeNewReleasesService service, Dictionary<string, string> request)
    {
        service.Touch(request);
        await (service.Refreshing(request["u"]) ?? Task.CompletedTask);
    }

    private static HomeListening Listening(params string[] played) => new(played, [], new HashSet<string>());

    private static Album Release(string id, string title) => new()
    {
        Id = $"ext-deezer-album-{id}",
        ExternalProvider = "deezer",
        ExternalId = id,
        Title = title,
        Artist = "Poppy",
        ArtistId = "ext-deezer-artist-9",
        ReleaseDate = new DateOnly(2026, 12, 1),
        Year = 2026,
        SongCount = 10,
        ReleaseType = "album",
        IsExplicit = true,
        CoverArtUrl = $"https://cdn/{id}.jpg",
        CoverArtUrlLarge = $"https://cdn/{id}-xl.jpg"
    };

    private void FinderReturns(params Album[] albums) =>
        _finder.Setup(f => f.FindAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlySet<string>>(),
                It.IsAny<DateOnly>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(albums.ToList());

    /// <summary>Records the artists each finder call gets.</summary>
    private List<IReadOnlyList<string>> FinderArtists()
    {
        var calls = new List<IReadOnlyList<string>>();
        _finder.Setup(f => f.FindAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlySet<string>>(),
                It.IsAny<DateOnly>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, IReadOnlySet<string>, DateOnly, int, int, CancellationToken>(
                (artists, _, _, _, _, _) => calls.Add(artists.ToList()))
            .ReturnsAsync(new List<Album> { Release("1", "New Album") });
        return calls;
    }

    private void StoredList(string user, TimeSpan age, string title) =>
        Store.Set(user, new HomeNewReleasesEntry(Start.UtcDateTime - age,
            [new StoredRelease("ext-deezer-album-old", "old", title, "Poppy", null, new DateOnly(2026, 11, 1), null, "album", null, null, null)]));

    private void VerifyReads(Times times) =>
        _reader.Verify(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), times);

    // ---- settings ----

    [Theory]
    [InlineData("DJ3vil", "narjo", true)]
    [InlineData("tggl", "Tempus", true)]
    [InlineData("dj3vil", "pruefen", false)]
    [InlineData("justin", "Narjo", false)]
    [InlineData(null, "Narjo", false)]
    public void Settings_AppliesTo(string? user, string? client, bool expected)
    {
        var settings = new HomeNewReleasesSettings { Users = "dj3vil, tggl", Clients = "Narjo,Tempus" };

        Assert.Equal(expected, settings.AppliesTo(user, client));
        Assert.Equal(expected, Service().AppliesTo(user, client));
    }

    [Fact]
    public void Settings_EmptyUsers_IsOff()
    {
        var settings = new HomeNewReleasesSettings { Clients = "Narjo" };

        Assert.False(settings.AppliesTo("dj3vil", "Narjo"));
        Assert.False(new HomeNewReleasesSettings { Users = "dj3vil" }.AppliesTo("dj3vil", "Narjo"));
        Assert.False(new HomeNewReleasesSettings { Users = " , ", Clients = "Narjo" }.AppliesTo("", "Narjo"));
        Assert.Equal((15, 180, 25, 6.0), (settings.MaxReleases, settings.MaxAgeDays, settings.TopArtists, settings.RefreshHours));
    }

    // ---- when a refresh starts ----

    [Fact]
    public void Touch_UnknownUserOrClient_DoesNothing()
    {
        var service = Service();

        service.Touch(Request("justin", "Narjo"));
        service.Touch(Request("dj3vil", "pruefen"));
        service.Touch(Request(null, "Narjo"));
        service.Touch(Request("dj3vil", null));
        service.Touch(new Dictionary<string, string> { ["u"] = "dj3vil", ["c"] = "Narjo" }); // no login

        Assert.Null(service.Refreshing("justin"));
        Assert.Null(service.Refreshing("dj3vil"));
        VerifyReads(Times.Never());
    }

    [Fact]
    public async Task Touch_FirstRequest_StartsOneRefresh_AndGetIsEmptyMeanwhile()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navidrome = new TaskCompletionSource<HomeListening?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                reading.TrySetResult();
                return navidrome.Task;
            });
        var service = Service();

        service.Touch(Request());
        service.Touch(Request());
        service.Touch(Request("DJ3vil"));
        var running = service.Refreshing("dj3vil");
        Assert.NotNull(running);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(service.Get("dj3vil"));
        Assert.False(running.IsCompleted);

        navidrome.SetResult(Listening("Poppy"));
        await running;

        VerifyReads(Times.Once());
        Assert.Null(service.Refreshing("dj3vil"));
        var album = Assert.Single(service.Get("dj3vil"));
        Assert.Equal("ext-deezer-album-1", album.Id);
        Assert.Equal("1", album.ExternalId);
        Assert.Equal("New Album", album.Title);
        Assert.Equal("Poppy", album.Artist);
        Assert.Equal("ext-deezer-artist-9", album.ArtistId);
        Assert.Equal(new DateOnly(2026, 12, 1), album.ReleaseDate);
        Assert.Equal(2026, album.Year);
        Assert.Equal(10, album.SongCount);
        Assert.Equal("album", album.ReleaseType);
        Assert.True(album.IsExplicit);
        Assert.Equal("https://cdn/1.jpg", album.CoverArtUrl);
        Assert.Equal("https://cdn/1-xl.jpg", album.CoverArtUrlLarge);
        Assert.False(album.IsLocal);
        Assert.Equal("deezer", album.ExternalProvider);
        Assert.Null(album.Created);
        Assert.NotSame(album, service.Get("dj3vil")[0]);
    }

    [Fact]
    public void Touch_FreshList_NoRefresh()
    {
        StoredList("dj3vil", TimeSpan.FromHours(1), "Old Album");
        var service = Service();

        service.Touch(Request());

        Assert.Null(service.Refreshing("dj3vil"));
        VerifyReads(Times.Never());
        Assert.Equal("Old Album", Assert.Single(service.Get("dj3vil")).Title);
    }

    [Fact]
    public async Task Touch_StaleList_Refreshes()
    {
        StoredList("dj3vil", TimeSpan.FromHours(7), "Old Album");
        var service = Service();

        await TouchAndWait(service, Request());

        VerifyReads(Times.Once());
        Assert.Equal("New Album", Assert.Single(service.Get("dj3vil")).Title);
        Assert.Equal(Start.UtcDateTime, Store.Get("dj3vil")!.ComputedUtc);
    }

    // ---- the refresh ----

    [Fact]
    public async Task Refresh_UsesTheTriggeringRequestsCredentials()
    {
        IReadOnlyDictionary<string, string>? used = null;
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyDictionary<string, string>, CancellationToken>((auth, _) => used = auth)
            .ReturnsAsync(Listening("Poppy"));
        var request = Request("tggl", "Tempus");
        var service = Service();

        await TouchAndWait(service, request);

        Assert.NotNull(used);
        Assert.Equal(HomeLibraryReader.AuthParameters(request)!.OrderBy(kv => kv.Key), used.OrderBy(kv => kv.Key));
        Assert.Equal("tok", used["t"]);
        Assert.False(used.ContainsKey("f"));
        Assert.False(used.ContainsKey("type"));
    }

    [Fact]
    public async Task Refresh_RunsOutsideTheTriggeringRequest()
    {
        // The refresh outlives the request, so it must not see the request's HttpContext
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var read = false;
        HttpContext? seen = null;
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => (read, seen) = (true, accessor.HttpContext))
            .ReturnsAsync(Listening("Poppy"));
        var service = Service();

        await TouchAndWait(service, Request());

        Assert.True(read);
        Assert.Null(seen);
    }

    [Fact]
    public async Task Refresh_ReaderFails_KeepsTheOldList()
    {
        StoredList("dj3vil", TimeSpan.FromHours(7), "Old Album");
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HomeListening?)null);
        var service = Service();

        await TouchAndWait(service, Request());

        Assert.Equal("Old Album", Assert.Single(service.Get("dj3vil")).Title);
        _finder.Verify(f => f.FindAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlySet<string>>(),
            It.IsAny<DateOnly>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refresh_ReaderThrows_KeepsTheOldList_AndLogsNoCredentials()
    {
        StoredList("dj3vil", TimeSpan.FromHours(7), "Old Album");
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("http://navidrome/rest/getStarred2?u=dj3vil&t=tok&s=salt"));
        var service = Service();

        await TouchAndWait(service, Request());

        Assert.Equal("Old Album", Assert.Single(service.Get("dj3vil")).Title);
        Assert.Contains(_log.Messages, m => m.Contains("dj3vil") && m.Contains(nameof(HttpRequestException)));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("tok") || m.Contains("salt") || m.Contains("navidrome"));
    }

    [Fact]
    public async Task Refresh_FinderFails_KeepsTheOldList()
    {
        StoredList("dj3vil", TimeSpan.FromHours(7), "Old Album");
        _finder.Setup(f => f.FindAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlySet<string>>(),
                It.IsAny<DateOnly>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<Album>?)null);
        var service = Service();

        await TouchAndWait(service, Request());

        Assert.Equal("Old Album", Assert.Single(service.Get("dj3vil")).Title);
        Assert.Equal(Start.UtcDateTime - TimeSpan.FromHours(7), Store.Get("dj3vil")!.ComputedUtc);
    }

    [Fact]
    public async Task Refresh_Failure_WaitsBeforeTryingAgain()
    {
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HomeListening?)null);
        var service = Service();
        await TouchAndWait(service, Request());

        _time.Now = Start.AddMinutes(5);
        service.Touch(Request());

        Assert.Null(service.Refreshing("dj3vil"));
        VerifyReads(Times.Once());

        _time.Now = Start.AddMinutes(16);
        await TouchAndWait(service, Request());

        VerifyReads(Times.Exactly(2));
    }

    [Fact]
    public async Task Refresh_ListenBrainzArtistsJoinForMappedUserOnly()
    {
        _listenBrainzSettings.Users["dj3vil"] = "appealing7888";
        _listenBrainzHttp.Respond("stats/user/", """{"payload":{"artists":[{"artist_name":"Rain Paris","listen_count":173}]}}""");
        var artists = FinderArtists();
        var service = Service();

        await TouchAndWait(service, Request("dj3vil", "Narjo"));
        await TouchAndWait(service, Request("tggl", "Tempus"));

        Assert.Equal(new[] { "Rain Paris", "Poppy" }, artists[0]);
        Assert.Equal(new[] { "Poppy" }, artists[1]);
        var asked = Assert.Single(_listenBrainzHttp.Requests);
        Assert.Contains("1/stats/user/appealing7888/artists?range=quarter&count=50", asked.RequestUri!.ToString());
    }

    [Fact]
    public async Task Refresh_ListenBrainzDown_StillUsesNavidrome()
    {
        _listenBrainzSettings.Users["dj3vil"] = "appealing7888";
        _listenBrainzSettings.Users["tggl"] = "sandra-lb";
        _listenBrainzHttp.Respond("appealing7888", "boom", HttpStatusCode.InternalServerError);
        _listenBrainzHttp.Respond("sandra-lb", _ => throw new HttpRequestException("connection refused"));
        var artists = FinderArtists();
        var service = Service();

        await TouchAndWait(service, Request("dj3vil", "Narjo"));
        await TouchAndWait(service, Request("tggl", "Tempus"));

        Assert.Equal(new[] { "Poppy" }, artists[0]);
        Assert.Equal(new[] { "Poppy" }, artists[1]);
        Assert.Equal("New Album", Assert.Single(service.Get("dj3vil")).Title);
        Assert.Equal("New Album", Assert.Single(service.Get("tggl")).Title);
    }

    [Fact]
    public async Task Get_UsersNeverSeeEachOthersList()
    {
        var service = Service();
        await TouchAndWait(service, Request("dj3vil", "Narjo"));
        FinderReturns(Release("2", "Other Album"));
        await TouchAndWait(service, Request("tggl", "Tempus"));

        Assert.Equal("ext-deezer-album-1", Assert.Single(service.Get("dj3vil")).Id);
        Assert.Equal("ext-deezer-album-2", Assert.Single(service.Get("TGGL")).Id);
        Assert.Empty(service.Get("justin"));
    }

    [Fact]
    public async Task Store_FileHoldsNoCredentials()
    {
        var request = Request();
        request["p"] = "enc:746f6b";
        var service = Service();

        await TouchAndWait(service, request);

        var text = File.ReadAllText(StoreFile);
        Assert.Contains("New Album", text);
        Assert.DoesNotContain("tok", text);
        Assert.DoesNotContain("salt", text);
        Assert.DoesNotContain("enc:", text);
    }
}

/// <summary>Keeps every log line, with the exception if one was passed, so tests can check what got logged.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
}
