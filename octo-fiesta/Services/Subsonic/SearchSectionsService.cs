using System.Xml.Linq;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.Subsonic;

/// <summary>Search behaviour of chosen apps (see <see cref="SearchSectionsSettings"/>).</summary>
public class SearchSectionsService
{
    private readonly SearchSectionsSettings _settings;
    private readonly TimeProvider _time;

    // Per user and app: the provider playlists its recent searches found and its searches still running
    private readonly object _lock = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);

    public SearchSectionsService(IOptions<SearchSectionsSettings> settings, TimeProvider time)
    {
        _settings = settings.Value;
        _time = time;
    }

    /// <summary>The longest getPlaylists waits for searches still running.</summary>
    internal TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(5);

    private TimeSpan Window => TimeSpan.FromSeconds(_settings.PlaylistSeconds);

    /// <summary>True when this user's app shows provider hits in its normal sections.</summary>
    public bool InlinesExternal(string? user, string? client) =>
        _settings.AppliesTo(user, client) && _settings.InlineExternal;

    /// <summary>True when this app is not told that it talks through octo-fiesta.</summary>
    public bool HidesProxyFrom(string? client) => NameList.Contains(_settings.HideProxyClients, client);

    /// <summary>True when this user's app lists the provider playlists of a search with its playlists.</summary>
    public bool KeepsPlaylists(string? user, string? client) =>
        _settings.AppliesTo(user, client) && _settings.PlaylistSeconds > 0;

    /// <summary>
    /// Marks the provider items (isExternal true) as library items (isExternal false). Ids and
    /// order stay. Every other item is left exactly as it is, also one without isExternal.
    /// </summary>
    public static void MarkAsLibrary(IEnumerable<object> items)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case Dictionary<string, object> dict when dict.TryGetValue("isExternal", out var external) && external is true:
                    dict["isExternal"] = false;
                    break;
                case XElement element when element.Attribute("isExternal")?.Value == "true":
                    element.SetAttributeValue("isExternal", "false");
                    break;
            }
        }
    }

    /// <summary>
    /// A search of this user's app starts. getPlaylists waits for it until it is completed or
    /// disposed.
    /// </summary>
    public PendingSearch BeginSearch(string user, string client)
    {
        var search = new PendingSearch(this, Key(user, client), _time.GetUtcNow());
        lock (_lock)
        {
            Prune(search.StartedAt);
            SlotFor(search.Key).Running.Add(search);
        }

        return search;
    }

    /// <summary>
    /// The provider playlists the recent searches of this user's app found, each once. Waits up to
    /// <see cref="MaxWait"/> in all for its searches still running, then forgets the playlists,
    /// whether they are returned or not (also when cancelled).
    /// </summary>
    public async Task<IReadOnlyList<ExternalPlaylist>> TakePlaylistsAsync(string user, string client, CancellationToken ct)
    {
        var key = Key(user, client);
        IReadOnlyList<ExternalPlaylist> playlists;
        try
        {
            await WaitForRunningSearchesAsync(key, ct);
        }
        finally
        {
            playlists = Take(key);
        }

        return playlists;
    }

    private async Task WaitForRunningSearchesAsync(string key, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        // Apps may send a second search while getPlaylists waits; it is waited for as well
        while (true)
        {
            Task[] running;
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                Prune(now);
                running = _slots.TryGetValue(key, out var slot)
                    ? slot.Running.Where(s => now - s.StartedAt <= Window).Select(s => s.Done).ToArray()
                    : Array.Empty<Task>();
            }

            var left = MaxWait - _time.GetElapsedTime(started);
            if (running.Length == 0 || left <= TimeSpan.Zero)
            {
                return;
            }

            try
            {
                await Task.WhenAll(running).WaitAsync(left, _time, ct);
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    private IReadOnlyList<ExternalPlaylist> Take(string key)
    {
        lock (_lock)
        {
            Prune(_time.GetUtcNow());
            if (!_slots.TryGetValue(key, out var slot))
            {
                return Array.Empty<ExternalPlaylist>();
            }

            var playlists = slot.Kept.Select(k => k.Playlist).ToList();
            slot.Kept.Clear();
            RemoveIfEmpty(key, slot);
            return playlists;
        }
    }

    private void Finish(PendingSearch search, IReadOnlyList<ExternalPlaylist>? playlists)
    {
        lock (_lock)
        {
            if (search.Finished)
            {
                return;
            }

            search.Finished = true;
            var now = _time.GetUtcNow();
            Prune(now);
            var slot = SlotFor(search.Key);
            slot.Running.Remove(search);
            foreach (var playlist in playlists ?? Array.Empty<ExternalPlaylist>())
            {
                // One entry per playlist: found again, it stays where it is and is kept longer
                var index = slot.Kept.FindIndex(k => k.Playlist.Id == playlist.Id);
                if (index >= 0)
                {
                    slot.Kept[index] = new KeptPlaylist(playlist, now);
                }
                else
                {
                    slot.Kept.Add(new KeptPlaylist(playlist, now));
                }
            }

            RemoveIfEmpty(search.Key, slot);
        }

        search.Release();
    }

    /// <summary>
    /// With <see cref="SearchSectionsSettings.PlaylistNamesWithQuery"/> on, each playlist whose name
    /// lacks the search text is replaced by a copy with the text appended. The found playlists
    /// themselves are left as they are.
    /// </summary>
    private IReadOnlyList<ExternalPlaylist> NamedFor(IReadOnlyList<ExternalPlaylist> playlists, string? query)
    {
        var text = query?.Trim();
        if (!_settings.PlaylistNamesWithQuery || string.IsNullOrEmpty(text))
        {
            return playlists;
        }

        return playlists
            .Select(p => p.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ? p : WithName(p, $"{p.Name} · {text}"))
            .ToList();
    }

    private static ExternalPlaylist WithName(ExternalPlaylist playlist, string name) => new()
    {
        Id = playlist.Id,
        Name = name,
        Description = playlist.Description,
        CuratorName = playlist.CuratorName,
        Provider = playlist.Provider,
        ExternalId = playlist.ExternalId,
        TrackCount = playlist.TrackCount,
        Duration = playlist.Duration,
        CoverUrl = playlist.CoverUrl,
        CreatedDate = playlist.CreatedDate
    };

    /// <summary>Forgets playlists kept longer than the window and slots with nothing left. Call under the lock.</summary>
    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, slot) in _slots)
        {
            slot.Kept.RemoveAll(k => now - k.KeptAt > Window);
            RemoveIfEmpty(key, slot);
        }
    }

    private Slot SlotFor(string key)
    {
        if (!_slots.TryGetValue(key, out var slot))
        {
            slot = new Slot();
            _slots[key] = slot;
        }

        return slot;
    }

    private void RemoveIfEmpty(string key, Slot slot)
    {
        if (slot.Kept.Count == 0 && slot.Running.Count == 0)
        {
            _slots.Remove(key);
        }
    }

    private static string Key(string user, string client) => $"{user}\n{client}";

    private sealed class Slot
    {
        public List<KeptPlaylist> Kept { get; } = new();
        public List<PendingSearch> Running { get; } = new();
    }

    private readonly record struct KeptPlaylist(ExternalPlaylist Playlist, DateTimeOffset KeptAt);

    /// <summary>A running search of a user's app. Disposing it without <see cref="Complete"/> keeps nothing.</summary>
    public sealed class PendingSearch : IDisposable
    {
        private readonly SearchSectionsService _owner;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal PendingSearch(SearchSectionsService owner, string key, DateTimeOffset startedAt)
        {
            _owner = owner;
            Key = key;
            StartedAt = startedAt;
        }

        internal string Key { get; }
        internal DateTimeOffset StartedAt { get; }
        internal Task Done => _done.Task;

        /// <summary>Set under the owner's lock; only the first Complete or Dispose counts.</summary>
        internal bool Finished { get; set; }

        /// <summary>
        /// Keeps the playlists the search for <paramref name="query"/> found for the next getPlaylists
        /// of the same user and app.
        /// </summary>
        public void Complete(IReadOnlyList<ExternalPlaylist> playlists, string? query = null) =>
            _owner.Finish(this, _owner.NamedFor(playlists, query));

        public void Dispose() => _owner.Finish(this, null);

        internal void Release() => _done.TrySetResult();
    }
}
