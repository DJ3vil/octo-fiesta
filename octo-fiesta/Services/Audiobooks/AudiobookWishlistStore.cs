using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace octo_fiesta.Services.Audiobooks;

/// <summary>
/// Persistent, thread-safe list of wished audiobook albums per user. Album-keyed operations
/// apply to every owner of that album, so one episode is downloaded once for everybody.
/// </summary>
public class AudiobookWishlistStore
{
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromHours(1);
    private static readonly TimeSpan SecondRetryDelay = TimeSpan.FromHours(6);
    private const int MaxAttempts = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly List<AudiobookWish> _wishes = new();

    public AudiobookWishlistStore(string filePath, TimeProvider time, ILogger<AudiobookWishlistStore>? logger = null)
    {
        _filePath = filePath;
        _time = time;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Load();
    }

    /// <summary>The owner's wishes, oldest first. Returns copies.</summary>
    public IReadOnlyList<AudiobookWish> For(string owner)
    {
        lock (_lock)
        {
            return _wishes
                .Where(w => w.Owner == owner)
                .OrderBy(w => w.AddedUtc)
                .Select(w => w.Clone())
                .ToList();
        }
    }

    /// <summary>
    /// False when the owner already wishes this album. A new wish adopts the state of the album's
    /// other wishes. Wishing an album that failed, also by an owner who wishes it already, starts
    /// it over for every owner: waiting, due now, no attempts, no error.
    /// </summary>
    public bool Add(AudiobookWish wish)
    {
        lock (_lock)
        {
            var album = _wishes.Where(w => w.AlbumId == wish.AlbumId).ToList();
            var startOver = album.Any(w => w.State == WishState.Failed);
            if (startOver)
            {
                var now = Now();
                foreach (var w in album)
                {
                    w.State = WishState.Waiting;
                    w.Attempts = 0;
                    w.NextAttemptUtc = now;
                    w.Error = null;
                }
            }

            var isNew = album.All(w => w.Owner != wish.Owner);
            if (isNew)
            {
                var copy = wish.Clone();
                var existing = album.FirstOrDefault();
                if (existing != null)
                {
                    copy.State = existing.State;
                    copy.Attempts = existing.Attempts;
                    copy.NextAttemptUtc = existing.NextAttemptUtc;
                    copy.Error = existing.Error;
                }

                _wishes.Add(copy);
            }

            if (isNew || startOver)
            {
                Save();
            }

            return isNew;
        }
    }

    /// <summary>False when the wish does not exist or is being downloaded right now.</summary>
    public bool Remove(string owner, string albumId)
    {
        lock (_lock)
        {
            var wish = _wishes.FirstOrDefault(w => w.Owner == owner && w.AlbumId == albumId);
            if (wish == null || wish.State == WishState.Downloading)
            {
                return false;
            }

            _wishes.Remove(wish);
            Save();
            return true;
        }
    }

    /// <summary>
    /// Removes several wishes of one owner at once. False, removing none, when one of them is
    /// being downloaded right now.
    /// </summary>
    public bool RemoveAll(string owner, IReadOnlyCollection<string> albumIds)
    {
        lock (_lock)
        {
            var wishes = _wishes.Where(w => w.Owner == owner && albumIds.Contains(w.AlbumId)).ToList();
            if (wishes.Any(w => w.State == WishState.Downloading))
            {
                return false;
            }

            if (wishes.Count > 0)
            {
                _wishes.RemoveAll(wishes.Contains);
                Save();
            }

            return true;
        }
    }

    /// <summary>The oldest waiting wish that is due now.</summary>
    public AudiobookWish? NextDue()
    {
        lock (_lock)
        {
            var now = Now();
            return _wishes
                .Where(w => w.State == WishState.Waiting && w.NextAttemptUtc <= now)
                .OrderBy(w => w.AddedUtc)
                .FirstOrDefault()?.Clone();
        }
    }

    public void MarkDownloading(string albumId) => ForAlbum(albumId, w => w.State = WishState.Downloading);

    public void MarkDone(string albumId)
    {
        lock (_lock)
        {
            if (_wishes.RemoveAll(w => w.AlbumId == albumId) > 0)
            {
                Save();
            }
        }
    }

    public void MarkFailed(string albumId, string error)
    {
        var now = Now();
        ForAlbum(albumId, w =>
        {
            w.Attempts++;
            w.Error = error;
            if (w.Attempts >= MaxAttempts)
            {
                w.State = WishState.Failed;
                return;
            }

            w.State = WishState.Waiting;
            w.NextAttemptUtc = now + (w.Attempts == 1 ? FirstRetryDelay : SecondRetryDelay);
        });
    }

    /// <summary>After a restart: whatever was downloading is waiting again, due immediately.</summary>
    public void ResetInterrupted()
    {
        var now = Now();
        lock (_lock)
        {
            var changed = false;
            foreach (var wish in _wishes.Where(w => w.State == WishState.Downloading))
            {
                wish.State = WishState.Waiting;
                wish.NextAttemptUtc = now;
                changed = true;
            }

            if (changed)
            {
                Save();
            }
        }
    }

    private void ForAlbum(string albumId, Action<AudiobookWish> change)
    {
        lock (_lock)
        {
            var matches = _wishes.Where(w => w.AlbumId == albumId).ToList();
            if (matches.Count == 0)
            {
                return;
            }

            foreach (var wish in matches)
            {
                change(wish);
            }

            Save();
        }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private void Load()
    {
        if (!File.Exists(_filePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var loaded = JsonSerializer.Deserialize<List<AudiobookWish>>(json, JsonOptions)
                ?? throw new JsonException("empty document");
            _wishes.AddRange(loaded.Where(w => w != null && !string.IsNullOrEmpty(w.Owner) && !string.IsNullOrEmpty(w.AlbumId)));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var aside = $"{_filePath}.unreadable-{_time.GetUtcNow():yyyyMMddHHmmss}";
            _logger.LogWarning("Audiobook wish file could not be read ({Reason}), moving it to {Aside} and starting empty",
                ex.GetType().Name, aside);
            _wishes.Clear();
            try
            {
                File.Move(_filePath, aside, overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not move the unreadable audiobook wish file aside ({Reason})", moveEx.GetType().Name);
            }
        }
    }

    // Caller holds _lock. A failed write must not break the running downloader; the next change retries it.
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
            File.WriteAllText(temp, JsonSerializer.Serialize(_wishes, JsonOptions));
            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Could not save the audiobook wishes ({Reason})", ex.GetType().Name);
        }
    }
}
