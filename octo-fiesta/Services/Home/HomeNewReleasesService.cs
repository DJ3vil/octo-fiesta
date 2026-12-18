using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Domain;
using octo_fiesta.Models.Settings;
using octo_fiesta.Services.Common;
using octo_fiesta.Services.ListenBrainz;

namespace octo_fiesta.Services.Home;

/// <summary>
/// Keeps a list of recent provider releases of each enabled user's top artists. A request of the
/// user refreshes a missing or stale list in the background with that request's login; no request
/// ever waits for it. At most one refresh runs per user, and after a failed one the user's next
/// refresh waits a while, so a burst of app requests cannot hammer Navidrome or the provider.
/// </summary>
public sealed class HomeNewReleasesService : IDisposable
{
    private static readonly TimeSpan FailurePause = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(3);
    private const int ListenBrainzArtists = 50;

    private readonly HomeNewReleasesSettings _settings;
    private readonly ListenBrainzSettings _listenBrainzSettings;
    private readonly IHomeLibraryReader _reader;
    private readonly INewReleaseFinder _finder;
    private readonly ListenBrainzClient _listenBrainz;
    private readonly HomeNewReleasesStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<HomeNewReleasesService> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, Task> _running = new();
    private readonly ConcurrentDictionary<string, DateTime> _failedUtc = new();
    private bool _disposed;

    public HomeNewReleasesService(
        IOptions<HomeNewReleasesSettings> settings,
        IOptions<ListenBrainzSettings> listenBrainzSettings,
        IHomeLibraryReader reader,
        INewReleaseFinder finder,
        ListenBrainzClient listenBrainz,
        HomeNewReleasesStore store,
        TimeProvider time,
        ILogger<HomeNewReleasesService> logger)
    {
        _settings = settings.Value;
        _listenBrainzSettings = listenBrainzSettings.Value;
        _reader = reader;
        _finder = finder;
        _listenBrainz = listenBrainz;
        _store = store;
        _time = time;
        _logger = logger;
    }

    /// <summary>The current time of the service's clock.</summary>
    public DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public bool AppliesTo(string? user, string? client) => _settings.AppliesTo(user, client);

    /// <summary>True when the app gets the releases without the external mark.</summary>
    public bool Unmarks(string? client) => NameList.Contains(_settings.UnmarkedClients, client);

    /// <summary>
    /// Starts a background refresh of the requesting user's list when it is missing or stale.
    /// Returns at once and never throws.
    /// </summary>
    public void Touch(IReadOnlyDictionary<string, string> parameters)
    {
        try
        {
            if (_stopping.IsCancellationRequested || !parameters.TryGetValue("u", out var user))
            {
                return;
            }

            parameters.TryGetValue("c", out var client);
            if (!AppliesTo(user, client))
            {
                return;
            }

            var auth = HomeLibraryReader.AuthParameters(parameters);
            if (auth is null)
            {
                return;
            }

            var key = user.ToLowerInvariant();
            if (_running.ContainsKey(key) || !IsDue(key))
            {
                return;
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_running.TryAdd(key, done.Task))
            {
                return;
            }

            // The refresh outlives the request: it must not see the request's HttpContext, which is
            // not thread-safe and would give only some of its Navidrome calls the client's address
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RefreshAsync(key, auth);
                    }
                    finally
                    {
                        _running.TryRemove(new KeyValuePair<string, Task>(key, done.Task));
                        done.TrySetResult();
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Home new releases refresh could not be started ({ErrorType})", ex.GetType().Name);
        }
    }

    /// <summary>New album objects of the user's stored list, without a created time; empty when there is none.</summary>
    public IReadOnlyList<Album> Get(string user) =>
        _store.Get(user)?.Releases.Select(r => r.ToAlbum()).ToList() ?? [];

    /// <summary>The refresh running for the user, if any.</summary>
    internal Task? Refreshing(string user) => _running.GetValueOrDefault(user.ToLowerInvariant());

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private bool IsDue(string user)
    {
        var now = UtcNow;
        if (_failedUtc.TryGetValue(user, out var failed) && now - failed <= FailurePause)
        {
            return false;
        }

        var entry = _store.Get(user);
        return entry is null || now - entry.ComputedUtc > TimeSpan.FromHours(_settings.RefreshHours);
    }

    private async Task RefreshAsync(string user, IReadOnlyDictionary<string, string> auth)
    {
        try
        {
            // A refresh that ended between the caller's check and its claim has done the work already
            if (!IsDue(user))
            {
                return;
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(MaxDuration);
            var ct = limit.Token;

            var listening = await _reader.ReadAsync(auth, ct);
            if (listening is null)
            {
                Fail(user, "Navidrome not readable");
                return;
            }

            var listenBrainz = _listenBrainzSettings.Users.TryGetValue(user, out var listener) && !string.IsNullOrWhiteSpace(listener)
                ? await ListenBrainzArtistsAsync(user, listener, ct)
                : [];
            var artists = TopArtistRanker.Rank(listenBrainz, listening.PlayedArtists, listening.StarredArtists, _settings.TopArtists);

            var releases = await _finder.FindAsync(
                artists, listening.LibraryAlbumKeys, DateOnly.FromDateTime(UtcNow), _settings.MaxAgeDays, _settings.MaxReleases, ct);
            if (releases is null)
            {
                Fail(user, "provider disturbed");
                return;
            }

            _store.Set(user, new HomeNewReleasesEntry(UtcNow, releases.Select(StoredRelease.FromAlbum).ToList()));
            _failedUtc.TryRemove(user, out _);
            _logger.LogInformation("Home new releases for {User}: {Count} releases from {Artists} artists",
                user, releases.Count, artists.Count);
        }
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            // Shutting down; the next start refreshes again
        }
        catch (Exception ex)
        {
            Fail(user, ex.GetType().Name);
        }
    }

    /// <summary>The listener's top artist names; empty when ListenBrainz cannot be asked, so Navidrome's artists still count.</summary>
    private async Task<IReadOnlyList<string>> ListenBrainzArtistsAsync(string user, string listener, CancellationToken ct)
    {
        try
        {
            var top = await _listenBrainz.GetTopArtistsAsync(listener, ListenBrainzArtists, ct);
            if (top is not null)
            {
                return top.Select(a => a.Name).ToList();
            }

            _logger.LogWarning("ListenBrainz top artists for {User} could not be read, using Navidrome only", user);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("ListenBrainz top artists for {User} could not be read ({ErrorType}), using Navidrome only",
                user, ex.GetType().Name);
        }

        return [];
    }

    private void Fail(string user, string reason)
    {
        _failedUtc[user] = UtcNow;
        _logger.LogWarning("Home new releases for {User} failed ({Reason}), keeping the previous list", user, reason);
    }
}
