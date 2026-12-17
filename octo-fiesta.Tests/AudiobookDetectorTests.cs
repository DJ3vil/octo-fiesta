using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Audiobooks;

namespace octo_fiesta.Tests;

public class AudiobookDetectorTests
{
    private static AudiobookDetector Detector(string? downloadPath)
        => new(Options.Create(new AudiobookSettings { DownloadPath = downloadPath }));

    [Fact] public void IsAudiobook_TrueForGenre457_WhenEnabled()
        => Assert.True(Detector(downloadPath: "/h").IsAudiobook(new[] { 457, 462 }));
    [Fact] public void IsAudiobook_FalseWhenDownloadPathEmpty()
        => Assert.False(Detector(downloadPath: null).IsAudiobook(new[] { 457 }));
    [Fact] public void IsAudiobook_FalseForMusicGenres()
        => Assert.False(Detector(downloadPath: "/h").IsAudiobook(new[] { 132, 116 }));
    [Fact] public void IsAudiobook_FalseForNullOrEmpty()
    {
        Assert.False(Detector("/h").IsAudiobook(null));
        Assert.False(Detector("/h").IsAudiobook(Array.Empty<int>()));
    }
    [Fact] public void Defaults_MatchSpec()
    {
        var s = new AudiobookSettings();
        Assert.Equal("Hörspiel-Wünsche", s.PlaylistName);
        Assert.Equal(new List<int> { 457 }, s.GenreIds);
        Assert.Equal(("wartet", "lädt", "Fehler"), (s.StatusWaiting, s.StatusDownloading, s.StatusFailed));
        Assert.False(s.Enabled);
    }
}
