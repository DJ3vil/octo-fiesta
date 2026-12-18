using System.Text.Json;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.Subsonic;

namespace octo_fiesta.Services.Home;

/// <summary>
/// What a user plays and owns, read from Navidrome: artists by play count, starred artists
/// (best first) and a key per album of the whole library.
/// </summary>
public sealed record HomeListening(
    IReadOnlyList<string> PlayedArtists,
    IReadOnlyList<string> StarredArtists,
    IReadOnlySet<string> LibraryAlbumKeys);

public interface IHomeLibraryReader
{
    /// <summary>Reads the listening data with the user's own login; null when Navidrome does not answer cleanly.</summary>
    Task<HomeListening?> ReadAsync(IReadOnlyDictionary<string, string> auth, CancellationToken ct);
}

/// <summary>
/// Reads listening data and the library album list from Navidrome with the credentials of the
/// request that triggered it, so each user only sees their own plays and stars.
/// </summary>
public class HomeLibraryReader(
    IHttpClientFactory httpClientFactory,
    IOptions<SubsonicSettings> settings,
    ILogger<HomeLibraryReader> logger) : IHomeLibraryReader
{
    private const int PageSize = 500;
    private const int MaxPages = 40;
    private static readonly string[] AuthKeys = ["u", "t", "s", "p", "apiKey", "v", "c"];

    /// <summary>
    /// Picks the login out of a client request. Null when there is no user or no secret to log in with.
    /// </summary>
    public static Dictionary<string, string>? AuthParameters(IReadOnlyDictionary<string, string> request)
    {
        var auth = new Dictionary<string, string>();
        foreach (var key in AuthKeys)
        {
            if (request.TryGetValue(key, out var value))
            {
                auth[key] = value;
            }
        }

        if (!auth.ContainsKey("u"))
        {
            return null;
        }

        var hasSecret = (auth.ContainsKey("t") && auth.ContainsKey("s"))
            || auth.ContainsKey("p")
            || auth.ContainsKey("apiKey");
        return hasSecret ? auth : null;
    }

    public static string AlbumKey(string? artist, string? title) =>
        StringNormalizer.CreateComparisonKey(artist) + "\u0001" + StringNormalizer.CreateComparisonKey(title);

    public async Task<HomeListening?> ReadAsync(IReadOnlyDictionary<string, string> auth, CancellationToken ct)
    {
        var frequent = await GetAsync("getAlbumList2", auth, new() { ["type"] = "frequent", ["size"] = "100" }, ct);
        if (frequent is null) return null;

        var starred = await GetAsync("getStarred2", auth, [], ct);
        if (starred is null) return null;

        var keys = new HashSet<string>();
        for (var page = 0; page < MaxPages; page++)
        {
            var doc = await GetAsync("getAlbumList2", auth, new()
            {
                ["type"] = "alphabeticalByName",
                ["size"] = PageSize.ToString(),
                ["offset"] = (page * PageSize).ToString()
            }, ct);
            if (doc is null) return null;

            var count = 0;
            foreach (var album in Items(doc.RootElement, "albumList2", "album"))
            {
                count++;
                keys.Add(AlbumKey(Text(album, "artist"), Text(album, "name")));
            }

            if (count < PageSize) break;
        }

        var played = PlayedArtists(frequent.RootElement);
        var starredArtists = StarredArtists(starred.RootElement);
        frequent.Dispose();
        starred.Dispose();
        return new HomeListening(played, starredArtists, keys);
    }

    private static List<string> PlayedArtists(JsonElement root)
    {
        var totals = new Dictionary<string, (string Name, long Plays)>();
        foreach (var album in Items(root, "albumList2", "album"))
        {
            var name = Text(album, "artist");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var plays = album.TryGetProperty("playCount", out var p) && p.TryGetInt64(out var n) ? n : 0;
            var key = StringNormalizer.CreateComparisonKey(name);
            totals[key] = totals.TryGetValue(key, out var existing)
                ? (existing.Name, existing.Plays + plays)
                : (name, plays);
        }

        return totals.Values
            .Where(t => t.Plays > 0)
            .OrderByDescending(t => t.Plays)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => t.Name)
            .ToList();
    }

    private static List<string> StarredArtists(JsonElement root)
    {
        var result = new List<string>();
        var seen = new HashSet<string>();

        void Add(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name) && seen.Add(StringNormalizer.CreateComparisonKey(name)))
            {
                result.Add(name);
            }
        }

        foreach (var artist in Items(root, "starred2", "artist")) Add(Text(artist, "name"));

        foreach (var list in new[] { "album", "song" })
        {
            var counts = new Dictionary<string, (string Name, int Count)>();
            foreach (var item in Items(root, "starred2", list))
            {
                var name = Text(item, "artist");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var key = StringNormalizer.CreateComparisonKey(name);
                counts[key] = counts.TryGetValue(key, out var e) ? (e.Name, e.Count + 1) : (name, 1);
            }

            foreach (var entry in counts.Values.OrderByDescending(c => c.Count)) Add(entry.Name);
        }

        return result;
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string container, string array)
    {
        if (root.TryGetProperty("subsonic-response", out var response)
            && response.TryGetProperty(container, out var box)
            && box.TryGetProperty(array, out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            return items.EnumerateArray();
        }

        return [];
    }

    private static string? Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// One Navidrome call. Never logs the URL or the exception, since both can carry the login.
    /// </summary>
    private async Task<JsonDocument?> GetAsync(
        string endpoint,
        IReadOnlyDictionary<string, string> auth,
        Dictionary<string, string> extra,
        CancellationToken ct)
    {
        var query = new Dictionary<string, string>(auth);
        foreach (var kv in extra) query[kv.Key] = kv.Value;
        query["f"] = "json";
        var url = $"{settings.Value.Url}/rest/{endpoint}?{SubsonicProxyService.BuildQuery(query)}";

        try
        {
            var client = httpClientFactory.CreateClient();
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Navidrome {Endpoint} answered {Status} while reading home data", endpoint, (int)response.StatusCode);
                return null;
            }

            var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("subsonic-response", out var sr)
                && sr.TryGetProperty("status", out var status)
                && status.GetString() == "ok")
            {
                return doc;
            }

            doc.Dispose();
            logger.LogWarning("Navidrome {Endpoint} did not report status ok while reading home data", endpoint);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning("Reading home data from Navidrome {Endpoint} failed: {Error}", endpoint, ex.GetType().Name);
            return null;
        }
    }
}
