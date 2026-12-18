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

    private static Mock<IMusicMetadataService> Metadata()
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
            .ReturnsAsync(new List<octo_fiesta.Models.Subsonic.ExternalPlaylist>());
        return metadata;
    }

    private static SubsonicController CreateController(string query, SearchSectionsSettings sections, bool xml)
    {
        var settings = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = xml
                    ? new StringContent(LibraryXml, System.Text.Encoding.UTF8, "application/xml")
                    : new StringContent(LibraryJson, System.Text.Encoding.UTF8, "application/json")
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));

        var responseBuilder = new SubsonicResponseBuilder();
        var controller = new SubsonicController(
            settings,
            Metadata().Object,
            new Mock<ILocalLibraryService>().Object,
            new Mock<IDownloadService>().Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, new Mock<ILogger<SubsonicModelMapper>>().Object),
            new SubsonicProxyService(factory.Object, settings, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }),
            new Mock<IHostApplicationLifetime>().Object,
            new Mock<ILogger<SubsonicController>>().Object,
            searchSections: new SearchSectionsService(Options.Create(sections), TimeProvider.System));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString(query);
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
}
