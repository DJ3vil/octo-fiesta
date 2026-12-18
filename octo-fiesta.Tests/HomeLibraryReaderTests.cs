using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Home;

namespace octo_fiesta.Tests;

public class HomeLibraryReaderTests
{
    private static readonly Dictionary<string, string> Auth = new()
    {
        ["u"] = "tggl", ["t"] = "tok", ["s"] = "salt", ["v"] = "1.16.1", ["c"] = "Tempus"
    };

    private static HomeLibraryReader Reader(TidalStubHandler handler) =>
        new(TidalTestFactory.HttpClientFactory(handler),
            Options.Create(new SubsonicSettings { Url = "http://navidrome:4533" }),
            NullLogger<HomeLibraryReader>.Instance);

    private static string Albums(params (string Artist, string Name, int Plays)[] albums)
    {
        var items = string.Join(",", albums.Select(a =>
            "{\"id\":\"x\",\"name\":\"" + a.Name + "\",\"artist\":\"" + a.Artist + "\",\"playCount\":" + a.Plays + "}"));
        return """{"subsonic-response":{"status":"ok","version":"1.16.1","albumList2":{"album":[""" + items + "]}}}";
    }

    private static string Page(int count, string prefix)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":\"" + i + "\",\"name\":\"" + prefix + i + "\",\"artist\":\"Art\"}");
        }
        return """{"subsonic-response":{"status":"ok","albumList2":{"album":[""" + sb + "]}}}";
    }

    private const string EmptyStarred = """{"subsonic-response":{"status":"ok","starred2":{}}}""";

    [Fact]
    public void AuthParameters_KeepsOnlyCredentials()
    {
        var request = new Dictionary<string, string>
        {
            ["u"] = "tggl", ["t"] = "tok", ["s"] = "salt", ["v"] = "1.16.1", ["c"] = "Tempus",
            ["f"] = "xml", ["type"] = "newest", ["size"] = "10", ["narjoSkipExternal"] = "true"
        };

        var auth = HomeLibraryReader.AuthParameters(request);

        Assert.NotNull(auth);
        Assert.Equal(5, auth!.Count);
        Assert.Equal("tggl", auth["u"]);
        Assert.Equal("tok", auth["t"]);
        Assert.Equal("salt", auth["s"]);
        Assert.Equal("1.16.1", auth["v"]);
        Assert.Equal("Tempus", auth["c"]);
    }

    [Fact]
    public void AuthParameters_NoSecret_IsNull()
    {
        var request = new Dictionary<string, string> { ["u"] = "tggl", ["v"] = "1.16.1", ["c"] = "Tempus" };

        Assert.Null(HomeLibraryReader.AuthParameters(request));
    }

    [Theory]
    [InlineData("p", "enc:7365637265")]
    [InlineData("apiKey", "k1")]
    public void AuthParameters_PasswordOrApiKey_Suffices(string key, string value)
    {
        var request = new Dictionary<string, string> { ["u"] = "tggl", [key] = value };

        var auth = HomeLibraryReader.AuthParameters(request);

        Assert.NotNull(auth);
        Assert.Equal(value, auth![key]);
    }

    [Fact]
    public async Task Read_SumsPlaysPerArtist()
    {
        var handler = new TidalStubHandler()
            .Respond("type=frequent", Albums(("A", "Alb1", 3), ("B", "Alb", 5), ("A", "Alb2", 4), ("C", "Alb", 0)))
            .Respond("getStarred2", EmptyStarred)
            .Respond("type=alphabeticalByName", Albums());

        var result = await Reader(handler).ReadAsync(Auth, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(["A", "B"], result!.PlayedArtists);
    }

    [Fact]
    public async Task Read_StarredArtistsFirstThenAlbumAndSongArtists()
    {
        var starred = """
            {"subsonic-response":{"status":"ok","starred2":{
              "artist":[{"name":"X"}],
              "album":[{"artist":"Y"}],
              "song":[{"artist":"Z"},{"artist":"W"},{"artist":"W"}]}}}
            """;
        var handler = new TidalStubHandler()
            .Respond("type=frequent", Albums())
            .Respond("getStarred2", starred)
            .Respond("type=alphabeticalByName", Albums());

        var result = await Reader(handler).ReadAsync(Auth, CancellationToken.None);

        Assert.Equal(["X", "Y", "W", "Z"], result!.StarredArtists);
    }

    [Fact]
    public async Task Read_PagesThroughTheWholeLibrary()
    {
        var handler = new TidalStubHandler()
            .Respond("type=frequent", Albums())
            .Respond("getStarred2", EmptyStarred)
            .Respond("offset=500", Page(3, "b"))
            .Respond("offset=0", Page(500, "a"));

        var result = await Reader(handler).ReadAsync(Auth, CancellationToken.None);

        Assert.Equal(503, result!.LibraryAlbumKeys.Count);
        Assert.Equal(2, handler.Requests.Count(r => r.RequestUri!.ToString().Contains("alphabeticalByName")));
    }

    [Fact]
    public async Task Read_SendsTheRequestsCredentials()
    {
        var handler = new TidalStubHandler()
            .Respond("type=frequent", Albums())
            .Respond("getStarred2", EmptyStarred)
            .Respond("type=alphabeticalByName", Albums());

        await Reader(handler).ReadAsync(Auth, CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        foreach (var request in handler.Requests)
        {
            var url = request.RequestUri!.ToString();
            Assert.Contains("u=tggl", url);
            Assert.Contains("t=tok", url);
            Assert.Contains("s=salt", url);
            Assert.Contains("c=Tempus", url);
            Assert.Contains("f=json", url);
        }
    }

    [Fact]
    public async Task Read_NavidromeError_IsNull()
    {
        var handler = new TidalStubHandler()
            .Respond("type=frequent", Albums())
            .Respond("getStarred2", "boom", HttpStatusCode.InternalServerError)
            .Respond("type=alphabeticalByName", Albums());

        Assert.Null(await Reader(handler).ReadAsync(Auth, CancellationToken.None));
    }

    [Fact]
    public async Task Read_FailedStatus_IsNull()
    {
        var failed = """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Wrong"}}}""";
        var handler = new TidalStubHandler()
            .Respond("type=frequent", failed)
            .Respond("getStarred2", EmptyStarred)
            .Respond("type=alphabeticalByName", Albums());

        Assert.Null(await Reader(handler).ReadAsync(Auth, CancellationToken.None));
    }
}
