using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.ListenBrainz;

/// <summary>A playlist ListenBrainz made for a listener, without its tracks.</summary>
public record ListenBrainzPlaylistInfo(string Mbid, string Title, string SourcePatch, DateTime Created, DateTime? Changed);

/// <summary>A track of a ListenBrainz playlist, as its JSPF gives it.</summary>
public record ListenBrainzTrack(string Title, string Artist, IReadOnlyList<string> Artists, string? Album, int? Duration, string? RecordingMbid);

/// <summary>An artist the listener plays and how often.</summary>
public record ListenBrainzArtistCount(string Name, long Listens);

/// <summary>A release of an artist the listener plays.</summary>
public record ListenBrainzRelease(string Artist, string Name, DateOnly Date, string? PrimaryType);

/// <summary>
/// Reads the public ListenBrainz API: the playlists made for a listener, their tracks and the
/// listener's fresh releases. No token is needed. Requests wait out the rate limit ListenBrainz
/// announces in its headers.
/// </summary>
public class ListenBrainzClient
{
    public const string HttpClientName = "ListenBrainz";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ListenBrainzSettings _settings;
    private readonly ILogger<ListenBrainzClient> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _notBefore = DateTime.MinValue;

    /// <summary>Longest wait for the rate limit, whatever the server announces.</summary>
    internal TimeSpan MaxRateLimitWait { get; set; } = TimeSpan.FromSeconds(60);

    public ListenBrainzClient(IHttpClientFactory httpClientFactory, IOptions<ListenBrainzSettings> settings, ILogger<ListenBrainzClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The playlists ListenBrainz made for a listener, newest first, or null when it could not be asked.</summary>
    public async Task<List<ListenBrainzPlaylistInfo>?> GetCreatedForPlaylistsAsync(string user, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync($"1/user/{Uri.EscapeDataString(user)}/playlists/createdfor?count=100", cancellationToken);
        return doc == null ? null : ParseCreatedFor(doc.RootElement);
    }

    /// <summary>The tracks of a playlist, in its order, or null when it could not be asked.</summary>
    public async Task<List<ListenBrainzTrack>?> GetPlaylistTracksAsync(string mbid, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync($"1/playlist/{Uri.EscapeDataString(mbid)}", cancellationToken);
        return doc == null ? null : ParsePlaylistTracks(doc.RootElement);
    }

    /// <summary>The listener's releases of the last days, newest first, or null when it could not be asked.</summary>
    public async Task<List<ListenBrainzRelease>?> GetFreshReleasesAsync(string user, int days, CancellationToken cancellationToken)
    {
        days = Math.Clamp(days, 1, 90);
        using var doc = await GetJsonAsync(
            $"1/user/{Uri.EscapeDataString(user)}/fresh_releases?days={days}&past=true&future=false", cancellationToken);
        return doc == null ? null : ParseFreshReleases(doc.RootElement, DateOnly.FromDateTime(DateTime.UtcNow), days);
    }

    /// <summary>
    /// The newest playlist of each recurring kind (Weekly Exploration, Weekly Jams, Daily
    /// Jams), keyed by kind. Yearly playlists and those of other kinds are left out.
    /// </summary>
    public static Dictionary<string, ListenBrainzPlaylistInfo> SelectLatest(IEnumerable<ListenBrainzPlaylistInfo> playlists)
    {
        var kinds = new[] { ListenBrainzSettings.WeeklyExploration, ListenBrainzSettings.WeeklyJams, ListenBrainzSettings.DailyJams };
        return playlists
            .Where(p => kinds.Contains(p.SourcePatch, StringComparer.OrdinalIgnoreCase))
            .GroupBy(p => p.SourcePatch.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.Created).First());
    }

    /// <summary>
    /// The listener's most played artists of the last quarter, most played first; empty when
    /// ListenBrainz has computed none yet (no content), null on failure.
    /// </summary>
    public async Task<List<ListenBrainzArtistCount>?> GetTopArtistsAsync(string user, int count, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(
            $"1/stats/user/{Uri.EscapeDataString(user)}/artists?range=quarter&count={count}", cancellationToken,
            noContentIsEmpty: true);
        return doc == null ? null : ParseTopArtists(doc.RootElement);
    }

    internal static List<ListenBrainzArtistCount> ParseTopArtists(JsonElement root)
    {
        var result = new List<ListenBrainzArtistCount>();
        var payload = root.TryGetProperty("payload", out var p) ? p : root;
        if (!payload.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var artist in artists.EnumerateArray())
        {
            var name = GetString(artist, "artist_name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var listens = artist.TryGetProperty("listen_count", out var l) && l.TryGetInt64(out var n) ? n : 0;
            result.Add(new ListenBrainzArtistCount(name.Trim(), listens));
        }

        return result;
    }

    internal static List<ListenBrainzPlaylistInfo> ParseCreatedFor(JsonElement root)
    {
        var result = new List<ListenBrainzPlaylistInfo>();
        if (!root.TryGetProperty("playlists", out var playlists) || playlists.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in playlists.EnumerateArray())
        {
            var playlist = item.TryGetProperty("playlist", out var inner) ? inner : item;
            var mbid = MbidOf(GetString(playlist, "identifier"));
            var extension = JspfExtension(playlist, "https://musicbrainz.org/doc/jspf#playlist");
            var patch = extension is { } ext
                        && ext.TryGetProperty("additional_metadata", out var metadata)
                        && metadata.TryGetProperty("algorithm_metadata", out var algorithm)
                ? GetString(algorithm, "source_patch")
                : null;
            if (mbid == null || string.IsNullOrEmpty(patch))
            {
                continue;
            }

            var created = ParseDate(GetString(playlist, "date")) ?? DateTime.MinValue;
            var changed = extension is { } e ? ParseDate(GetString(e, "last_modified_at")) : null;
            result.Add(new ListenBrainzPlaylistInfo(mbid, GetString(playlist, "title") ?? patch, patch, created, changed));
        }

        return result.OrderByDescending(p => p.Created).ToList();
    }

    internal static List<ListenBrainzTrack> ParsePlaylistTracks(JsonElement root)
    {
        var result = new List<ListenBrainzTrack>();
        var playlist = root.TryGetProperty("playlist", out var inner) ? inner : root;
        if (!playlist.TryGetProperty("track", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var track in tracks.EnumerateArray())
        {
            var title = GetString(track, "title");
            var creator = GetString(track, "creator");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(creator))
            {
                continue;
            }

            var artists = new List<string>();
            if (JspfExtension(track, "https://musicbrainz.org/doc/jspf#track") is { } extension
                && extension.TryGetProperty("additional_metadata", out var metadata)
                && metadata.TryGetProperty("artists", out var credited) && credited.ValueKind == JsonValueKind.Array)
            {
                artists.AddRange(credited.EnumerateArray()
                    .Select(a => GetString(a, "artist_credit_name"))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n!));
            }

            int? duration = track.TryGetProperty("duration", out var ms) && ms.ValueKind == JsonValueKind.Number && ms.TryGetInt64(out var millis) && millis > 0
                ? (int)Math.Round(millis / 1000.0)
                : null;

            string? recording = null;
            if (track.TryGetProperty("identifier", out var identifier))
            {
                recording = identifier.ValueKind switch
                {
                    JsonValueKind.Array => identifier.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String ? MbidOf(i.GetString()) : null).FirstOrDefault(i => i != null),
                    JsonValueKind.String => MbidOf(identifier.GetString()),
                    _ => null
                };
            }

            result.Add(new ListenBrainzTrack(title.Trim(), creator.Trim(), artists, GetString(track, "album"), duration, recording));
        }

        return result;
    }

    /// <summary>
    /// Releases of the last days up to today, newest first. Announced releases and those older
    /// than the window are left out, as ListenBrainz may return a few around its edges.
    /// </summary>
    internal static List<ListenBrainzRelease> ParseFreshReleases(JsonElement root, DateOnly today, int days)
    {
        var result = new List<ListenBrainzRelease>();
        var payload = root.TryGetProperty("payload", out var p) ? p : root;
        if (!payload.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        var oldest = today.AddDays(-days);
        foreach (var release in releases.EnumerateArray())
        {
            var artist = GetString(release, "artist_credit_name");
            var name = GetString(release, "release_name");
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(name)
                || !DateOnly.TryParse(GetString(release, "release_date"), CultureInfo.InvariantCulture, out var date)
                || date > today || date < oldest)
            {
                continue;
            }

            result.Add(new ListenBrainzRelease(artist.Trim(), name.Trim(), date, GetString(release, "release_group_primary_type")));
        }

        return result
            .GroupBy(r => (r.Artist.ToLowerInvariant(), r.Name.ToLowerInvariant()))
            .Select(g => g.OrderByDescending(r => r.Date).First())
            .OrderByDescending(r => r.Date)
            .ToList();
    }

    /// <summary>
    /// The answer to a GET. A "no content" answer is an empty document only where
    /// <paramref name="noContentIsEmpty"/> says so (statistics not computed yet); elsewhere it
    /// fails to parse, so callers keep what they had.
    /// </summary>
    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken, bool noContentIsEmpty = false)
    {
        var url = $"{_settings.ApiUrl.TrimEnd('/')}/{path}";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await _gate.WaitAsync(cancellationToken);
            HttpResponseMessage response;
            try
            {
                var wait = _notBefore - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait < MaxRateLimitWait ? wait : MaxRateLimitWait, cancellationToken);
                }

                var client = _httpClientFactory.CreateClient(HttpClientName);
                response = await client.GetAsync(url, cancellationToken);
                NoteRateLimit(response);
            }
            finally
            {
                _gate.Release();
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
                {
                    _logger.LogDebug("ListenBrainz rate limit reached, retrying {Path}", path);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("ListenBrainz answered {Status} for {Path}", (int)response.StatusCode, path);
                    return null;
                }

                if (noContentIsEmpty && response.StatusCode == HttpStatusCode.NoContent)
                {
                    // Nothing computed yet: an empty document, so the parser finds no entries.
                    return JsonDocument.Parse("{}");
                }

                var body = await response.Content.ReadAsStreamAsync(cancellationToken);
                return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
            }
        }

        return null;
    }

    /// <summary>
    /// ListenBrainz tells how many requests are left in the current window and when it resets.
    /// With none left (or a 429), the next request waits for the reset.
    /// </summary>
    private void NoteRateLimit(HttpResponseMessage response)
    {
        var remaining = HeaderNumber(response, "X-RateLimit-Remaining");
        var resetIn = HeaderNumber(response, "X-RateLimit-Reset-In");
        if ((remaining == 0 || response.StatusCode == HttpStatusCode.TooManyRequests) && resetIn != null)
        {
            _notBefore = DateTime.UtcNow.AddSeconds(resetIn.Value + 1);
        }
    }

    private static double? HeaderNumber(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
        && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static JsonElement? JspfExtension(JsonElement element, string name) =>
        element.TryGetProperty("extension", out var extensions) && extensions.ValueKind == JsonValueKind.Object
        && extensions.TryGetProperty(name, out var extension) && extension.ValueKind == JsonValueKind.Object
            ? extension
            : null;

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The MBID at the end of a MusicBrainz or ListenBrainz link, or the value itself.</summary>
    private static string? MbidOf(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return null;
        }

        var last = identifier.TrimEnd('/').Split('/')[^1];
        return Guid.TryParse(last, out _) ? last : null;
    }

    private static DateTime? ParseDate(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
}
