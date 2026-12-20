using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Search;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class SubsonicControllerSearchSectionsTests
{
    private const string LibraryJson =
        "{\"subsonic-response\":{\"status\":\"ok\",\"searchResult3\":{" +
        "\"artist\":[{\"id\":\"ar1\",\"name\":\"Local Artist\"}]," +
        "\"album\":[{\"id\":\"al1\",\"name\":\"Local Album\",\"artist\":\"Local Artist\"}]," +
        "\"song\":[{\"id\":\"s1\",\"title\":\"Local Song\",\"artist\":\"Local Artist\"}]}}}";

    private const string LibraryXml =
        "<subsonic-response xmlns=\"http://subsonic.org/restapi\" status=\"ok\" version=\"1.16.1\"><searchResult3>" +
        "<artist id=\"ar1\" name=\"Local Artist\"/>" +
        "<album id=\"al1\" name=\"Local Album\" artist=\"Local Artist\"/>" +
        "<song id=\"s1\" title=\"Local Song\" artist=\"Local Artist\"/>" +
        "</searchResult3></subsonic-response>";

    private static Mock<IMusicMetadataService> Metadata(Func<Task<List<ExternalPlaylist>>>? playlistSearch = null)
    {
        var metadata = new Mock<IMusicMetadataService>();
        metadata.Setup(x => x.SearchAllAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(() => new SearchResult
            {
                Songs = new List<Song>
                {
                    new() { Title = "Deezer Song", Artist = "Deezer Artist", ExternalProvider = "deezer", ExternalId = "1" }
                },
                Albums = new List<Album>
                {
                    new() { Id = "ext-deezer-album-2", Title = "Deezer Album", Artist = "Deezer Artist", ReleaseType = "album", ExternalProvider = "deezer", ExternalId = "2" }
                },
                Artists = new List<Artist>
                {
                    new() { Id = "ext-deezer-artist-3", Name = "Deezer Artist", ExternalProvider = "deezer", ExternalId = "3" }
                }
            });
        metadata.Setup(x => x.SearchPlaylistsAsync(It.IsAny<string>(), It.IsAny<int>()))
            .Returns(playlistSearch ?? (() => Task.FromResult(new List<ExternalPlaylist>())));
        return metadata;
    }

    private static SubsonicController CreateController(string query, SearchSectionsSettings sections, bool xml)
        => CreateController(query, new SearchSectionsService(Options.Create(sections), TimeProvider.System), xml, Metadata());

    /// <summary>
    /// A controller for one request; controllers of one test share the service, as requests do.
    /// The Subsonic server answers a search once <paramref name="searchAnswer"/> lets it.
    /// </summary>
    private static SubsonicController CreateController(string query, SearchSectionsService sections, bool xml,
        Mock<IMusicMetadataService> metadata, string path = "/rest/search3.view", Func<Task>? searchAnswer = null)
    {
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage req, CancellationToken _) =>
            {
                var playlists = req.RequestUri!.AbsolutePath.Contains("getPlaylists");
                if (!playlists && searchAnswer != null)
                {
                    await searchAnswer();
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = xml
                        ? new StringContent(playlists ? PlaylistsXml : LibraryXml, System.Text.Encoding.UTF8, "application/xml")
                        : new StringContent(playlists ? PlaylistsJson : LibraryJson, System.Text.Encoding.UTF8, "application/json")
                };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));

        var responseBuilder = new SubsonicResponseBuilder();
        var controller = new SubsonicController(
            settings,
            metadata.Object,
            new Mock<ILocalLibraryService>().Object,
            new Mock<IDownloadService>().Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, new Mock<ILogger<SubsonicModelMapper>>().Object),
            new SubsonicProxyService(factory.Object, settings, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }),
            new Mock<IHostApplicationLifetime>().Object,
            new Mock<ILogger<SubsonicController>>().Object,
            searchSections: sections);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString(query);
        httpContext.Request.Path = path;
        httpContext.Request.Method = "GET";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static SearchSectionsSettings On() => new() { Users = "dj3vil", Clients = "Narjo", InlineExternal = true };

    private static string JsonQuery(string client, string user = "dj3vil")
        => $"?query=deezer&f=json&u={user}&p=secret&c={client}";

    private static async Task<Dictionary<string, JsonElement[]>> JsonSections(SubsonicController controller)
    {
        var result = await controller.Search3();
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        var sr = doc.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3");
        return new[] { "artist", "album", "song" }
            .ToDictionary(k => k, k => sr.GetProperty(k).EnumerateArray().Select(e => e.Clone()).ToArray());
    }

    [Fact]
    public async Task Search_Narjo_InlineOn_MarksDeezerHitsAsLibrary_Json()
    {
        var sections = await JsonSections(CreateController(JsonQuery("Narjo"), On(), xml: false));

        foreach (var (name, items) in sections)
        {
            Assert.Equal(2, items.Length);
            Assert.All(items, i => Assert.False(i.GetProperty("isExternal").GetBoolean(), name));
            Assert.StartsWith("ext-deezer-", items[1].GetProperty("id").GetString());
        }
        Assert.Equal("al1", sections["album"][0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Search_Narjo_InlineOn_MarksDeezerHitsAsLibrary_Xml()
    {
        var controller = CreateController("?query=deezer&f=xml&u=dj3vil&p=secret&c=Narjo", On(), xml: true);
        var content = Assert.IsType<ContentResult>(await controller.Search3());
        var root = XDocument.Parse(content.Content!).Root!;
        var items = root.Descendants().Where(e => e.Attribute("id") != null).ToList();

        Assert.Equal(6, items.Count);
        Assert.All(items, i => Assert.Equal("false", (string?)i.Attribute("isExternal")));
        Assert.Equal(3, items.Count(i => ((string?)i.Attribute("id"))!.StartsWith("ext-deezer-")));
    }

    [Fact]
    public void MarkAsLibrary_ChangesOnlyProviderItems_Json()
    {
        var library = new Dictionary<string, object> { ["id"] = "al1", ["name"] = "Local Album" };
        var marked = new Dictionary<string, object> { ["id"] = "al2", ["isExternal"] = false };
        var deezer = new Dictionary<string, object> { ["id"] = "ext-deezer-album-2", ["isExternal"] = true };

        SearchSectionsService.MarkAsLibrary(new object[] { library, marked, deezer });

        Assert.Equal(new[] { "id", "name" }, library.Keys);
        Assert.Equal(false, marked["isExternal"]);
        Assert.Equal(false, deezer["isExternal"]);
    }

    [Fact]
    public void MarkAsLibrary_ChangesOnlyProviderItems_Xml()
    {
        XNamespace ns = "http://subsonic.org/restapi";
        var library = new XElement(ns + "album", new XAttribute("id", "al1"), new XAttribute("name", "Local Album"));
        var marked = new XElement(ns + "album", new XAttribute("id", "al2"), new XAttribute("isExternal", "false"));
        var deezer = new XElement(ns + "album", new XAttribute("id", "ext-deezer-album-2"), new XAttribute("isExternal", "true"));

        SearchSectionsService.MarkAsLibrary(new object[] { library, marked, deezer });

        Assert.Null(library.Attribute("isExternal"));
        Assert.Equal(new[] { "id", "name" }, library.Attributes().Select(a => a.Name.LocalName));
        Assert.Equal("false", marked.Attribute("isExternal")!.Value);
        Assert.Equal("false", deezer.Attribute("isExternal")!.Value);
    }

    private static async Task AssertDeezerStaysExternal(SubsonicController controller)
    {
        var sections = await JsonSections(controller);
        foreach (var items in sections.Values)
        {
            Assert.False(items[0].GetProperty("isExternal").GetBoolean());
            Assert.True(items[1].GetProperty("isExternal").GetBoolean());
        }
    }

    [Fact]
    public async Task Search_OtherClient_KeepsExternalMarks()
        => await AssertDeezerStaysExternal(CreateController(JsonQuery("Tempus"), On(), xml: false));

    [Fact]
    public async Task Search_OtherUser_KeepsExternalMarks()
        => await AssertDeezerStaysExternal(CreateController(JsonQuery("Narjo", "alice"), On(), xml: false));

    [Fact]
    public async Task Search_InlineOff_KeepsExternalMarks()
    {
        var off = On();
        off.InlineExternal = false;
        await AssertDeezerStaysExternal(CreateController(JsonQuery("Narjo"), off, xml: false));
    }

    // ---- A search's provider playlists, listed with the user's playlists ----

    private const string PlaylistsJson =
        "{\"subsonic-response\":{\"status\":\"ok\",\"version\":\"1.16.1\",\"playlists\":{\"playlist\":[" +
        "{\"id\":\"pl-1\",\"name\":\"Mine\",\"owner\":\"dj3vil\",\"songCount\":3}]}}}";

    private const string PlaylistsXml =
        "<subsonic-response xmlns=\"http://subsonic.org/restapi\" status=\"ok\" version=\"1.16.1\"><playlists>" +
        "<playlist id=\"pl-1\" name=\"Mine\" owner=\"dj3vil\" songCount=\"3\"/></playlists></subsonic-response>";

    private const string OwnPlaylists = "?u=dj3vil&p=secret&c=Narjo&f=json";

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly TestTime _time = new(new DateTimeOffset(2026, 12, 18, 20, 0, 0, TimeSpan.Zero));

    private static ExternalPlaylist Witcher(string id = "77", string name = "Witcher 2") => new()
    {
        Id = $"ext-deezer-playlist-{id}", Name = name, CuratorName = "Herik", Provider = "deezer",
        ExternalId = id, TrackCount = 112, Duration = 6000, CoverUrl = "https://cdn.example/witcher.jpg"
    };

    private SearchSectionsService Playlists(string users = "dj3vil", int seconds = 10) =>
        new(Options.Create(new SearchSectionsSettings { Users = users, Clients = "Narjo", PlaylistSeconds = seconds }), _time);

    private static Mock<IMusicMetadataService> FindsWitcher() =>
        Metadata(() => Task.FromResult(new List<ExternalPlaylist> { Witcher() }));

    private static Task<IActionResult> Search(SearchSectionsService service, Mock<IMusicMetadataService> metadata) =>
        CreateController("?query=witcher&f=json&u=dj3vil&p=secret&c=Narjo", service, xml: false, metadata).Search3();

    private static Task<IActionResult> GetPlaylists(SearchSectionsService service, string query, bool xml = false) =>
        CreateController(query, service, xml, Metadata(), "/rest/getPlaylists.view").GetPlaylists();

    private static async Task<string?[]> AlbumIds(Task<IActionResult> search)
    {
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(await search).Value));
        return doc.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3").GetProperty("album")
            .EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToArray();
    }

    private static JsonElement[] JsonPlaylists(IActionResult result) =>
        JsonDocument.Parse(Assert.IsType<ContentResult>(result).Content!).RootElement
            .GetProperty("subsonic-response").GetProperty("playlists").GetProperty("playlist")
            .EnumerateArray().Select(p => p.Clone()).ToArray();

    /// <summary>The Subsonic server's answer, passed on byte for byte.</summary>
    private static void AssertUnchanged(IActionResult result) =>
        Assert.Equal(PlaylistsJson, System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));

    [Fact]
    public async Task Search_PlaylistsOn_LeavesPlaylistsOutOfAlbums()
    {
        Assert.Equal(new[] { "al1", "ext-deezer-album-2" }, await AlbumIds(Search(Playlists(), FindsWitcher())));
    }

    [Fact]
    public async Task Search_PlaylistsOff_KeepsPlaylistsInAlbums()
    {
        Assert.Contains("ext-deezer-playlist-77", await AlbumIds(Search(Playlists(seconds: 0), FindsWitcher())));
    }

    [Fact]
    public async Task Search_PlaylistLink_KeepsThePlaylistInAlbums()
    {
        // The app filters its playlists by the search term, which a link never matches
        var service = Playlists();
        var metadata = Metadata();
        metadata.Setup(x => x.GetPlaylistByUrlAsync(It.IsAny<Uri>())).ReturnsAsync(Witcher());
        var search = CreateController("?query=https%3A%2F%2Fwww.deezer.com%2Fplaylist%2F77&f=json&u=dj3vil&p=secret&c=Narjo",
            service, xml: false, metadata).Search3();

        Assert.Contains("ext-deezer-playlist-77", await AlbumIds(search));
        AssertUnchanged(await GetPlaylists(service, OwnPlaylists));
    }

    [Fact]
    public async Task GetPlaylists_RightAfterSearch_ListsDeezerPlaylistsLast_Json()
    {
        var service = Playlists();
        await Search(service, FindsWitcher());

        var playlists = JsonPlaylists(await GetPlaylists(service, OwnPlaylists));

        Assert.Equal(new[] { "pl-1", "ext-deezer-playlist-77" }, playlists.Select(p => p.GetProperty("id").GetString()));
        var witcher = playlists[1];
        Assert.Equal("Witcher 2", witcher.GetProperty("name").GetString());
        Assert.Equal("", witcher.GetProperty("comment").GetString());
        Assert.Equal("Deezer Herik", witcher.GetProperty("owner").GetString());
        Assert.False(witcher.GetProperty("public").GetBoolean());
        Assert.True(witcher.GetProperty("readonly").GetBoolean());
        Assert.Equal(112, witcher.GetProperty("songCount").GetInt32());
        Assert.Equal(6000, witcher.GetProperty("duration").GetInt32());
        Assert.Equal(witcher.GetProperty("created").GetString(), witcher.GetProperty("changed").GetString());
        Assert.Equal("ext-deezer-playlist-77", witcher.GetProperty("coverArt").GetString());
        Assert.False(witcher.TryGetProperty("entry", out _));
    }

    [Fact]
    public async Task GetPlaylists_RightAfterSearch_ListsDeezerPlaylistsLast_Xml()
    {
        var service = Playlists();
        await Search(service, FindsWitcher());

        // User and app are matched regardless of case
        var result = await GetPlaylists(service, "?u=DJ3VIL&p=secret&c=narjo", xml: true);

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var playlists = doc.Root!.Elements().Single(e => e.Name.LocalName == "playlists").Elements().ToList();
        Assert.Equal(new[] { "pl-1", "ext-deezer-playlist-77" }, playlists.Select(p => p.Attribute("id")!.Value));
        var witcher = playlists[1];
        Assert.Equal(doc.Root.Name.Namespace, witcher.Name.Namespace);
        Assert.Equal("Deezer Herik", witcher.Attribute("owner")!.Value);
        Assert.Equal("true", witcher.Attribute("readonly")!.Value);
        Assert.Equal("112", witcher.Attribute("songCount")!.Value);
        Assert.Equal("ext-deezer-playlist-77", witcher.Attribute("coverArt")!.Value);
    }

    private SearchSectionsService NamedPlaylists(bool namesWithQuery = true) =>
        new(Options.Create(new SearchSectionsSettings
        {
            Users = "dj3vil", Clients = "Narjo", PlaylistSeconds = 10, PlaylistNamesWithQuery = namesWithQuery
        }), _time);

    /// <summary>The provider playlist as getPlaylists lists it after a search for <paramref name="query"/> found it.</summary>
    private static async Task<JsonElement> DeezerPlaylist(SearchSectionsService service, ExternalPlaylist found, string query)
    {
        var metadata = Metadata(() => Task.FromResult(new List<ExternalPlaylist> { found }));
        await CreateController($"?query={Uri.EscapeDataString(query)}&f=json&u=dj3vil&p=secret&c=Narjo", service, xml: false, metadata).Search3();
        var playlists = JsonPlaylists(await GetPlaylists(service, OwnPlaylists));
        return playlists.Single(p => p.GetProperty("id").GetString() == found.Id);
    }

    private static async Task<string?> DeezerPlaylistName(SearchSectionsService service, ExternalPlaylist found, string query) =>
        (await DeezerPlaylist(service, found, query)).GetProperty("name").GetString();

    [Fact]
    public async Task GetPlaylists_NamesWithQuery_AppendsTheSearchText()
    {
        // The app hides playlists whose name lacks the search text
        var found = Witcher(name: "The Chamber 106.6 | GTA VI (Official Playlist)");

        Assert.Equal("The Chamber 106.6 | GTA VI (Official Playlist) · GTA 6 Official",
            await DeezerPlaylistName(NamedPlaylists(), found, " GTA 6 Official "));
        // The found playlist itself keeps its name, also for the next search
        Assert.Equal("The Chamber 106.6 | GTA VI (Official Playlist)", found.Name);
    }

    [Fact]
    public async Task GetPlaylists_NamesWithQuery_NameWithTheSearchText_StaysAsIs()
    {
        Assert.Equal("Flash FM | GTA 6 (Playlist Officielle)",
            await DeezerPlaylistName(NamedPlaylists(), Witcher(name: "Flash FM | GTA 6 (Playlist Officielle)"), "gta 6"));
    }

    [Fact]
    public async Task GetPlaylists_NamesWithQueryOff_KeepsTheName()
    {
        Assert.Equal("The Chamber 106.6 | GTA VI (Official Playlist)",
            await DeezerPlaylistName(NamedPlaylists(namesWithQuery: false),
                Witcher(name: "The Chamber 106.6 | GTA VI (Official Playlist)"), "GTA 6 Official"));
    }

    [Fact]
    public async Task GetPlaylists_NamesWithQuery_KeepsEverythingButTheName()
    {
        var witcher = await DeezerPlaylist(NamedPlaylists(), Witcher(name: "Official GTA 6 Radio"), "GTA 6 Official");

        Assert.Equal("ext-deezer-playlist-77", witcher.GetProperty("id").GetString());
        Assert.Equal("Official GTA 6 Radio · GTA 6 Official", witcher.GetProperty("name").GetString());
        Assert.Equal("Deezer Herik", witcher.GetProperty("owner").GetString());
        Assert.Equal(112, witcher.GetProperty("songCount").GetInt32());
        Assert.Equal(6000, witcher.GetProperty("duration").GetInt32());
        Assert.Equal("ext-deezer-playlist-77", witcher.GetProperty("coverArt").GetString());
    }

    [Fact]
    public async Task GetPlaylists_Twice_SecondHasNoDeezerPlaylists()
    {
        var service = Playlists();
        await Search(service, FindsWitcher());
        Assert.Equal(2, JsonPlaylists(await GetPlaylists(service, OwnPlaylists)).Length);

        AssertUnchanged(await GetPlaylists(service, OwnPlaylists));
    }

    [Fact]
    public async Task GetPlaylists_AfterTheWindow_HasNone()
    {
        var service = Playlists();
        await Search(service, FindsWitcher());
        _time.Now += TimeSpan.FromSeconds(11);

        AssertUnchanged(await GetPlaylists(service, OwnPlaylists));
    }

    [Fact]
    public async Task GetPlaylists_OtherUser_SeesNone()
    {
        // Both users have the feature: each sees only the playlists of their own search
        var service = Playlists(users: "dj3vil,tggl");
        await Search(service, FindsWitcher());

        AssertUnchanged(await GetPlaylists(service, "?u=tggl&p=secret&c=Narjo&f=json"));
        Assert.Equal(2, JsonPlaylists(await GetPlaylists(service, OwnPlaylists)).Length);
    }

    [Fact]
    public async Task GetPlaylists_ForAnotherUsersList_AddsNothing()
    {
        var service = Playlists();
        await Search(service, FindsWitcher());

        AssertUnchanged(await GetPlaylists(service, "?u=dj3vil&username=tggl&p=secret&c=Narjo&f=json"));
        Assert.Equal(2, JsonPlaylists(await GetPlaylists(service, OwnPlaylists)).Length);
    }

    [Fact]
    public async Task GetPlaylists_WaitsForARunningSearch()
    {
        var service = Playlists();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new TaskCompletionSource<List<ExternalPlaylist>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = Search(service, Metadata(() => { asked.TrySetResult(); return found.Task; }));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var getPlaylists = GetPlaylists(service, OwnPlaylists);
        Assert.False(getPlaylists.IsCompleted);
        found.SetResult(new List<ExternalPlaylist> { Witcher() });
        await search;

        Assert.Equal("ext-deezer-playlist-77", JsonPlaylists(await getPlaylists)[1].GetProperty("id").GetString());
    }

    [Fact]
    public async Task GetPlaylists_EmptyQuerySearchRunning_DoesNotWait()
    {
        // A library sync sends search3 with an empty query, which never brings provider playlists
        var service = Playlists();
        service.MaxWait = TimeSpan.FromSeconds(5);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = CreateController("?query=&f=json&u=dj3vil&p=secret&c=Narjo", service, xml: false, Metadata(),
            searchAnswer: () => { asked.TrySetResult(); return answer.Task; }).Search3();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            AssertUnchanged(await GetPlaylists(service, OwnPlaylists).WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            answer.SetResult();
            await search;
        }
    }

    [Fact]
    public async Task GetPlaylists_SearchHangs_AnswersAfterTheWait()
    {
        var service = Playlists();
        service.MaxWait = TimeSpan.FromMilliseconds(200);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var found = new TaskCompletionSource<List<ExternalPlaylist>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = Search(service, Metadata(() => { asked.TrySetResult(); return found.Task; }));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        AssertUnchanged(await GetPlaylists(service, OwnPlaylists));

        found.SetResult(new List<ExternalPlaylist>());
        await search;
    }

    [Fact]
    public async Task TakePlaylists_TwoSearches_ListsEachPlaylistOnce()
    {
        var service = Playlists();
        using var first = service.BeginSearch("dj3vil", "Narjo");
        var take = service.TakePlaylistsAsync("dj3vil", "Narjo", CancellationToken.None);
        // The app's second search3 for the same term starts while getPlaylists waits
        using var second = service.BeginSearch("dj3vil", "Narjo");

        first.Complete(new[] { Witcher() });
        Assert.False(take.IsCompleted);
        second.Complete(new[] { Witcher(), Witcher("78", "Witcher 3") });

        var playlists = await take.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(new[] { "ext-deezer-playlist-77", "ext-deezer-playlist-78" }, playlists.Select(p => p.Id));
    }

    [Fact]
    public async Task TakePlaylists_SearchEndsWithoutAnswer_StopsWaiting()
    {
        var service = Playlists();
        var search = service.BeginSearch("dj3vil", "Narjo");
        var take = service.TakePlaylistsAsync("dj3vil", "Narjo", CancellationToken.None);
        Assert.False(take.IsCompleted);

        search.Dispose();

        Assert.Empty(await take.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task TakePlaylists_Cancelled_StopsWaitingAndForgets()
    {
        var service = Playlists();
        using (var done = service.BeginSearch("dj3vil", "Narjo"))
        {
            done.Complete(new[] { Witcher() });
        }
        using var running = service.BeginSearch("dj3vil", "Narjo");
        using var cancel = new CancellationTokenSource();
        var take = service.TakePlaylistsAsync("dj3vil", "Narjo", cancel.Token);

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => take.WaitAsync(TimeSpan.FromSeconds(4)));
        running.Dispose();
        Assert.Empty(await service.TakePlaylistsAsync("dj3vil", "Narjo", CancellationToken.None));
    }
}
