using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Home;
using octo_fiesta.Services.ListenBrainz;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

/// <summary>
/// The "New Releases" row of Narjo and Tempus (getAlbumList2 by year), where an enabled user's
/// recent provider releases come before the library page, and every other album list request
/// (Music Assistant's library sync among them) gets the library's answer unchanged.
/// </summary>
public class SubsonicControllerHomeTests : IDisposable
{
    private const string NarjoNewReleases = "?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0&f=json";
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "home-controller-" + Guid.NewGuid().ToString("N"));
    private readonly TidalStubHandler _navidrome = new();
    private readonly Mock<IHomeLibraryReader> _reader = new();
    private readonly List<HomeNewReleasesService> _services = new();
    private readonly HomeNewReleasesStore _store;

    public SubsonicControllerHomeTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new HomeNewReleasesStore(Path.Combine(_dir, ".home-new-releases.json"));
        // A refresh started by a test never changes the stored lists
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HomeListening?)null);
        StoreReleases("dj3vil", TimeSpan.FromHours(1));
        StoreReleases("justin", TimeSpan.FromHours(1));
    }

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }

        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---- the releases come first ----

    [Fact]
    public async Task ByYear_Narjo_PutsNewReleasesFirst_ThenTheWholeLibraryPage()
    {
        _navidrome.Respond("rest/getAlbumList2", LibraryJson("lib-a", "lib-b", "lib-c"));

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        var response = Json(result);
        var albums = response.GetProperty("albumList2").GetProperty("album");
        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1", "lib-a", "lib-b", "lib-c" }, Ids(albums));
        var first = albums[0];
        Assert.True(first.GetProperty("isExternal").GetBoolean());
        Assert.Equal(2026, first.GetProperty("year").GetInt32());
        Assert.Equal("Poppy", first.GetProperty("artist").GetString());
        Assert.Equal("Newer Album", first.GetProperty("name").GetString());
        Assert.Equal("ext-deezer-album-2", first.GetProperty("coverArt").GetString());
        Assert.Equal("DJ3vil", albums[2].GetProperty("artist").GetString());
        Assert.Equal("navidrome", response.GetProperty("type").GetString());
        var asked = Assert.Single(_navidrome.Requests).RequestUri!.ToString();
        Assert.Contains("size=500", asked);
        Assert.Contains("offset=0", asked);
    }

    [Fact]
    public async Task ByYear_CreatedOrdersReleasesAheadOfTheLibrary()
    {
        _navidrome.Respond("rest/getAlbumList2", LibraryJson("lib-a", "lib-b", "lib-c"));

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        var albums = Json(result).GetProperty("albumList2").GetProperty("album").EnumerateArray().ToList();
        var created = albums.Select(a => DateTimeOffset.Parse(a.GetProperty("created").GetString()!, CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(Start.UtcDateTime.ToString("o"), albums[0].GetProperty("created").GetString());
        Assert.Equal(Start.AddSeconds(-1), created[1]);
        Assert.True(created[0] > created[1]);
        Assert.All(created.Skip(2), library => Assert.True(created[1] > library));
        Assert.Equal("2026-12-17T20:00:00Z", albums[2].GetProperty("created").GetString());
    }

    [Fact]
    public async Task ByYear_FiltersReleasesToTheRequestedYears()
    {
        _navidrome.Respond("rest/getAlbumList2", LibraryJson("lib-a"));
        var service = Service();

        var thisYear = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&f=json", service).GetAlbumList2();
        var bothYears = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2025&f=json", service).GetAlbumList2();

        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1", "lib-a" },
            Ids(Json(thisYear).GetProperty("albumList2").GetProperty("album")));
        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1", "ext-deezer-album-3", "lib-a" },
            Ids(Json(bothYears).GetProperty("albumList2").GetProperty("album")));
    }

    [Fact]
    public async Task ByYear_Xml_PutsNewReleasesFirst()
    {
        _navidrome.Respond("rest/getAlbumList2", _ => LibraryXml("lib-a", "lib-b"));

        var result = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0", Service()).GetAlbumList2();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var albums = doc.Root!.Elements().Single(e => e.Name.LocalName == "albumList2").Elements().ToList();
        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1", "lib-a", "lib-b" }, albums.Select(a => a.Attribute("id")!.Value));
        Assert.All(albums, a => Assert.Equal(doc.Root.Name.Namespace, a.Name.Namespace));
        Assert.Equal("true", albums[0].Attribute("isExternal")!.Value);
        Assert.Equal("2026", albums[0].Attribute("year")!.Value);
        Assert.Equal(Start.UtcDateTime.ToString("o"), albums[0].Attribute("created")!.Value);
        Assert.Equal(Start.UtcDateTime.AddSeconds(-1).ToString("o"), albums[1].Attribute("created")!.Value);
    }

    [Fact]
    public async Task ByYear_UnmarkedClient_SendsReleasesLikeLibraryAlbums_Json()
    {
        _navidrome.Respond("rest/getAlbumList2", LibraryJson("lib-a"));

        var result = await Controller(NarjoNewReleases, Service(unmarkedClients: "narjo")).GetAlbumList2();

        var albums = Json(result).GetProperty("albumList2").GetProperty("album");
        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1", "lib-a" }, Ids(albums));
        Assert.All(albums.EnumerateArray(), album => Assert.False(album.TryGetProperty("isExternal", out _)));
        Assert.Equal("Newer Album", albums[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ByYear_UnmarkedClient_SendsReleasesLikeLibraryAlbums_Xml()
    {
        _navidrome.Respond("rest/getAlbumList2", _ => LibraryXml("lib-a"));

        var result = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0",
            Service(unmarkedClients: "Narjo")).GetAlbumList2();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var albums = doc.Root!.Elements().Single(e => e.Name.LocalName == "albumList2").Elements().ToList();
        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1", "lib-a" }, albums.Select(a => a.Attribute("id")!.Value));
        Assert.All(albums, album => Assert.Null(album.Attribute("isExternal")));
    }

    [Fact]
    public async Task ByYear_ClientNotUnmarked_KeepsTheExternalMark()
    {
        _navidrome.Respond("rest/getAlbumList2", LibraryJson("lib-a"));

        var result = await Controller("?u=dj3vil&c=Tempus&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0&f=json",
            Service(unmarkedClients: "Narjo")).GetAlbumList2();

        var albums = Json(result).GetProperty("albumList2").GetProperty("album");
        Assert.True(albums[0].GetProperty("isExternal").GetBoolean());
        Assert.True(albums[1].GetProperty("isExternal").GetBoolean());
    }

    [Fact]
    public async Task ByYear_NoAlbumListInTheAnswer_AddsIt()
    {
        _navidrome.Respond("rest/getAlbumList2", """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        Assert.Equal(new[] { "ext-deezer-album-2", "ext-deezer-album-1" },
            Ids(Json(result).GetProperty("albumList2").GetProperty("album")));
    }

    [Fact]
    public async Task ByYear_DoesNotTrimToSize()
    {
        _navidrome.Respond("rest/getAlbumList2", LibraryJson("lib-a", "lib-b"));

        var result = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&size=2&offset=0&f=json", Service()).GetAlbumList2();

        Assert.Equal(4, Json(result).GetProperty("albumList2").GetProperty("album").GetArrayLength());
    }

    // ---- a release the library holds by now stands there once ----

    [Fact]
    public async Task ByYear_ReleaseNowInTheLibrary_StandsOnlyAsTheLibraryAlbum_Json()
    {
        _navidrome.Respond("rest/getAlbumList2", AlbumsJson(("lib-a", "DJ3vil", "Album lib-a"), ("lib-p", "Poppy", "Newer Album")));

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        var albums = Json(result).GetProperty("albumList2").GetProperty("album");
        Assert.Equal(new[] { "ext-deezer-album-1", "lib-a", "lib-p" }, Ids(albums));
        Assert.Equal(Start.UtcDateTime.ToString("o"), albums[0].GetProperty("created").GetString());
    }

    [Fact]
    public async Task ByYear_ReleaseNowInTheLibrary_StandsOnlyAsTheLibraryAlbum_Xml()
    {
        _navidrome.Respond("rest/getAlbumList2", _ => Xml(AlbumsXml(("lib-a", "DJ3vil", "Album lib-a"), ("lib-p", "Poppy", "Newer Album"))));

        var result = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0", Service()).GetAlbumList2();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var albums = doc.Root!.Elements().Single(e => e.Name.LocalName == "albumList2").Elements().ToList();
        Assert.Equal(new[] { "ext-deezer-album-1", "lib-a", "lib-p" }, albums.Select(a => a.Attribute("id")!.Value));
        Assert.Equal(Start.UtcDateTime.ToString("o"), albums[0].Attribute("created")!.Value);
    }

    [Fact]
    public async Task ByYear_EveryReleaseInTheLibrary_PassesThroughUnchanged_Json()
    {
        var body = AlbumsJson(("lib-p", "POPPY", "Newer Album"), ("lib-q", "Poppy", "new album"), ("lib-a", "DJ3vil", "Album lib-a"));
        _navidrome.Respond("rest/getAlbumList2", body);

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task ByYear_EveryReleaseInTheLibrary_PassesThroughUnchanged_Xml()
    {
        var body = AlbumsXml(("lib-p", "POPPY", "Newer Album"), ("lib-q", "Poppy", "new album"), ("lib-a", "DJ3vil", "Album lib-a"));
        _navidrome.Respond("rest/getAlbumList2", _ => Xml(body));

        var result = await Controller("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0", Service()).GetAlbumList2();

        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    // ---- everything else stays as it is ----

    [Theory]
    [InlineData("?u=dj3vil&c=pruefen&type=byYear&fromYear=2026&toYear=2026&f=json")]
    [InlineData("?u=justin&c=Narjo&type=byYear&fromYear=2026&toYear=2026&f=json")]
    [InlineData("?u=dj3vil&c=Narjo&type=newest&f=json")]
    [InlineData("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&offset=500&f=json")]
    [InlineData("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&toYear=2026&f=jsonp&callback=cb")]
    [InlineData("?u=dj3vil&c=Narjo&type=byYear&fromYear=2026&f=json")]
    [InlineData("?u=dj3vil&c=Narjo&type=byYear&fromYear=next&toYear=2026&f=json")]
    [InlineData("?u=dj3vil&c=Narjo&type=byYear&fromYear=2024&toYear=2024&f=json")]
    public async Task OtherRequests_PassThroughUnchanged(string query)
    {
        var body = LibraryJson("lib-a");
        _navidrome.Respond("rest/getAlbumList2", body);

        var result = await Controller(query, Service()).GetAlbumList2();

        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
        Assert.EndsWith("/rest/getAlbumList2.view" + query, Assert.Single(_navidrome.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task NoService_PassesThroughUnchanged()
    {
        var body = LibraryJson("lib-a");
        _navidrome.Respond("rest/getAlbumList2", body);

        var result = await Controller(NarjoNewReleases, service: null).GetAlbumList2();

        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task NoReleasesYet_PassesThroughUnchanged()
    {
        var body = LibraryJson("lib-a");
        _navidrome.Respond("rest/getAlbumList2", body);
        var service = Service();

        var result = await Controller("?u=tggl&c=Tempus&t=tok&s=salt&type=byYear&fromYear=2026&toYear=2026&size=500&offset=0&f=json", service).GetAlbumList2();
        await (service.Refreshing("tggl") ?? Task.CompletedTask);

        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task FailedLibraryAnswer_IsReturnedUnchanged()
    {
        const string body = """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":40,"message":"Wrong username or password"}}}""";
        _navidrome.Respond("rest/getAlbumList2", body);

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task NavidromeError_BehavesAsToday()
    {
        _navidrome.Respond("rest/getAlbumList2", "boom", HttpStatusCode.InternalServerError);

        var result = await Controller(NarjoNewReleases, Service()).GetAlbumList2();

        Assert.Equal(500, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    // ---- the refresh ----

    [Fact]
    public async Task AnyRequest_StartsTheRefresh()
    {
        StoreReleases("dj3vil", TimeSpan.FromHours(7));
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = new TaskCompletionSource<HomeListening?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reader.Setup(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                reading.TrySetResult();
                return listening.Task;
            });
        var body = LibraryJson("lib-a");
        _navidrome.Respond("rest/getAlbumList2", body);
        var service = Service();

        var result = await Controller("?u=dj3vil&c=Narjo&t=tok&s=salt&type=newest&f=json", service).GetAlbumList2();

        var running = service.Refreshing("dj3vil");
        Assert.NotNull(running);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        listening.SetResult(null);
        await running;
        _reader.Verify(r => r.ReadAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(body, Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    // ---- helpers ----

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static StoredRelease Release(string id, string title, DateOnly released) =>
        new($"ext-deezer-album-{id}", id, title, "Poppy", "ext-deezer-artist-9", released, 10, "album", false,
            $"https://cdn/{id}.jpg", $"https://cdn/{id}-xl.jpg");

    /// <summary>Two releases of this year (newest first) and one of last year.</summary>
    private void StoreReleases(string user, TimeSpan age) =>
        _store.Set(user, new HomeNewReleasesEntry(Start.UtcDateTime - age,
        [
            Release("2", "Newer Album", new DateOnly(2026, 12, 10)),
            Release("1", "New Album", new DateOnly(2026, 11, 20)),
            Release("3", "Last Year's Album", new DateOnly(2025, 12, 20))
        ]));

    private HomeNewReleasesService Service(string unmarkedClients = "")
    {
        var settings = new HomeNewReleasesSettings
        {
            Users = "dj3vil, tggl", Clients = "Narjo,Tempus", UnmarkedClients = unmarkedClients
        };
        var listenBrainzSettings = new ListenBrainzSettings { ApiUrl = "http://lb" };
        var listenBrainz = new ListenBrainzClient(TidalTestFactory.HttpClientFactory(new TidalStubHandler()),
            Options.Create(listenBrainzSettings), NullLogger<ListenBrainzClient>.Instance);
        var service = new HomeNewReleasesService(Options.Create(settings), Options.Create(listenBrainzSettings),
            _reader.Object, Mock.Of<INewReleaseFinder>(), listenBrainz, _store, new TestTime(Start),
            NullLogger<HomeNewReleasesService>.Instance);
        _services.Add(service);
        return service;
    }

    private static string LibraryJson(params string[] ids) =>
        AlbumsJson(ids.Select(id => (id, "DJ3vil", $"Album {id}")).ToArray());

    private static string AlbumsJson(params (string Id, string Artist, string Name)[] albums) =>
        """{"subsonic-response":{"status":"ok","version":"1.16.1","type":"navidrome","serverVersion":"0.58.0","openSubsonic":true,"albumList2":{"album":["""
        + string.Join(",", albums.Select(a =>
            $$"""{"id":"{{a.Id}}","name":"{{a.Name}}","artist":"{{a.Artist}}","artistId":"ar-1","songCount":8,"created":"2026-12-17T20:00:00Z","year":2026}"""))
        + "]}}}";

    private static HttpResponseMessage LibraryXml(params string[] ids) =>
        Xml(AlbumsXml(ids.Select(id => (id, "DJ3vil", $"Album {id}")).ToArray()));

    private static string AlbumsXml(params (string Id, string Artist, string Name)[] albums) =>
        """<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1" type="navidrome"><albumList2>"""
        + string.Concat(albums.Select(a => $"""<album id="{a.Id}" name="{a.Name}" artist="{a.Artist}" created="2026-12-17T20:00:00Z" year="2026"/>"""))
        + "</albumList2></subsonic-response>";

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/xml")
    };

    private static IEnumerable<string?> Ids(JsonElement albums) =>
        albums.EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();

    private static JsonElement Json(IActionResult result) =>
        JsonDocument.Parse(Assert.IsType<ContentResult>(result).Content!).RootElement.GetProperty("subsonic-response");

    private SubsonicController Controller(string query, HomeNewReleasesService? service)
    {
        var options = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var responseBuilder = new SubsonicResponseBuilder();
        var proxy = new SubsonicProxyService(TidalTestFactory.HttpClientFactory(_navidrome), options,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        var controller = new SubsonicController(
            options,
            Mock.Of<IMusicMetadataService>(),
            Mock.Of<ILocalLibraryService>(),
            Mock.Of<IDownloadService>(),
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, Mock.Of<ILogger<SubsonicModelMapper>>()),
            proxy,
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<ILogger<SubsonicController>>(),
            homeNewReleases: service);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/rest/getAlbumList2.view";
        httpContext.Request.QueryString = new QueryString(query);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }
}
