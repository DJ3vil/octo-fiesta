using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using Moq;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

public class PlaylistCuratorTests
{
    [Fact]
    public void ArtistShowsWhereThePlaylistComesFrom()
    {
        var deezer = new ExternalPlaylist { Provider = "deezer", CuratorName = "Alexandre" };
        var tidal = new ExternalPlaylist { Provider = "tidal", CuratorName = "TIDAL Hip Hop" };

        Assert.Equal("🎵 Deezer Alexandre", PlaylistCurator.ArtistName(deezer));
        Assert.Equal("curator-deezer-alexandre", PlaylistCurator.ArtistId(deezer));
        Assert.Equal("🎵 Tidal TIDAL Hip Hop", PlaylistCurator.ArtistName(tidal));
        Assert.Equal("curator-tidal-tidal-hip-hop", PlaylistCurator.ArtistId(tidal));
        Assert.Equal("🎵 Tidal", PlaylistCurator.NameFromId(PlaylistCurator.ArtistId(tidal)));
    }

    [Fact]
    public void OwnerName_DropsTheNoteSign()
    {
        Assert.Equal("Deezer Herik", PlaylistCurator.OwnerName(new ExternalPlaylist { Provider = "deezer", CuratorName = "Herik" }));
        Assert.Equal("Deezer", PlaylistCurator.OwnerName(new ExternalPlaylist { Provider = "deezer" }));
    }

    [Fact]
    public void ProviderPlaylistInThePlaylists_HasCoverArtOnlyWithACover()
    {
        var builder = new SubsonicResponseBuilder();
        var withCover = new ExternalPlaylist { Id = "ext-deezer-playlist-77", Name = "Witcher 2", Provider = "deezer", CoverUrl = "https://cdn.example/witcher.jpg" };
        var withoutCover = new ExternalPlaylist { Id = "ext-deezer-playlist-78", Name = "Witcher 3", Provider = "deezer" };

        Assert.Equal("ext-deezer-playlist-77", builder.ConvertExternalPlaylistToJson(withCover)["coverArt"]);
        Assert.False(builder.ConvertExternalPlaylistToJson(withoutCover).ContainsKey("coverArt"));
        Assert.Equal("ext-deezer-playlist-77", builder.ConvertExternalPlaylistToXml(withCover, XNamespace.None).Attribute("coverArt")?.Value);
        Assert.Null(builder.ConvertExternalPlaylistToXml(withoutCover, XNamespace.None).Attribute("coverArt"));
    }

    [Fact]
    public async Task OpeningTheCurator_ShowsItsNameInsteadOfAnError()
    {
        var controller = SubsonicControllerItemInfoTests.CreateController(SubsonicControllerItemInfoTests.LibraryMock(false, "artist"),
            new Mock<IMusicMetadataService>(), "?id=curator-tidal-tidal-hip-hop&f=json", out var proxied);

        var result = await controller.GetArtist();

        var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
        var artist = json.RootElement.GetProperty("subsonic-response").GetProperty("artist");
        Assert.Equal("🎵 Tidal", artist.GetProperty("name").GetString());
        Assert.Equal(0, artist.GetProperty("albumCount").GetInt32());
        Assert.Empty(proxied);
    }

    [Fact]
    public async Task CuratorInfo_IsEmptyInsteadOfAnError()
    {
        var controller = SubsonicControllerItemInfoTests.CreateController(SubsonicControllerItemInfoTests.LibraryMock(false, "artist"),
            new Mock<IMusicMetadataService>(), "?id=curator-deezer-alexandre", out var proxied);

        var result = await controller.GetArtistInfo2();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        Assert.Equal("ok", doc.Root!.Attribute("status")!.Value);
        Assert.Empty(proxied);
    }
}
