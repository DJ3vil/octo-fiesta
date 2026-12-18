using octo_fiesta.Services.Home;

namespace octo_fiesta.Tests;

public class TopArtistRankerTests
{
    [Fact]
    public void Rank_TakesTurnsBetweenTheSources()
        => Assert.Equal(new[] { "A", "D", "F", "B", "E", "C" },
            TopArtistRanker.Rank(new[] { "A", "B", "C" }, new[] { "D", "E" }, new[] { "F" }, 10));

    [Fact]
    public void Rank_MergesNamesThatNormalizeAlike()
        => Assert.Equal(new[] { "D‐Block & S‐te‐Fan" },
            TopArtistRanker.Rank(new[] { "D‐Block & S‐te‐Fan" }, new[] { "d-block & s-te-fan" }, Array.Empty<string>(), 10));

    [Fact]
    public void Rank_StopsAtMax()
        => Assert.Equal(new[] { "A", "D" }, TopArtistRanker.Rank(new[] { "A", "B" }, new[] { "D" }, new[] { "F" }, 2));

    [Fact]
    public void Rank_SkipsEmptyNames()
        => Assert.Equal(new[] { "A", "D", "B" },
            TopArtistRanker.Rank(new[] { "A", "" }, new[] { "  ", "D" }, new[] { "", "B" }, 10));
}
