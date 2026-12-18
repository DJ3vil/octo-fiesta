using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using octo_fiesta.Controllers;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.ListenBrainz;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

/// <summary>
/// The playlists ListenBrainz makes for a listener, found in the library or at the provider and
/// listed with the Subsonic user's own playlists.
/// </summary>
public class ListenBrainzPlaylistsTests
{
    private const string ExplorationId = "ext-listenbrainz-playlist-rob.weekly-exploration";

    private readonly TidalStubHandler _listenBrainz = new();
    private readonly TidalStubHandler _navidrome = new();
    private readonly Mock<IMusicMetadataService> _metadata = new();
    private readonly Mock<ILocalLibraryService> _library = new();

    public ListenBrainzPlaylistsTests()
    {
        _library.Setup(l => l.ParseExternalId(It.IsAny<string>()))
            .Returns<string>(id => id.StartsWith("ext-deezer-")
                ? (true, "deezer", id.Split('-')[2], id.Split('-')[3])
                : (false, null, null, null));
        _library.Setup(l => l.FindLibrarySongAsync(It.IsAny<TrackInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibrarySearchResult(true, null));
        _metadata.Setup(m => m.SearchSongsAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(new List<Song>());
        _metadata.Setup(m => m.SearchAlbumsAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(new List<Album>());
    }

    // ---- settings ----

    [Fact]
    public void Settings_BindFromEnvironmentVariables_KeepingTheOtherDefaultNames()
    {
        const string prefix = "OCTO_LB_TEST_";
        Environment.SetEnvironmentVariable(prefix + "ListenBrainz__Users__admin", "appealing7888");
        Environment.SetEnvironmentVariable(prefix + "ListenBrainz__PlaylistNames__weekly-exploration", "Entdecken");
        Environment.SetEnvironmentVariable(prefix + "ListenBrainz__FreshReleasesDays", "21");
        try
        {
            var settings = new ListenBrainzSettings();
            new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build().GetSection("ListenBrainz").Bind(settings);

            Assert.True(settings.Enabled);
            Assert.Equal("appealing7888", settings.Users["Admin"]);
            Assert.Equal("Entdecken", settings.NameOf("weekly-exploration"));
            Assert.Equal("Weekly Jams", settings.NameOf("weekly-jams"));
            Assert.Equal("Fresh Releases", settings.NameOf("fresh-releases"));
            Assert.Equal(21, settings.FreshReleasesDays);
            Assert.Equal(6, settings.RefreshHours);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "ListenBrainz__Users__admin", null);
            Environment.SetEnvironmentVariable(prefix + "ListenBrainz__PlaylistNames__weekly-exploration", null);
            Environment.SetEnvironmentVariable(prefix + "ListenBrainz__FreshReleasesDays", null);
        }
    }

    [Fact]
    public void Settings_EmptyName_LeavesThePlaylistOut_AndNoUserTurnsTheFeatureOff()
    {
        var settings = new ListenBrainzSettings();
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ListenBrainz:PlaylistNames:weekly-jams"] = ""
        }).Build().GetSection("ListenBrainz").Bind(settings);

        Assert.Null(settings.NameOf("weekly-jams"));
        Assert.False(settings.Enabled);
    }

    // ---- ListenBrainz answers ----

    [Fact]
    public void SelectLatest_KeepsTheNewestOfEachRecurringKind_AndLeavesYearlyOnesOut()
    {
        var playlists = ListenBrainzClient.ParseCreatedFor(JsonDocument.Parse(CreatedForJson).RootElement);
        var latest = ListenBrainzClient.SelectLatest(playlists);

        Assert.Equal(new[] { "weekly-exploration", "weekly-jams" }, latest.Keys.OrderBy(k => k));
        Assert.Equal("11111111-1111-1111-1111-111111111111", latest["weekly-exploration"].Mbid);
        Assert.Equal(new DateTime(2026, 12, 14), latest["weekly-exploration"].Created.Date);
    }

    [Fact]
    public void ParsePlaylistTracks_ReadsTitleArtistsDurationAndRecording()
    {
        var tracks = ListenBrainzClient.ParsePlaylistTracks(JsonDocument.Parse(PlaylistJson).RootElement);

        Assert.Equal(3, tracks.Count);
        var first = tracks[0];
        Assert.Equal("Sulfur", first.Title);
        Assert.Equal("LANDMVRKS", first.Artist);
        Assert.Equal(new[] { "LANDMVRKS" }, first.Artists);
        Assert.Equal(206, first.Duration);
        Assert.Equal("97fd5df5-4e1f-49f4-8b84-994fa88fda5d", first.RecordingMbid);
    }

    [Fact]
    public void ParseFreshReleases_NewestFirst_WithoutAnnouncedOrOlderReleases()
    {
        var releases = ListenBrainzClient.ParseFreshReleases(JsonDocument.Parse(FreshReleasesJson).RootElement,
            new DateOnly(2026, 12, 17), 14);

        Assert.Equal(new[] { "Fiyaaah!", "revelations" }, releases.Select(r => r.Name));
        Assert.Equal("Single", releases[0].PrimaryType);
    }

    // ---- resolution ----

    [Fact]
    public async Task Refresh_TakesLibrarySongsFirst_ThenTheProvider_AndLeavesOutWhatNeitherHas()
    {
        RespondListenBrainz();
        _library.Setup(l => l.FindLibrarySongAsync(It.Is<TrackInfo>(t => t.Title == "Sulfur"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibrarySearchResult(true, LibrarySong("lib-1", "Sulfur", "LANDMVRKS", starred: true)));
        _metadata.Setup(m => m.SearchSongsAsync("Spiritbox Circle With Me", 10))
            .ReturnsAsync(new List<Song> { ProviderSong("2", "Circle With Me", "Spiritbox") });

        var service = Service(FreshReleasesOff());
        Assert.True(await service.RefreshUserAsync("admin", "rob", CancellationToken.None));

        var playlist = Assert.Single(service.GetPlaylists("admin"));
        Assert.Equal(ExplorationId, playlist.Id);
        Assert.Equal("Weekly Exploration", playlist.Name);
        Assert.Equal("ListenBrainz Weekly Exploration, week of 2026-12-14 Mon", playlist.Comment);
        Assert.Equal(2, playlist.Entries.Count);
        Assert.True(playlist.Entries[0].IsLibrary);
        Assert.False(playlist.Entries[0].Library!.Value.TryGetProperty("starred", out _));
        Assert.Equal("2", playlist.Entries[1].External!.ExternalId);
        Assert.Equal("al-1", playlist.CoverArt);
        Assert.Empty(service.GetPlaylists("tggl"));
    }

    [Fact]
    public async Task Refresh_WhenTheLibraryCannotBeSearched_KeepsThePreviousPlaylists()
    {
        RespondListenBrainz();
        var service = Service(FreshReleasesOff());
        var previous = new VirtualPlaylist { Id = ExplorationId, Name = "old", Owner = "admin" };
        service.Store("admin", new[] { previous });
        _library.Setup(l => l.FindLibrarySongAsync(It.IsAny<TrackInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibrarySearchResult(false, null));

        Assert.False(await service.RefreshUserAsync("admin", "rob", CancellationToken.None));
        Assert.Same(previous, Assert.Single(service.GetPlaylists("admin")));
    }

    [Fact]
    public async Task Refresh_WhenListenBrainzIsDown_KeepsThePreviousPlaylists()
    {
        _listenBrainz.Respond("playlists/createdfor", "oops", System.Net.HttpStatusCode.BadGateway);
        var service = Service(FreshReleasesOff());
        var previous = new VirtualPlaylist { Id = ExplorationId, Name = "old", Owner = "admin" };
        service.Store("admin", new[] { previous });

        Assert.False(await service.RefreshUserAsync("admin", "rob", CancellationToken.None));
        Assert.Same(previous, Assert.Single(service.GetPlaylists("admin")));
    }

    [Fact]
    public async Task Refresh_WhenListenBrainzAnswersNoContent_KeepsThePreviousPlaylists()
    {
        // Only the statistics read "no content" as "nothing yet"; here it fails, as before
        _listenBrainz.Respond("playlists/createdfor", "", System.Net.HttpStatusCode.NoContent);
        var service = Service(FreshReleasesOff());
        var previous = new VirtualPlaylist { Id = ExplorationId, Name = "old", Owner = "admin" };
        service.Store("admin", new[] { previous });

        Assert.False(await service.RefreshAllAsync(CancellationToken.None));
        Assert.Same(previous, Assert.Single(service.GetPlaylists("admin")));
    }

    [Fact]
    public async Task FreshReleases_OneSongPerRelease_TitleTrackOfASingle_FirstSongOfAnAlbum_LibraryFirst()
    {
        _listenBrainz.Respond("fresh_releases", FreshReleasesJsonRelativeToToday());
        _metadata.Setup(m => m.SearchAlbumsAsync("Lekkerfaces Fiyaaah!", 10)).ReturnsAsync(new List<Album>
        {
            new() { Title = "Fiyaaah! (Remixes)", Artist = "Lekkerfaces", ExternalProvider = "deezer", ExternalId = "8" },
            new() { Title = "Fiyaaah!", Artist = "Lekkerfaces", ExternalProvider = "deezer", ExternalId = "9" }
        });
        _metadata.Setup(m => m.GetAlbumAsync("deezer", "9")).ReturnsAsync(new Album
        {
            Title = "Fiyaaah!", Artist = "Lekkerfaces", ExternalProvider = "deezer", ExternalId = "9",
            Songs = { ProviderSong("90", "Fiyaaah! (Intro)", "Lekkerfaces"), ProviderSong("91", "Fiyaaah!", "Lekkerfaces") }
        });
        _metadata.Setup(m => m.SearchAlbumsAsync("STARSET revelations", 10)).ReturnsAsync(new List<Album>
        {
            new()
            {
                Title = "revelations", Artist = "STARSET", ExternalProvider = "deezer", ExternalId = "7",
                Songs = { ProviderSong("70", "Opening", "STARSET"), ProviderSong("71", "Second", "STARSET") }
            }
        });
        _library.Setup(l => l.FindLibrarySongAsync(It.Is<TrackInfo>(t => t.Title == "Opening"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LibrarySearchResult(true, LibrarySong("lib-7", "Opening", "STARSET")));

        var settings = new ListenBrainzSettings { Users = { ["admin"] = "rob" } };
        foreach (var kind in new[] { "weekly-exploration", "weekly-jams", "daily-jams" })
        {
            settings.PlaylistNames[kind] = "";
        }

        var service = Service(settings);
        Assert.True(await service.RefreshUserAsync("admin", "rob", CancellationToken.None));

        var playlist = Assert.Single(service.GetPlaylists("admin"));
        Assert.Equal("ext-listenbrainz-playlist-rob.fresh-releases", playlist.Id);
        Assert.Equal("91", playlist.Entries[0].External!.ExternalId);
        Assert.True(playlist.Entries[1].IsLibrary);
        Assert.Equal(2, playlist.Entries.Count);
    }

    [Fact]
    public async Task RefreshAll_WithoutUsers_AsksNothing()
    {
        var service = Service(new ListenBrainzSettings());

        Assert.False(service.Enabled);
        Assert.True(await service.RefreshAllAsync(CancellationToken.None));
        Assert.Empty(_listenBrainz.Requests);
    }

    // ---- Subsonic endpoints ----

    [Fact]
    public async Task GetPlaylists_Json_PutsTheUsersListenBrainzPlaylistsFirst()
    {
        _navidrome.Respond("rest/getPlaylists", Ok("""
            "playlists":{"playlist":[{"id":"pl-1","name":"Mine","owner":"admin","songCount":3}]}
            """));
        var service = StoredService();

        var result = await Controller("?u=admin&f=json", service).GetPlaylists();

        var playlists = Json(result).GetProperty("playlists").GetProperty("playlist");
        Assert.Equal(new[] { ExplorationId, "pl-1" }, playlists.EnumerateArray().Select(p => p.GetProperty("id").GetString()));
        var first = playlists[0];
        Assert.Equal("Weekly Exploration", first.GetProperty("name").GetString());
        Assert.Equal("admin", first.GetProperty("owner").GetString());
        Assert.True(first.GetProperty("readonly").GetBoolean());
        Assert.False(first.GetProperty("public").GetBoolean());
        Assert.Equal(2, first.GetProperty("songCount").GetInt32());
        Assert.Equal(400, first.GetProperty("duration").GetInt32());
        Assert.Equal("al-1", first.GetProperty("coverArt").GetString());
        Assert.False(first.TryGetProperty("entry", out _));
    }

    [Fact]
    public async Task GetPlaylists_Xml_AddsThePlaylistElement()
    {
        _navidrome.Respond("rest/getPlaylists", _ => Xml("""<playlists><playlist id="pl-1" name="Mine" owner="admin"/></playlists>"""));
        var service = StoredService();

        var result = await Controller("?u=admin", service).GetPlaylists();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var playlists = doc.Root!.Elements().Single(e => e.Name.LocalName == "playlists").Elements().ToList();
        Assert.Equal(new[] { ExplorationId, "pl-1" }, playlists.Select(p => p.Attribute("id")!.Value));
        Assert.Equal("true", playlists[0].Attribute("readonly")!.Value);
        Assert.Equal(doc.Root.Name.Namespace, playlists[0].Name.Namespace);
    }

    [Fact]
    public async Task GetPlaylists_OtherUser_GetsTheServersAnswerUnchanged()
    {
        const string body = """{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{"playlist":[{"id":"pl-2","name":"Hers"}]}}}""";
        _navidrome.Respond("rest/getPlaylists", body);
        var service = StoredService();
        var controller = Controller("?u=tggl&f=json", service);
        controller.ControllerContext.HttpContext.Request.Path = "/rest/getPlaylists.view";
        controller.ControllerContext.HttpContext.Request.Method = "GET";

        var result = await controller.GetPlaylists();

        Assert.Equal(body, System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task GetPlaylists_UsernameParameter_DoesNotShowAnotherUsersPlaylists()
    {
        const string body = """{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{}}}""";
        _navidrome.Respond("rest/getPlaylists", body);
        var service = StoredService();
        var controller = Controller("?u=tggl&username=admin&f=json", service);
        controller.ControllerContext.HttpContext.Request.Path = "/rest/getPlaylists.view";
        controller.ControllerContext.HttpContext.Request.Method = "GET";

        var result = await controller.GetPlaylists();

        Assert.Equal(body, System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task GetPlaylist_Owner_GetsLibraryAndProviderEntries()
    {
        var service = StoredService();

        var result = await Controller($"?u=admin&id={ExplorationId}&f=json", service).GetPlaylist();

        var playlist = Json(result).GetProperty("playlist");
        Assert.Equal(ExplorationId, playlist.GetProperty("id").GetString());
        var entries = playlist.GetProperty("entry");
        Assert.Equal(new[] { "lib-1", "ext-deezer-song-2" }, entries.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.Equal("al-1", entries[0].GetProperty("coverArt").GetString());
        Assert.True(entries[1].GetProperty("isExternal").GetBoolean());
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task GetPlaylist_Xml_WritesLibraryEntriesLikeTheServer()
    {
        var service = StoredService();

        var result = await Controller($"?u=admin&id={ExplorationId}", service).GetPlaylist();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var entries = doc.Root!.Elements().Single(e => e.Name.LocalName == "playlist").Elements()
            .Where(e => e.Name.LocalName == "entry").ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal("lib-1", entries[0].Attribute("id")!.Value);
        Assert.Equal("Sulfur", entries[0].Attribute("title")!.Value);
        Assert.Equal("206", entries[0].Attribute("duration")!.Value);
        Assert.Equal("LANDMVRKS", entries[0].Elements().Single(e => e.Name.LocalName == "artists").Attribute("name")!.Value);
        Assert.Equal("ext-deezer-song-2", entries[1].Attribute("id")!.Value);
    }

    [Fact]
    public async Task GetPlaylist_AnotherUser_IsNotFound()
    {
        var service = StoredService();

        var result = await Controller($"?u=tggl&id={ExplorationId}&f=json", service).GetPlaylist();

        Assert.Equal(70, Json(result).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(_navidrome.Requests);
    }

    [Theory]
    [InlineData("updatePlaylist", "playlistId")]
    [InlineData("createPlaylist", "playlistId")]
    [InlineData("deletePlaylist", "id")]
    [InlineData("star", "id")]
    [InlineData("star", "albumId")]
    [InlineData("unstar", "id")]
    public async Task ChangingAListenBrainzPlaylist_IsNotAllowed(string endpoint, string parameter)
    {
        var controller = Controller($"?u=admin&{parameter}={ExplorationId}&f=json", StoredService());

        var result = endpoint switch
        {
            "updatePlaylist" => await controller.UpdatePlaylist(),
            "createPlaylist" => await controller.CreatePlaylist(),
            "deletePlaylist" => await controller.DeletePlaylist(),
            "star" => await controller.Star(),
            _ => await controller.Unstar()
        };

        Assert.Equal(50, Json(result).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task GetAlbum_ListenBrainzPlaylist_IsNotFound_WithoutAskingTheProvider()
    {
        var result = await Controller($"?u=admin&id={ExplorationId}&f=json", StoredService()).GetAlbum();

        Assert.Equal(70, Json(result).GetProperty("error").GetProperty("code").GetInt32());
        _metadata.Verify(m => m.GetAlbumAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _metadata.Verify(m => m.GetPlaylistAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task GetCoverArt_ListenBrainzPlaylist_ShowsItsFirstSongsCover()
    {
        _navidrome.Respond("rest/getCoverArt", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg") }
            }
        });

        var result = await Controller($"?u=admin&id={ExplorationId}", StoredService()).GetCoverArt();

        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<FileContentResult>(result).FileContents);
        Assert.Contains(_navidrome.Requests, r => r.RequestUri!.Query.Contains("id=al-1"));
    }

    [Fact]
    public void PlaylistIds_AreNotProviderPlaylists()
    {
        var id = PlaylistIdHelper.CreateListenBrainzPlaylistId("rob", "Weekly-Exploration");

        Assert.Equal(ExplorationId, id);
        Assert.True(PlaylistIdHelper.IsListenBrainzPlaylist(id));
        Assert.False(PlaylistIdHelper.IsExternalPlaylist(id));
        Assert.False(PlaylistIdHelper.IsListenBrainzPlaylist("ext-deezer-playlist-1"));
    }

    // ---- top artists ----

    private ListenBrainzClient Client()
        => new(TidalTestFactory.HttpClientFactory(_listenBrainz),
            Options.Create(new ListenBrainzSettings { ApiUrl = "http://lb" }), NullLogger<ListenBrainzClient>.Instance);

    [Fact]
    public async Task GetTopArtists_ReadsNamesAndCounts()
    {
        _listenBrainz.Respond("stats/user/", """{"payload":{"artists":[{"artist_name":"Rain Paris","listen_count":173},{"artist_name":"NerdOut","listen_count":90}]}}""");

        var artists = await Client().GetTopArtistsAsync("appealing7888", 50, CancellationToken.None);

        Assert.Equal(new[] { new ListenBrainzArtistCount("Rain Paris", 173), new ListenBrainzArtistCount("NerdOut", 90) }, artists);
        Assert.Contains("1/stats/user/appealing7888/artists?range=quarter&count=50", _listenBrainz.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task GetTopArtists_NoContent_IsEmpty()
    {
        _listenBrainz.Respond("stats/user/", "", System.Net.HttpStatusCode.NoContent);

        var artists = await Client().GetTopArtistsAsync("appealing7888", 50, CancellationToken.None);

        Assert.NotNull(artists);
        Assert.Empty(artists);
    }

    [Fact]
    public async Task GetTopArtists_Error_IsNull()
    {
        _listenBrainz.Respond("stats/user/", "boom", System.Net.HttpStatusCode.InternalServerError);

        Assert.Null(await Client().GetTopArtistsAsync("appealing7888", 50, CancellationToken.None));
    }

    [Fact]
    public void OtherParsers_ReadAnEmptyDocumentAsEmpty()
    {
        var root = JsonDocument.Parse("{}").RootElement;

        Assert.Empty(ListenBrainzClient.ParseCreatedFor(root));
        Assert.Empty(ListenBrainzClient.ParsePlaylistTracks(root));
        Assert.Empty(ListenBrainzClient.ParseFreshReleases(root, new DateOnly(2026, 12, 18), 14));
    }

    // ---- helpers ----

    private ListenBrainzPlaylistService Service(ListenBrainzSettings settings)
    {
        var options = Options.Create(settings);
        var client = new ListenBrainzClient(TidalTestFactory.HttpClientFactory(_listenBrainz), options, NullLogger<ListenBrainzClient>.Instance);
        return new ListenBrainzPlaylistService(client, _metadata.Object, _library.Object, options, NullLogger<ListenBrainzPlaylistService>.Instance)
        {
            PauseBetweenTracks = TimeSpan.Zero
        };
    }

    private static ListenBrainzSettings FreshReleasesOff() => new()
    {
        Users = { ["admin"] = "rob" },
        PlaylistNames = { ["fresh-releases"] = "" }
    };

    /// <summary>A service holding admin's Weekly Exploration: a library song, then a provider song.</summary>
    private ListenBrainzPlaylistService StoredService()
    {
        var service = Service(FreshReleasesOff());
        service.Store("admin", new[]
        {
            new VirtualPlaylist
            {
                Id = ExplorationId, Name = "Weekly Exploration", Owner = "admin",
                Comment = "ListenBrainz Weekly Exploration, week of 2026-12-14 Mon",
                Created = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc),
                Changed = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc),
                Entries = new[]
                {
                    PlaylistEntry.FromLibrary(LibrarySong("lib-1", "Sulfur", "LANDMVRKS")),
                    PlaylistEntry.FromProvider(ProviderSong("2", "Circle With Me", "Spiritbox"))
                }
            }
        });
        return service;
    }

    private void RespondListenBrainz() => _listenBrainz
        .Respond("playlists/createdfor", CreatedForJson)
        .Respond("playlist/11111111-1111-1111-1111-111111111111", PlaylistJson)
        .Respond("playlist/22222222-2222-2222-2222-222222222222", """{"playlist":{"track":[]}}""");

    private static JsonElement LibrarySong(string id, string title, string artist, bool starred = false)
    {
        var json = $$"""
            {"id":"{{id}}","title":"{{title}}","artist":"{{artist}}","album":"A","coverArt":"al-1","duration":206,
             "artists":[{"id":"ar-1","name":"{{artist}}"}]{{(starred ? ",\"starred\":\"2026-01-01T00:00:00Z\"" : "")}}}
            """;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Song ProviderSong(string id, string title, string artist) => new()
    {
        Title = title, Artist = artist, Album = "B", Duration = 194, ExternalProvider = "deezer", ExternalId = id,
        CoverArtUrl = "https://example.org/cover.jpg"
    };

    private SubsonicController Controller(string query, ListenBrainzPlaylistService service)
    {
        var options = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var responseBuilder = new SubsonicResponseBuilder();
        var proxy = new SubsonicProxyService(TidalTestFactory.HttpClientFactory(_navidrome), options,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        var controller = new SubsonicController(
            options,
            _metadata.Object,
            _library.Object,
            Mock.Of<IDownloadService>(),
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, Mock.Of<ILogger<SubsonicModelMapper>>()),
            proxy,
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<ILogger<SubsonicController>>(),
            listenBrainz: service);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString(query);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static string Ok(string content) =>
        "{\"subsonic-response\":{\"status\":\"ok\",\"version\":\"1.16.1\"," + content + "}}";

    private static HttpResponseMessage Xml(string content) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(
            $"""<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1">{content}</subsonic-response>""",
            System.Text.Encoding.UTF8, "application/xml")
    };

    private static JsonElement Json(IActionResult result)
    {
        var body = result switch
        {
            ContentResult content => content.Content!,
            JsonResult json => JsonSerializer.Serialize(json.Value),
            _ => throw new InvalidOperationException($"Unexpected {result.GetType().Name}")
        };
        return JsonDocument.Parse(body).RootElement.GetProperty("subsonic-response");
    }

    private const string CreatedForJson = """
        {"count":4,"offset":0,"playlist_count":4,"playlists":[
          {"playlist":{"identifier":"https://listenbrainz.org/playlist/11111111-1111-1111-1111-111111111111",
            "title":"Weekly Exploration for rob, week of 2026-12-14 Mon","date":"2026-12-14T00:24:56.499362+00:00",
            "extension":{"https://musicbrainz.org/doc/jspf#playlist":{"additional_metadata":{"algorithm_metadata":{"source_patch":"weekly-exploration"}},
              "created_for":"rob","last_modified_at":"2026-12-14T00:24:56.499362+00:00"}},"track":[]}},
          {"playlist":{"identifier":"https://listenbrainz.org/playlist/22222222-2222-2222-2222-222222222222",
            "title":"Weekly Jams for rob, week of 2026-12-14 Mon","date":"2026-12-14T00:20:00+00:00",
            "extension":{"https://musicbrainz.org/doc/jspf#playlist":{"additional_metadata":{"algorithm_metadata":{"source_patch":"weekly-jams"}}}},"track":[]}},
          {"playlist":{"identifier":"https://listenbrainz.org/playlist/33333333-3333-3333-3333-333333333333",
            "title":"Weekly Exploration for rob, week of 2026-12-07 Mon","date":"2026-12-07T00:24:56+00:00",
            "extension":{"https://musicbrainz.org/doc/jspf#playlist":{"additional_metadata":{"algorithm_metadata":{"source_patch":"weekly-exploration"}}}},"track":[]}},
          {"playlist":{"identifier":"https://listenbrainz.org/playlist/44444444-4444-4444-4444-444444444444",
            "title":"Top Discoveries of 2025 for rob","date":"2026-02-22T00:00:00+00:00",
            "extension":{"https://musicbrainz.org/doc/jspf#playlist":{"additional_metadata":{"algorithm_metadata":{"source_patch":"top-discoveries-of-2025"}}}},"track":[]}}
        ]}
        """;

    private const string PlaylistJson = """
        {"playlist":{"title":"Weekly Exploration for rob, week of 2026-12-14 Mon","track":[
          {"title":"Sulfur","creator":"LANDMVRKS","album":"The Darkest Place","duration":206180,
           "identifier":["https://musicbrainz.org/recording/97fd5df5-4e1f-49f4-8b84-994fa88fda5d"],
           "extension":{"https://musicbrainz.org/doc/jspf#track":{"additional_metadata":{"artists":[{"artist_credit_name":"LANDMVRKS","join_phrase":""}]}}}},
          {"title":"Circle With Me","creator":"Spiritbox","duration":194000,
           "identifier":["https://musicbrainz.org/recording/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"]},
          {"title":"Nowhere To Be Found","creator":"Nobody Knows","duration":180000,
           "identifier":["https://musicbrainz.org/recording/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"]}
        ]}}
        """;

    private const string FreshReleasesJson = """
        {"payload":{"user_id":"rob","releases":[
          {"artist_credit_name":"STARSET","release_name":"revelations","release_date":"2026-12-04","release_group_primary_type":"Album"},
          {"artist_credit_name":"Lekkerfaces","release_name":"Fiyaaah!","release_date":"2026-12-10","release_group_primary_type":"Single"},
          {"artist_credit_name":"Future Band","release_name":"Soon","release_date":"2026-12-24","release_group_primary_type":"Album"},
          {"artist_credit_name":"Old Band","release_name":"Long Ago","release_date":"2026-11-01","release_group_primary_type":"Album"}
        ]}}
        """;

    private static string FreshReleasesJsonRelativeToToday()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return $$$"""
            {"payload":{"releases":[
              {"artist_credit_name":"STARSET","release_name":"revelations","release_date":"{{{today.AddDays(-13):yyyy-MM-dd}}}","release_group_primary_type":"Album"},
              {"artist_credit_name":"Lekkerfaces","release_name":"Fiyaaah!","release_date":"{{{today.AddDays(-7):yyyy-MM-dd}}}","release_group_primary_type":"Single"}
            ]}}
            """;
    }
}
