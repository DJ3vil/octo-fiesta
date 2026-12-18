using octo_fiesta.Services.Audiobooks;

namespace octo_fiesta.Tests;

public class AudiobookFolderNamerTests
{
    [Theory]
    [InlineData("Folge 133: Rüsselchens Rettung", "133 - Rüsselchens Rettung")]
    [InlineData("Folge 7: Der Wackelzahn", "007 - Der Wackelzahn")]
    [InlineData("Folge 459: Die Robo-Ente (Das Original-Hörspiel zur TV-Serie)", "459 - Die Robo-Ente")]
    [InlineData("Paw Patrol Folgen 17-19: Leckerlis auf Eis", "Paw Patrol Folgen 17-19_ Leckerlis auf Eis")]
    [InlineData("Adventskalender - 24 Tage voller Spannung!", "Adventskalender - 24 Tage voller Spannung!")]
    // No hidden folder
    [InlineData("...und dann", "und dann")]
    [InlineData(" . .und dann.", "und dann")]
    [InlineData("...", "Unknown")]
    public void EpisodeFolder_FollowsTheRules(string albumTitle, string expected)
    {
        var path = AudiobookFolderNamer.RelativeFolder("Paw Patrol", albumTitle);
        Assert.Equal(Path.Combine("Paw Patrol", "Paw Patrol", expected), path);
    }

    [Fact]
    public void RelativeFolder_ArtistTwiceThenEpisode()
    {
        Assert.Equal(Path.Combine("Paw Patrol", "Paw Patrol", "133 - Rüsselchens Rettung"),
            AudiobookFolderNamer.RelativeFolder("Paw Patrol", "Folge 133: Rüsselchens Rettung"));
    }

    [Fact]
    public void RelativeFolder_SanitisesArtist()
    {
        var path = AudiobookFolderNamer.RelativeFolder("Die drei ??? Kids", "Folge 104: Teuflische Küche");
        Assert.DoesNotContain("?", path);
        Assert.EndsWith("104 - Teuflische Küche", path);
    }

    [Fact]
    public void RelativeFolder_LeadingDotsInArtist_AreDropped()
    {
        Assert.Equal(Path.Combine("hidden", "hidden", "133 - Rüsselchens Rettung"),
            AudiobookFolderNamer.RelativeFolder("..hidden", "Folge 133: Rüsselchens Rettung"));
    }

    [Fact]
    public void RelativeFolder_SlashInArtist_StaysOneSegment()
    {
        var parts = AudiobookFolderNamer.RelativeFolder("AC/DC", "Folge 7: Live").Split(Path.DirectorySeparatorChar);
        Assert.Equal(3, parts.Length);
    }
}
