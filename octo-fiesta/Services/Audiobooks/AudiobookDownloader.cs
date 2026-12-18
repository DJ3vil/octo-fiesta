using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Audiobooks;

/// <summary>
/// Background service that downloads wished audiobook albums one at a time. Chapters are loaded
/// into a work folder and moved into the audiobook folder only when the whole episode is there,
/// so Audiobookshelf never sees a half episode.
/// </summary>
public class AudiobookDownloader : BackgroundService
{
    private const string WorkFolderName = ".laden";
    private const int MaxErrorLength = 200;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".ogg", ".opus", ".wav", ".aac"
    };

    private readonly AudiobookWishlistStore _store;
    private readonly IDownloadService _downloadService;
    private readonly IMusicMetadataService _metadataService;
    private readonly AudiobookSettings _settings;
    private readonly ILogger<AudiobookDownloader> _logger;

    public AudiobookDownloader(
        AudiobookWishlistStore store,
        IDownloadService downloadService,
        IMusicMetadataService metadataService,
        IOptions<AudiobookSettings> settings,
        ILogger<AudiobookDownloader> logger)
    {
        _store = store;
        _downloadService = downloadService;
        _metadataService = metadataService;
        _settings = settings.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.Enabled)
        {
            return;
        }

        _store.ResetInterrupted();

        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            try
            {
                processed = await ProcessNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Audiobook downloader failed unexpectedly");
            }

            if (processed)
            {
                continue;
            }

            try
            {
                await Task.Delay(IdleDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Downloads the next due wish. False when nothing was due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
        {
            return false;
        }

        var wish = _store.NextDue();
        if (wish == null)
        {
            return false;
        }

        _store.MarkDownloading(wish.AlbumId);
        var workFolder = Path.Combine(_settings.DownloadPath!, WorkFolderName, wish.AlbumId);

        try
        {
            var album = await _metadataService.GetAlbumAsync(wish.Provider, wish.AlbumId);
            if (album == null)
            {
                _store.MarkFailed(wish.AlbumId, "album not found");
                return true;
            }

            var target = Path.Combine(_settings.DownloadPath!, AudiobookFolderNamer.RelativeFolder(album.Artist, album.Title));
            if (HasAudioFiles(target))
            {
                _store.MarkDone(wish.AlbumId);
                return true;
            }

            DeleteFolder(workFolder);
            Directory.CreateDirectory(workFolder);

            // Number the chapters by position so file names are unique and ordered, also across discs
            var chapters = album.Songs
                .OrderBy(s => s.DiscNumber ?? 1)
                .ThenBy(s => s.Track ?? 0)
                .ToList();
            for (var i = 0; i < chapters.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var chapter = chapters[i].ShallowCopy();
                chapter.Track = i + 1;
                await _downloadService.DownloadTrackToFolderAsync(wish.Provider, chapter, workFolder, ct);
            }

            MoveIntoPlace(workFolder, target);
            _store.MarkDone(wish.AlbumId);
            _logger.LogInformation("Audiobook {AlbumId} downloaded ({Chapters} chapters)", wish.AlbumId, chapters.Count);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown: the wish stays Downloading and is put back to waiting at the next start
            DeleteFolder(workFolder);
            throw;
        }
        catch (Exception ex)
        {
            DeleteFolder(workFolder);
            _logger.LogWarning("Audiobook {AlbumId} failed: {Reason}", wish.AlbumId, ex.GetType().Name);
            _store.MarkFailed(wish.AlbumId, ShortError(ex));
            return true;
        }
    }

    private static bool HasAudioFiles(string folder) =>
        Directory.Exists(folder)
        && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Any(f => AudioExtensions.Contains(Path.GetExtension(f)));

    private static void MoveIntoPlace(string workFolder, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        if (!Directory.Exists(target))
        {
            try
            {
                Directory.Move(workFolder, target);
                return;
            }
            catch (IOException)
            {
                // e.g. different file systems: fall through to copying
                Directory.CreateDirectory(target);
            }
        }

        // The target exists without audio files: fill it file by file
        foreach (var file in Directory.GetFiles(workFolder))
        {
            File.Move(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        DeleteFolder(workFolder);
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next attempt clears the work folder again
        }
    }

    private static string ShortError(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}".ReplaceLineEndings(" ");
        return text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];
    }
}
