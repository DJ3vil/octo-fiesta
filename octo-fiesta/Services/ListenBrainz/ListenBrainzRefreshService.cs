namespace octo_fiesta.Services.ListenBrainz;

/// <summary>
/// Refreshes the ListenBrainz playlists shortly after startup, then every
/// ListenBrainz:RefreshHours. When ListenBrainz or the library could not be asked, it tries
/// again after a few minutes. Does nothing when no user has a ListenBrainz user.
/// </summary>
public class ListenBrainzRefreshService : BackgroundService
{
    private readonly ListenBrainzPlaylistService _playlists;
    private readonly ILogger<ListenBrainzRefreshService> _logger;

    /// <summary>Wait before the first refresh, so the Subsonic server is up and startup stays quick.</summary>
    internal TimeSpan StartDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Wait before trying again after a refresh that could not be done.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    public ListenBrainzRefreshService(ListenBrainzPlaylistService playlists, ILogger<ListenBrainzRefreshService> logger)
    {
        _playlists = playlists;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_playlists.Enabled)
        {
            return;
        }

        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var refreshed = await _playlists.RefreshAllAsync(stoppingToken);
                var wait = refreshed ? _playlists.RefreshInterval : RetryDelay;
                _logger.LogDebug("Next ListenBrainz refresh in {Wait}", wait);
                await Task.Delay(wait, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down
        }
    }
}
