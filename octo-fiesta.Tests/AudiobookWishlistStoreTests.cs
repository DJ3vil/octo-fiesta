using Microsoft.Extensions.Logging.Abstractions;
using octo_fiesta.Services.Audiobooks;

namespace octo_fiesta.Tests;

public class AudiobookWishlistStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wishes-" + Guid.NewGuid().ToString("N"));
    private readonly TestTime _time = new(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));

    public AudiobookWishlistStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string File_ => Path.Combine(_dir, ".audiobook-wishes.json");
    private AudiobookWishlistStore NewStore() => new(File_, _time);

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private AudiobookWish Wish(string owner, string album) => new()
    {
        Owner = owner, Provider = "deezer", AlbumId = album, Title = "Folge 1: " + album,
        Artist = "Artist", FirstSongId = "s" + album, Duration = 100, AddedUtc = _time.Now.UtcDateTime,
        NextAttemptUtc = _time.Now.UtcDateTime
    };

    [Fact]
    public void Add_SameAlbumTwiceForOneOwner_KeepsOne()
    {
        var s = NewStore();
        Assert.True(s.Add(Wish("anna", "1")));
        Assert.False(s.Add(Wish("anna", "1")));
        Assert.Single(s.For("anna"));
    }

    [Fact]
    public void MarkDone_RemovesAlbumForEveryOwner()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1")); s.Add(Wish("ben", "1")); s.Add(Wish("ben", "2"));
        s.MarkDone("1");
        Assert.Empty(s.For("anna"));
        Assert.Equal("2", Assert.Single(s.For("ben")).AlbumId);
    }

    [Fact]
    public void Remove_WhileDownloading_IsRefused()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1"));
        s.MarkDownloading("1");
        Assert.False(s.Remove("anna", "1"));
        Assert.Single(s.For("anna"));
        s.ResetInterrupted();
        Assert.True(s.Remove("anna", "1"));
    }

    [Fact]
    public void RemoveAll_OneOfThemDownloading_RemovesNothing()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1")); s.Add(Wish("anna", "2")); s.Add(Wish("ben", "2"));
        s.MarkDownloading("1");

        Assert.False(s.RemoveAll("anna", new[] { "1", "2" }));
        Assert.Equal(2, s.For("anna").Count);

        Assert.True(s.RemoveAll("anna", new[] { "2" }));
        Assert.Equal("1", Assert.Single(s.For("anna")).AlbumId);
        Assert.Single(s.For("ben"));
        Assert.Single(NewStore().For("anna"));
    }

    [Fact]
    public void MarkFailed_SchedulesOneHourThenSixHoursThenFails()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1"));
        s.MarkFailed("1", "boom");
        var w = s.For("anna")[0];
        Assert.Equal(WishState.Waiting, w.State);
        Assert.Equal(1, w.Attempts);
        Assert.Equal(_time.Now.UtcDateTime.AddHours(1), w.NextAttemptUtc);
        Assert.Null(s.NextDue());
        _time.Now = _time.Now.AddHours(1);
        Assert.NotNull(s.NextDue());

        s.MarkFailed("1", "boom");
        w = s.For("anna")[0];
        Assert.Equal(WishState.Waiting, w.State);
        Assert.Equal(_time.Now.UtcDateTime.AddHours(6), w.NextAttemptUtc);

        s.MarkFailed("1", "boom");
        w = s.For("anna")[0];
        Assert.Equal(WishState.Failed, w.State);
        Assert.Equal(3, w.Attempts);
        Assert.Equal("boom", w.Error);
        _time.Now = _time.Now.AddDays(30);
        Assert.Null(s.NextDue());
    }

    [Fact]
    public void ResetInterrupted_PutsDownloadingBackToWaiting()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1"));
        s.MarkDownloading("1");
        Assert.Null(s.NextDue());
        s.ResetInterrupted();
        Assert.Equal(WishState.Waiting, s.For("anna")[0].State);
        Assert.NotNull(s.NextDue());
    }

    [Fact]
    public void Store_SurvivesReload()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1")); s.Add(Wish("ben", "2"));
        s.MarkDownloading("2");
        var again = NewStore();
        Assert.Equal("1", Assert.Single(again.For("anna")).AlbumId);
        Assert.Equal(WishState.Downloading, Assert.Single(again.For("ben")).State);
    }

    [Fact]
    public void For_OnlyReturnsTheOwnersWishes()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1")); s.Add(Wish("ben", "2"));
        Assert.Equal("1", Assert.Single(s.For("anna")).AlbumId);
        Assert.Empty(s.For("clara"));
    }

    [Fact]
    public void Add_AlbumAnotherOwnerIsDownloading_AdoptsItsState()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1"));
        s.MarkDownloading("1");
        Assert.True(s.Add(Wish("ben", "1")));
        Assert.Equal(WishState.Downloading, s.For("ben")[0].State);
        Assert.Null(s.NextDue());
    }

    [Fact]
    public void Add_AlbumThatFailed_StartsOverForEveryOwner()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1")); s.Add(Wish("ben", "1"));
        FailForGood(s, "1");
        _time.Now = _time.Now.AddDays(2);

        Assert.True(s.Add(Wish("clara", "1")));

        foreach (var owner in new[] { "anna", "ben", "clara" })
        {
            AssertStartsOver(Assert.Single(s.For(owner)));
            AssertStartsOver(Assert.Single(NewStore().For(owner)));
        }
        Assert.Equal("1", s.NextDue()!.AlbumId);
    }

    [Fact]
    public void Add_SameOwnerWishesAFailedAlbumAgain_StartsOverForEveryOwner()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1")); s.Add(Wish("ben", "1"));
        FailForGood(s, "1");
        _time.Now = _time.Now.AddDays(2);

        Assert.False(s.Add(Wish("anna", "1")));

        foreach (var owner in new[] { "anna", "ben" })
        {
            AssertStartsOver(Assert.Single(s.For(owner)));
            AssertStartsOver(Assert.Single(NewStore().For(owner)));
        }
    }

    [Fact]
    public void Add_AlbumWaitingForItsRetry_KeepsItsAttempts()
    {
        var s = NewStore();
        s.Add(Wish("anna", "1"));
        s.MarkFailed("1", "boom");

        Assert.True(s.Add(Wish("ben", "1")));

        var w = Assert.Single(s.For("ben"));
        Assert.Equal(1, w.Attempts);
        Assert.Equal("boom", w.Error);
        Assert.Equal(_time.Now.UtcDateTime.AddHours(1), w.NextAttemptUtc);
    }

    private static void FailForGood(AudiobookWishlistStore s, string album)
    {
        for (var i = 0; i < 3; i++)
        {
            s.MarkFailed(album, "boom");
        }
        Assert.Equal(WishState.Failed, s.For("anna")[0].State);
    }

    private void AssertStartsOver(AudiobookWish w)
    {
        Assert.Equal(WishState.Waiting, w.State);
        Assert.Equal(0, w.Attempts);
        Assert.Null(w.Error);
        Assert.Equal(_time.Now.UtcDateTime, w.NextAttemptUtc);
    }

    [Fact]
    public void Store_UnreadableFile_StartsEmptyAndKeepsTheOldFile()
    {
        File.WriteAllText(File_, "{ not json");
        var s = NewStore();
        Assert.Empty(s.For("anna"));
        Assert.Single(Directory.GetFiles(_dir, ".audiobook-wishes.json.unreadable-*"));
        Assert.True(s.Add(Wish("anna", "1")));
        Assert.Single(NewStore().For("anna"));
        Assert.Single(Directory.GetFiles(_dir, ".audiobook-wishes.json.unreadable-*"));
    }

    [Fact]
    public void Store_NullElementInFile_IsSkippedWithoutThrowing()
    {
        File.WriteAllText(File_, "[null, {\"Owner\":\"anna\",\"AlbumId\":\"1\"}]");
        var s = NewStore();
        Assert.Equal("1", Assert.Single(s.For("anna")).AlbumId);
    }

    [Fact]
    public void NextDue_ReturnsOldestWaiting()
    {
        var s = NewStore();
        var late = Wish("anna", "late"); late.AddedUtc = _time.Now.UtcDateTime.AddMinutes(5);
        var early = Wish("anna", "early");
        s.Add(late); s.Add(early);
        Assert.Equal("early", s.NextDue()!.AlbumId);
    }
}
