using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.Home;

/// <summary>
/// Merges the artists a listener likes from several sources into one ranking.
/// </summary>
public static class TopArtistRanker
{
    /// <summary>
    /// Takes turns between the lists (each most-listened first), keeps the first spelling of an
    /// artist that normalizes alike, skips empty names and stops at <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<string> Rank(
        IReadOnlyList<string> listenBrainz, IReadOnlyList<string> navidromePlayed, IReadOnlyList<string> starred, int max)
    {
        var sources = new[] { listenBrainz, navidromePlayed, starred };
        var seen = new HashSet<string>();
        var result = new List<string>();
        var longest = sources.Max(s => s.Count);

        for (var i = 0; i < longest && result.Count < max; i++)
        {
            foreach (var source in sources)
            {
                if (result.Count >= max)
                {
                    break;
                }

                if (i >= source.Count || string.IsNullOrWhiteSpace(source[i]))
                {
                    continue;
                }

                if (seen.Add(StringNormalizer.CreateComparisonKey(source[i])))
                {
                    result.Add(source[i]);
                }
            }
        }

        return result;
    }
}
