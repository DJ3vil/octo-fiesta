using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using octo_fiesta.Models.Domain;

namespace octo_fiesta.Services.Home;

/// <summary>A provider release as kept in the home new releases file: album data only, never a login.</summary>
public sealed record StoredRelease(
    string Id,
    string ExternalId,
    string Title,
    string Artist,
    string? ArtistId,
    DateOnly ReleaseDate,
    int? SongCount,
    string? ReleaseType,
    bool? IsExplicit,
    string? CoverArtUrl,
    string? CoverArtUrlLarge)
{
    /// <summary>A new external Deezer album; Created stays unset.</summary>
    public Album ToAlbum() => new()
    {
        Id = Id,
        ExternalId = ExternalId,
        Title = Title,
        Artist = Artist,
        ArtistId = ArtistId,
        ReleaseDate = ReleaseDate,
        Year = ReleaseDate.Year,
        SongCount = SongCount,
        ReleaseType = ReleaseType,
        IsExplicit = IsExplicit,
        CoverArtUrl = CoverArtUrl,
        CoverArtUrlLarge = CoverArtUrlLarge,
        IsLocal = false,
        ExternalProvider = "deezer"
    };

    /// <summary>The release found by the new release finder, which always has a release date.</summary>
    public static StoredRelease FromAlbum(Album album) => new(
        album.Id,
        album.ExternalId ?? string.Empty,
        album.Title,
        album.Artist,
        album.ArtistId,
        album.ReleaseDate ?? throw new ArgumentException("A stored release needs a release date", nameof(album)),
        album.SongCount,
        album.ReleaseType,
        album.IsExplicit,
        album.CoverArtUrl,
        album.CoverArtUrlLarge);
}

/// <summary>A user's list of recent releases and when it was computed.</summary>
public sealed record HomeNewReleasesEntry(DateTime ComputedUtc, IReadOnlyList<StoredRelease> Releases);

/// <summary>
/// Persistent, thread-safe list of recent releases per user (user names ignore case). Holds no
/// credentials; a missing or unreadable file starts empty and is replaced by the next save.
/// </summary>
public class HomeNewReleasesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, HomeNewReleasesEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public HomeNewReleasesStore(string filePath, ILogger<HomeNewReleasesStore>? logger = null)
    {
        _filePath = filePath;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Load();
    }

    public HomeNewReleasesEntry? Get(string user)
    {
        lock (_lock)
        {
            return _entries.GetValueOrDefault(user);
        }
    }

    /// <summary>Replaces the user's list. When the file cannot be written the list is still kept in memory.</summary>
    public void Set(string user, HomeNewReleasesEntry entry)
    {
        lock (_lock)
        {
            _entries[user] = entry with { Releases = entry.Releases.ToArray() };
            Save();
        }
    }

    // The Subsonic controller depends on the store, also with the feature off: a failure escaping
    // here would fail every request, so none does. Only the failure's type is logged.
    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return;
            }

            var loaded = JsonSerializer.Deserialize<Dictionary<string, HomeNewReleasesEntry?>>(File.ReadAllText(_filePath), JsonOptions)
                ?? throw new JsonException("empty document");
            foreach (var (user, entry) in loaded)
            {
                if (entry?.Releases != null)
                {
                    _entries[user] = entry with { Releases = entry.Releases.Where(r => r != null).ToArray() };
                }
            }
        }
        catch (Exception ex)
        {
            _entries.Clear();
            _logger.LogWarning("Home new releases file could not be read ({Reason}), starting empty", ex.GetType().Name);
        }
    }

    // Caller holds _lock. A failed write must not break the refresh; the next one writes again.
    private void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = _filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries, JsonOptions));
            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not save the home new releases ({Reason})", ex.GetType().Name);
        }
    }
}
