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
using octo_fiesta.Middleware;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Audiobooks;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Tests;

/// <summary>
/// The audiobook wishlist: one playlist per Subsonic user, kept by octo-fiesta, whose entries are
/// the wished episodes with their status. Playing an audiobook song wishes its whole episode.
/// </summary>
public class AudiobookWishlistTests : IDisposable
{
    private const string AlbumId = "633218621";
    private const string EpisodeTitle = "Folge 133: Rüsselchens Rettung";
    private const string TgglWishlist = "ext-wishlist-playlist-tggl";
    private const string OkBody = """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "abwish-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly TestTime _time = new(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
    private readonly TidalStubHandler _navidrome = new();
    private readonly Mock<IMusicMetadataService> _metadata = new();
    private readonly Mock<ILocalLibraryService> _library = new();
    private readonly Mock<IDownloadService> _download = new();
    private readonly AudiobookWishlistStore _store;

    public AudiobookWishlistTests()
    {
        _root = Path.Combine(_dir, "hoerspiele");
        Directory.CreateDirectory(_root);
        _store = new AudiobookWishlistStore(Path.Combine(_dir, ".audiobook-wishes.json"), _time);

        _library.Setup(l => l.ParseExternalId(It.IsAny<string>())).Returns<string>(ParseExternalId);
        _library.Setup(l => l.ParseSongId(It.IsAny<string>())).Returns<string>(id =>
        {
            var (isExternal, provider, _, externalId) = ParseExternalId(id);
            return (isExternal, provider, externalId);
        });
        _library.Setup(l => l.GetLocalIdForExternalSongAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string?)null);

        // Two chapters of an audiobook episode (Deezer genre 457) and a music song
        _metadata.Setup(m => m.GetSongAsync("deezer", "11")).ReturnsAsync(() => Chapter("11", 1));
        _metadata.Setup(m => m.GetSongAsync("deezer", "12")).ReturnsAsync(() => Chapter("12", 2));
        _metadata.Setup(m => m.GetSongAsync("deezer", "99")).ReturnsAsync(() => new Song
        {
            Title = "Sulfur", Artist = "LANDMVRKS", Album = "The Darkest Place", AlbumId = "ext-deezer-album-500",
            GenreIds = { 152 }, ExternalProvider = "deezer", ExternalId = "99"
        });
        _metadata.Setup(m => m.GetAlbumAsync("deezer", AlbumId)).ReturnsAsync(() => Episode());
        _download.Setup(d => d.DownloadAndStreamAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((Stream)new MemoryStream(new byte[] { 1, 2, 3 }), "song.mp3"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---- getPlaylists ----

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public async Task GetPlaylists_ListsTheEmptyWishlistFirst_ForTheAskingUser(string format)
    {
        if (format == "json")
        {
            _navidrome.Respond("rest/getPlaylists", """
                {"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{"playlist":[{"id":"pl-1","name":"Mine","owner":"tggl"}]}}}
                """);
        }
        else
        {
            _navidrome.Respond("rest/getPlaylists", _ => Xml("""<playlists><playlist id="pl-1" name="Mine" owner="tggl"/></playlists>"""));
        }

        var result = await Controller($"?u=tggl&f={format}").GetPlaylists();

        var playlists = PlaylistsOf(result, format);
        Assert.Equal(new[] { TgglWishlist, "pl-1" }, playlists.Select(p => p["id"]));
        Assert.Equal("Hörspiel-Wünsche", playlists[0]["name"]);
        Assert.Equal("tggl", playlists[0]["owner"]);
        Assert.Equal("false", playlists[0]["readonly"]);
        Assert.Equal("0", playlists[0]["songCount"]);
    }

    [Fact]
    public async Task GetPlaylists_NoWishlist_WhenFeatureOff()
    {
        const string body = """{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{"playlist":[{"id":"pl-1","name":"Mine"}]}}}""";
        _navidrome.Respond("rest/getPlaylists", body);

        var result = await Controller("?u=tggl&f=json", Off()).GetPlaylists();

        Assert.Equal(body, System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task GetPlaylists_ForAnotherUsername_ShowsNoWishlist()
    {
        const string body = """{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{}}}""";
        _navidrome.Respond("rest/getPlaylists", body);
        _store.Add(Wish("anna", "1"));

        var result = await Controller("?u=tggl&username=anna&f=json").GetPlaylists();

        Assert.Equal(body, System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents));
    }

    [Fact]
    public async Task GetPlaylists_CountsTheUsersWishes_AndTheUserNameCaseDoesNotMatter()
    {
        _navidrome.Respond("rest/getPlaylists", """{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{}}}""");
        _store.Add(Wish("tggl", "1"));
        _store.Add(Wish("anna", "2"));

        var result = await Controller("?u=Tggl&f=json").GetPlaylists();

        var playlist = Assert.Single(PlaylistsOf(result, "json"));
        Assert.Equal(TgglWishlist, playlist["id"]);
        Assert.Equal("Tggl", playlist["owner"]);
        Assert.Equal("1", playlist["songCount"]);
    }

    // ---- getPlaylist ----

    [Fact]
    public async Task GetPlaylist_ShowsWaitingWish_WithAlbumTitleAndStatus()
    {
        await Controller($"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-12&f=json").UpdatePlaylist();

        var result = await Controller($"?u=tggl&id={TgglWishlist}&f=json").GetPlaylist();

        var playlist = Json(result).GetProperty("playlist");
        Assert.Equal(TgglWishlist, playlist.GetProperty("id").GetString());
        Assert.Equal("Hörspiel-Wünsche", playlist.GetProperty("name").GetString());
        Assert.Equal("tggl", playlist.GetProperty("owner").GetString());
        Assert.False(playlist.GetProperty("readonly").GetBoolean());
        var entry = Assert.Single(playlist.GetProperty("entry").EnumerateArray());
        Assert.Equal("Folge 133: Rüsselchens Rettung – wartet", entry.GetProperty("title").GetString());
        Assert.Equal("ext-deezer-song-11", entry.GetProperty("id").GetString());
        Assert.Equal(EpisodeTitle, entry.GetProperty("album").GetString());
        Assert.Equal($"ext-deezer-album-{AlbumId}", entry.GetProperty("albumId").GetString());
        Assert.Equal("Paw Patrol", entry.GetProperty("artist").GetString());
        Assert.Equal(1800, entry.GetProperty("duration").GetInt32());
        Assert.Equal("ext-deezer-song-11", entry.GetProperty("coverArt").GetString());
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task GetPlaylist_Xml_ShowsDownloadingAndFailedWishes_WithAShortError()
    {
        _store.Add(Wish("tggl", "1"));
        _store.Add(Wish("tggl", "2"));
        _store.Add(Wish("tggl", "3"));
        _store.MarkDownloading("1");
        var longError = "IOException: " + new string('x', 150);
        for (var i = 0; i < 3; i++)
        {
            _store.MarkFailed("2", longError);
            _store.MarkFailed("3", null!);
        }

        var result = await Controller($"?u=tggl&id={TgglWishlist}").GetPlaylist();

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var playlist = doc.Root!.Elements().Single(e => e.Name.LocalName == "playlist");
        Assert.Equal("false", playlist.Attribute("readonly")!.Value);
        var titles = playlist.Elements().Where(e => e.Name.LocalName == "entry").Select(e => e.Attribute("title")!.Value).ToList();
        // Newest first
        Assert.Equal(3, titles.Count);
        Assert.Equal("Folge 3 – Fehler", titles[0]);
        var failed = "Folge 2 – Fehler: ";
        Assert.StartsWith(failed + "IOException: xxx", titles[1]);
        Assert.Equal(failed.Length + 80, titles[1].Length);
        Assert.Equal("Folge 1 – lädt", titles[2]);
    }

    [Fact]
    public async Task GetPlaylist_WaitingAfterAFailedAttempt_ShowsTheError()
    {
        _store.Add(Wish("tggl", "1"));
        _store.Add(Wish("tggl", "2"));
        _store.MarkFailed("1", "HttpRequestException: provider down");
        _store.MarkFailed("2", "IOException: " + new string('x', 150));

        var playlist = Json(await Controller($"?u=tggl&id={TgglWishlist}&f=json").GetPlaylist()).GetProperty("playlist");

        var titles = playlist.GetProperty("entry").EnumerateArray().Select(e => e.GetProperty("title").GetString()!).ToList();
        Assert.Equal("Folge 1 – wartet (Fehler: HttpRequestException: provider down)", titles[1]);
        var waiting = "Folge 2 – wartet (Fehler: ";
        Assert.StartsWith(waiting + "IOException: xxx", titles[0]);
        Assert.Equal(waiting.Length + 80 + 1, titles[0].Length);
        Assert.EndsWith("…)", titles[0]);
    }

    [Fact]
    public async Task GetPlaylist_NewestFirst_SoAFinishedOlderWishKeepsTheIndexesOfNewerOnes()
    {
        _store.Add(Wish("tggl", "1"));
        _store.Add(Wish("tggl", "2"));
        _store.Add(Wish("tggl", "3"));

        var before = Json(await Controller($"?u=tggl&id={TgglWishlist}&f=json").GetPlaylist()).GetProperty("playlist");
        Assert.Equal(new[] { "Folge 3", "Folge 2", "Folge 1" },
            before.GetProperty("entry").EnumerateArray().Select(e => e.GetProperty("album").GetString()));

        // The oldest wish is downloaded while the client still shows the list above
        _store.MarkDone("1");
        var result = await Controller($"?u=tggl&playlistId={TgglWishlist}&songIndexToRemove=1&f=json").UpdatePlaylist();

        Assert.Equal("ok", Json(result).GetProperty("status").GetString());
        Assert.Equal("3", Assert.Single(_store.For("tggl")).AlbumId);
    }

    [Fact]
    public async Task GetPlaylist_OtherUsersWishlist_IsNotFound()
    {
        _store.Add(Wish("tggl", "1"));

        var result = await Controller($"?u=anna&id={TgglWishlist}&f=json").GetPlaylist();

        var error = Json(result).GetProperty("error");
        Assert.Equal(70, error.GetProperty("code").GetInt32());
        Assert.Equal("Playlist not found", error.GetProperty("message").GetString());
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task GetPlaylist_UserNameCase_SharesOneList()
    {
        await Controller($"?u=Tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        var result = await Controller("?u=tggl&id=ext-wishlist-playlist-TGGL&f=json").GetPlaylist();

        Assert.Single(Json(result).GetProperty("playlist").GetProperty("entry").EnumerateArray());
        Assert.Single(_store.For("tggl"));
    }

    // ---- updatePlaylist / createPlaylist ----

    [Fact]
    public async Task UpdatePlaylist_AddsTheAlbumOfAnExternalSong_Once()
    {
        var result = await Controller(
            $"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-11&songIdToAdd=ext-deezer-song-12&name=Renamed&f=json")
            .UpdatePlaylist();

        Assert.Equal("ok", Json(result).GetProperty("status").GetString());
        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal(AlbumId, wish.AlbumId);
        Assert.Equal("deezer", wish.Provider);
        Assert.Equal("11", wish.FirstSongId);
        Assert.Equal(EpisodeTitle, wish.Title);
        Assert.Equal("Paw Patrol", wish.Artist);
        Assert.Equal(1800, wish.Duration);
        Assert.Equal("https://example.org/cover.jpg", wish.CoverArtUrl);
        Assert.Equal(WishState.Waiting, wish.State);
        Assert.Equal(_time.Now.UtcDateTime, wish.NextAttemptUtc);

        var again = await Controller($"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-12&f=json").UpdatePlaylist();

        // Already wished is no failure
        Assert.Equal("ok", Json(again).GetProperty("status").GetString());
        Assert.Single(_store.For("tggl"));
        _metadata.Verify(m => m.GetAlbumAsync("deezer", AlbumId), Times.Once);
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task UpdatePlaylist_IgnoresLibrarySongs()
    {
        var result = await Controller(
            $"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=lib-1&songIdToAdd=ext-qobuz-song-5&songIdToAdd=ext-deezer-album-{AlbumId}&f=json")
            .UpdatePlaylist();

        Assert.Equal("ok", Json(result).GetProperty("status").GetString());
        Assert.Empty(_store.For("tggl"));
        _metadata.Verify(m => m.GetSongAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task UpdatePlaylist_AlbumWithoutGenre_IsStillWished()
    {
        _metadata.Setup(m => m.GetSongAsync("deezer", "11")).ReturnsAsync(() =>
        {
            var song = Chapter("11", 1);
            song.GenreIds.Clear();
            return song;
        });

        await Controller($"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        Assert.Single(_store.For("tggl"));
    }

    [Theory]
    [InlineData("song not found")]
    [InlineData("song lookup fails")]
    [InlineData("song without album")]
    [InlineData("album not found")]
    public async Task UpdatePlaylist_SongThatCannotBeWished_AnswersAnError_AndWishesNothing(string failure)
    {
        switch (failure)
        {
            case "song not found":
                _metadata.Setup(m => m.GetSongAsync("deezer", "11")).ReturnsAsync((Song?)null);
                break;
            case "song lookup fails":
                _metadata.Setup(m => m.GetSongAsync("deezer", "11")).ThrowsAsync(new HttpRequestException("provider down"));
                break;
            case "song without album":
                _metadata.Setup(m => m.GetSongAsync("deezer", "11")).ReturnsAsync(() =>
                {
                    var song = Chapter("11", 1);
                    song.AlbumId = null;
                    return song;
                });
                break;
            default:
                _metadata.Setup(m => m.GetAlbumAsync("deezer", AlbumId)).ReturnsAsync((Album?)null);
                break;
        }

        var result = await Controller($"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        var error = Json(result).GetProperty("error");
        Assert.Equal(0, error.GetProperty("code").GetInt32());
        Assert.Equal("Some songs could not be wished, try again later", error.GetProperty("message").GetString());
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task UpdatePlaylist_OneSongFails_AnswersAnError_AndTheOtherIsWished()
    {
        _metadata.Setup(m => m.GetSongAsync("deezer", "77")).ReturnsAsync((Song?)null);

        var result = await Controller(
            $"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-77&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        Assert.Equal(0, Json(result).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(AlbumId, Assert.Single(_store.For("tggl")).AlbumId);
    }

    [Fact]
    public async Task UpdatePlaylist_EpisodeAlreadyInTheFolder_IsOk_AndNotWished()
    {
        var folder = Path.Combine(_root, "Paw Patrol", "Paw Patrol", "133 - Rüsselchens Rettung");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "01 - Kapitel 1.mp3"), "x");

        var result = await Controller($"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        Assert.Equal("ok", Json(result).GetProperty("status").GetString());
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task UpdatePlaylist_WishingAFailedEpisodeAgain_StartsItOverForEveryone()
    {
        foreach (var owner in new[] { "tggl", "anna" })
        {
            var wish = Wish(owner, "1");
            wish.AlbumId = AlbumId;
            _store.Add(wish);
        }
        for (var i = 0; i < 3; i++)
        {
            _store.MarkFailed(AlbumId, "IOException: disk full");
        }
        _time.Now = _time.Now.AddDays(2);

        var result = await Controller($"?u=tggl&playlistId={TgglWishlist}&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        Assert.Equal("ok", Json(result).GetProperty("status").GetString());
        foreach (var owner in new[] { "tggl", "anna" })
        {
            var wish = Assert.Single(_store.For(owner));
            Assert.Equal(WishState.Waiting, wish.State);
            Assert.Equal(0, wish.Attempts);
            Assert.Null(wish.Error);
            Assert.Equal(_time.Now.UtcDateTime, wish.NextAttemptUtc);
        }
    }

    [Fact]
    public async Task CreatePlaylist_OnWishlist_SongThatCannotBeWished_AnswersAnError()
    {
        _metadata.Setup(m => m.GetSongAsync("deezer", "12")).ReturnsAsync((Song?)null);

        var result = await Controller($"?u=tggl&playlistId={TgglWishlist}&songId=ext-deezer-song-12&f=json").CreatePlaylist();

        var error = Json(result).GetProperty("error");
        Assert.Equal(0, error.GetProperty("code").GetInt32());
        Assert.Equal("Some songs could not be wished, try again later", error.GetProperty("message").GetString());
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task UpdatePlaylist_OtherUsersWishlist_IsRefused_AndNothingChanges()
    {
        _store.Add(Wish("tggl", "1"));

        var result = await Controller(
            $"?u=anna&playlistId={TgglWishlist}&songIndexToRemove=0&songIdToAdd=ext-deezer-song-11&f=json").UpdatePlaylist();

        var error = Json(result).GetProperty("error");
        Assert.Equal(70, error.GetProperty("code").GetInt32());
        Assert.Equal("Playlist not found", error.GetProperty("message").GetString());
        Assert.Equal("1", Assert.Single(_store.For("tggl")).AlbumId);
        Assert.Empty(_store.For("anna"));
        _metadata.Verify(m => m.GetSongAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task UpdatePlaylist_RemovesAWaitingWish_ByIndex()
    {
        _store.Add(Wish("tggl", "1"));
        _store.Add(Wish("tggl", "2"));
        _store.Add(Wish("tggl", "3"));

        // The list shows 3, 2, 1
        var result = await Controller(
            $"?u=tggl&playlistId={TgglWishlist}&songIndexToRemove=0&songIndexToRemove=1&f=json").UpdatePlaylist();

        Assert.Equal("ok", Json(result).GetProperty("status").GetString());
        Assert.Equal("1", Assert.Single(_store.For("tggl")).AlbumId);
    }

    [Fact]
    public async Task UpdatePlaylist_RemoveWhileDownloading_IsRefused()
    {
        _store.Add(Wish("tggl", "1"));
        _store.Add(Wish("tggl", "2"));
        _store.MarkDownloading("1");

        var result = await Controller(
            $"?u=tggl&playlistId={TgglWishlist}&songIndexToRemove=0&songIndexToRemove=1&songIdToAdd=ext-deezer-song-11&f=json")
            .UpdatePlaylist();

        var error = Json(result).GetProperty("error");
        Assert.Equal(50, error.GetProperty("code").GetInt32());
        Assert.Equal("A wish that is downloading cannot be removed", error.GetProperty("message").GetString());
        Assert.Equal(new[] { "1", "2" }, _store.For("tggl").Select(w => w.AlbumId));
        Assert.Empty(_navidrome.Requests);

        // The download finishes, then the wish is gone from the list
        _store.MarkDone("1");
        var playlist = Json(await Controller($"?u=tggl&id={TgglWishlist}&f=json").GetPlaylist()).GetProperty("playlist");
        Assert.Equal("Folge 2 – wartet", Assert.Single(playlist.GetProperty("entry").EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task CreatePlaylist_OnWishlist_AddsSongs()
    {
        _store.Add(Wish("tggl", "1"));

        var result = await Controller(
            $"?u=tggl&playlistId={TgglWishlist}&name=Renamed&songId=ext-deezer-song-12&f=json").CreatePlaylist();

        var playlist = Json(result).GetProperty("playlist");
        Assert.Equal(TgglWishlist, playlist.GetProperty("id").GetString());
        Assert.Equal("Hörspiel-Wünsche", playlist.GetProperty("name").GetString());
        Assert.Equal(2, playlist.GetProperty("entry").GetArrayLength());
        Assert.Equal(new[] { "1", AlbumId }, _store.For("tggl").Select(w => w.AlbumId));
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task CreatePlaylist_OtherUsersWishlist_IsRefused_AndNothingChanges()
    {
        _store.Add(Wish("tggl", "1"));

        var result = await Controller($"?u=anna&playlistId={TgglWishlist}&songId=ext-deezer-song-11&f=json").CreatePlaylist();

        Assert.Equal(70, Json(result).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("1", Assert.Single(_store.For("tggl")).AlbumId);
        Assert.Empty(_store.For("anna"));
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task DeletePlaylist_Wishlist_IsRefused()
    {
        _store.Add(Wish("tggl", "1"));

        var result = await Controller($"?u=tggl&id={TgglWishlist}&f=json").DeletePlaylist();

        var error = Json(result).GetProperty("error");
        Assert.Equal(50, error.GetProperty("code").GetInt32());
        Assert.Equal("The wishlist cannot be deleted", error.GetProperty("message").GetString());
        Assert.Single(_store.For("tggl"));
        Assert.Empty(_navidrome.Requests);
    }

    [Fact]
    public async Task DeletePlaylist_OtherUsersWishlist_IsNotFound()
    {
        var result = await Controller($"?u=anna&id={TgglWishlist}&f=json").DeletePlaylist();

        Assert.Equal(70, Json(result).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(_navidrome.Requests);
    }

    [Theory]
    [InlineData("getPlaylist", "id")]
    [InlineData("updatePlaylist", "playlistId")]
    [InlineData("createPlaylist", "playlistId")]
    [InlineData("deletePlaylist", "id")]
    public async Task FeatureOff_WishlistIds_GoToTheServerAsBefore(string endpoint, string parameter)
    {
        _navidrome.Respond("rest/", OkBody);
        var controller = Controller($"?u=tggl&{parameter}={TgglWishlist}&songIdToAdd=lib-1&songId=lib-1&f=json",
            Off(), $"/rest/{endpoint}.view");

        _ = endpoint switch
        {
            "getPlaylist" => await controller.GetPlaylist(),
            "updatePlaylist" => await controller.UpdatePlaylist(),
            "createPlaylist" => await controller.CreatePlaylist(),
            _ => await controller.DeletePlaylist()
        };

        Assert.Contains(_navidrome.Requests, r => r.RequestUri!.AbsolutePath.StartsWith($"/rest/{endpoint}"));
        Assert.Empty(_store.For("tggl"));
    }

    // ---- stream / download: playing fetches the whole episode ----

    [Fact]
    public async Task Stream_AudiobookSong_AddsWishForItsAlbum()
    {
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", path: "/rest/stream.view");

        var result = await controller.Stream();
        await controller.PlayedAudiobookWish;

        Assert.IsType<FileStreamResult>(result);
        var wish = Assert.Single(_store.For("tggl"));
        Assert.Equal(AlbumId, wish.AlbumId);
        Assert.Equal("11", wish.FirstSongId);
        Assert.Empty(_store.For("anna"));

        // Playing it again changes nothing
        var again = Controller("?u=tggl&id=ext-deezer-song-11", path: "/rest/stream.view");
        await again.Stream();
        await again.PlayedAudiobookWish;
        Assert.Single(_store.For("tggl"));
    }

    [Fact]
    public async Task Stream_AudiobookSong_ServesWithoutWaitingForTheWish()
    {
        var album = new TaskCompletionSource<Album?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _metadata.Setup(m => m.GetAlbumAsync("deezer", AlbumId)).Returns(album.Task);
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", path: "/rest/stream.view");

        var result = await controller.Stream();

        Assert.IsType<FileStreamResult>(result);
        Assert.False(controller.PlayedAudiobookWish.IsCompleted);
        album.SetResult(Episode());
        await controller.PlayedAudiobookWish;
        Assert.Single(_store.For("tggl"));
    }

    [Fact]
    public async Task Stream_AudiobookSong_NoWish_WhenFolderExists()
    {
        var folder = Path.Combine(_root, "Paw Patrol", "Paw Patrol", "133 - Rüsselchens Rettung");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "01 - Kapitel 1.mp3"), "x");
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", path: "/rest/stream.view");

        var result = await controller.Stream();
        await controller.PlayedAudiobookWish;

        Assert.IsType<FileStreamResult>(result);
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task Stream_AudiobookSong_FolderWithoutAudio_StillWishes()
    {
        var folder = Path.Combine(_root, "Paw Patrol", "Paw Patrol", "133 - Rüsselchens Rettung");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "cover.jpg"), "x");
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", path: "/rest/stream.view");

        await controller.Stream();
        await controller.PlayedAudiobookWish;

        Assert.Single(_store.For("tggl"));
    }

    [Fact]
    public async Task Stream_MusicSong_NoWish()
    {
        var controller = Controller("?u=tggl&id=ext-deezer-song-99", path: "/rest/stream.view");

        var result = await controller.Stream();
        await controller.PlayedAudiobookWish;

        Assert.IsType<FileStreamResult>(result);
        Assert.Empty(_store.For("tggl"));
        _metadata.Verify(m => m.GetAlbumAsync("deezer", "500"), Times.Never);
    }

    [Fact]
    public async Task Stream_WhenTheWishFails_PlaysAnyway_AndTheErrorIsOnlyLogged()
    {
        _metadata.Setup(m => m.GetAlbumAsync("deezer", AlbumId)).ThrowsAsync(new HttpRequestException("https://api.deezer.com/album?token=secret"));
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", path: "/rest/stream.view");

        var result = await controller.Stream();
        await controller.PlayedAudiobookWish;

        Assert.IsType<FileStreamResult>(result);
        Assert.Empty(_store.For("tggl"));
    }

    [Fact]
    public async Task Stream_FeatureOff_LooksForNoWish()
    {
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", Off(), "/rest/stream.view");

        var result = await controller.Stream();

        Assert.IsType<FileStreamResult>(result);
        Assert.True(controller.PlayedAudiobookWish.IsCompleted);
        Assert.Empty(_store.For("tggl"));
        _metadata.Verify(m => m.GetAlbumAsync("deezer", AlbumId), Times.Never);
    }

    [Fact]
    public async Task Download_AudiobookSong_AddsWishForItsAlbum()
    {
        var controller = Controller("?u=tggl&id=ext-deezer-song-12", path: "/rest/download.view");

        var result = await controller.Download();
        await controller.PlayedAudiobookWish;

        Assert.IsType<FileStreamResult>(result);
        Assert.Equal(AlbumId, Assert.Single(_store.For("tggl")).AlbumId);
    }

    // ---- authentication ----

    [Theory]
    [InlineData("u=tggl")]
    [InlineData("u=tggl&p=wrong")]
    public async Task UpdatePlaylist_OnAWishlist_WithoutValidCredentials_NeverReachesTheController(string credentials)
    {
        var navidrome = new TidalStubHandler().Respond("rest/ping",
            """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":40,"message":"Wrong username or password"}}}""");
        var settings = Options.Create(new SubsonicSettings { Url = "http://navidrome:4533" });
        var reached = false;
        var middleware = new SubsonicAuthenticationMiddleware(_ =>
            {
                reached = true;
                return Task.CompletedTask;
            },
            NullLogger<SubsonicAuthenticationMiddleware>.Instance, settings, TidalTestFactory.HttpClientFactory(navidrome));
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/rest/updatePlaylist.view";
        context.Request.QueryString = new QueryString(
            $"?{credentials}&playlistId={TgglWishlist}&songIndexToRemove=0&v=1.16.1&c=test&f=json");
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, new SubsonicRequestParser(),
            new SubsonicProxyService(TidalTestFactory.HttpClientFactory(navidrome), settings, new HttpContextAccessor()));

        Assert.Equal(401, context.Response.StatusCode);
        Assert.False(reached);
    }

    // ---- helpers ----

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (bool, string?, string?, string?) ParseExternalId(string id)
    {
        var parts = id.Split('-');
        return id.StartsWith("ext-") && parts.Length >= 4
            ? (true, parts[1], parts[2], string.Join("-", parts.Skip(3)))
            : (false, null, null, null);
    }

    private AudiobookSettings On() => new() { DownloadPath = _root };

    private static AudiobookSettings Off() => new();

    private static Song Chapter(string id, int track) => new()
    {
        Title = $"Kapitel {track}", Artist = "Paw Patrol", Album = EpisodeTitle, AlbumId = $"ext-deezer-album-{AlbumId}",
        Track = track, DiscNumber = 1, Duration = 600, GenreIds = { 457 },
        // No song cover: playing would fetch it in the background
        ExternalProvider = "deezer", ExternalId = id
    };

    /// <summary>The episode, its chapters not in playing order.</summary>
    private static Album Episode() => new()
    {
        Id = $"ext-deezer-album-{AlbumId}", Title = EpisodeTitle, Artist = "Paw Patrol",
        ExternalProvider = "deezer", ExternalId = AlbumId, CoverArtUrl = "https://example.org/cover.jpg",
        GenreIds = { 457 },
        Songs = { Chapter("13", 3), Chapter("12", 2), Chapter("11", 1) }
    };

    private AudiobookWish Wish(string owner, string album) => new()
    {
        Owner = owner, Provider = "deezer", AlbumId = album, Title = "Folge " + album, Artist = "Artist",
        // Wished before the test starts, in the order of their numbers
        FirstSongId = "s" + album, Duration = 100, AddedUtc = _time.Now.UtcDateTime.AddHours(-1).AddSeconds(int.Parse(album)),
        NextAttemptUtc = _time.Now.UtcDateTime
    };

    private AudiobookWishlistService Service(AudiobookSettings settings) =>
        new(_store, _metadata.Object, _library.Object, Options.Create(settings), _time,
            NullLogger<AudiobookWishlistService>.Instance);

    private SubsonicController Controller(string query, AudiobookSettings? settings = null, string path = "/rest/getPlaylists.view")
    {
        settings ??= On();
        var options = Options.Create(new SubsonicSettings { Url = "http://localhost:4533" });
        var responseBuilder = new SubsonicResponseBuilder();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString(query);
        httpContext.Request.Path = path;
        httpContext.Request.Method = "GET";
        var proxy = new SubsonicProxyService(TidalTestFactory.HttpClientFactory(_navidrome), options,
            new HttpContextAccessor { HttpContext = httpContext });

        var controller = new SubsonicController(
            options,
            _metadata.Object,
            _library.Object,
            _download.Object,
            new SubsonicRequestParser(),
            responseBuilder,
            new SubsonicModelMapper(responseBuilder, Mock.Of<ILogger<SubsonicModelMapper>>()),
            proxy,
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<ILogger<SubsonicController>>(),
            audiobooks: new AudiobookDetector(Options.Create(settings)),
            wishlist: Service(settings));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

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
            FileContentResult file => System.Text.Encoding.UTF8.GetString(file.FileContents),
            _ => throw new InvalidOperationException($"Unexpected {result.GetType().Name}")
        };
        return JsonDocument.Parse(body).RootElement.GetProperty("subsonic-response");
    }

    /// <summary>The playlists of a getPlaylists answer, each as its values written as text.</summary>
    private static List<Dictionary<string, string>> PlaylistsOf(IActionResult result, string format)
    {
        if (format == "json")
        {
            return Json(result).GetProperty("playlists").GetProperty("playlist").EnumerateArray()
                .Select(p => p.EnumerateObject().ToDictionary(
                    v => v.Name,
                    v => v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString()! : v.Value.GetRawText()))
                .ToList();
        }

        var doc = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        var list = doc.Root!.Elements().Single(e => e.Name.LocalName == "playlists");
        Assert.All(list.Elements(), e => Assert.Equal(doc.Root.Name.Namespace, e.Name.Namespace));
        return list.Elements()
            .Select(p => p.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value))
            .ToList();
    }
}
