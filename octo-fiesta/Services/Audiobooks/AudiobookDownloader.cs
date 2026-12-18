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

    // Stored errors must not carry URLs (query strings, tokens)
    private static readonly System.Text.RegularExpressions.Regex UrlPattern = new(
        @"\b\w+://\S+", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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
        if (wish.AlbumId.Length == 0 || !wish.AlbumId.All(char.IsAsciiDigit))
        {
            // The id becomes a folder name: never let anything but digits near the file system
            _store.MarkFailed(wish.AlbumId, "invalid album id");
            return true;
        }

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

            if (album.Songs.Count == 0)
            {
                _store.MarkFailed(wish.AlbumId, "album has no chapters");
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

    /// <summary>True when the folder, or one below it, holds an audio file. Shared with the wishlist.</summary>
    internal static bool HasAudioFiles(string folder) =>
        Directory.Exists(folder)
        && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Any(f => AudioExtensions.Contains(Path.GetExtension(f)));

    /// <summary>Moves a folder. A seam so tests can simulate a move across file systems.</summary>
    protected virtual void MoveDirectory(string source, string destination) => Directory.Move(source, destination);

    /// <summary>Copies a file. A seam so tests can simulate a failing copy.</summary>
    protected virtual void CopyFile(string source, string destination) => File.Copy(source, destination);

    /// <summary>The target appears in one rename, never file by file.</summary>
    private void MoveIntoPlace(string workFolder, string target)
    {
        var parent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(parent);

        if (Directory.Exists(target))
        {
            // No audio in it (checked before): keep its other entries (cover, metadata) by moving them
            // into the work folder, a chapter of the same name wins
            foreach (var entry in Directory.GetFileSystemEntries(target))
            {
                var name = Path.GetFileName(entry);
                var inWork = Path.Combine(workFolder, name);
                if (File.Exists(inWork) || Directory.Exists(inWork))
                {
                    continue;
                }

                if (Directory.Exists(entry))
                {
                    Directory.Move(entry, inWork);
                }
                else
                {
                    File.Move(entry, inWork);
                }
            }

            Directory.Delete(target, recursive: true);
        }

        try
        {
            MoveDirectory(workFolder, target);
            return;
        }
        catch (IOException)
        {
            // e.g. a different file system: copy next to the target, then rename in the same folder
        }

        var sibling = Path.Combine(parent, $".{Path.GetFileName(target)}.partial");
        try
        {
            DeleteFolder(sibling);
            CopyFolder(workFolder, sibling);
            MoveDirectory(sibling, target);
        }
        catch
        {
            DeleteFolder(sibling);
            throw;
        }

        DeleteFolder(workFolder);
    }

    private void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            CopyFile(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyFolder(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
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
        var message = UrlPattern.Replace(ex.Message, "<url>");
        var text = $"{ex.GetType().Name}: {message}".ReplaceLineEndings(" ");
        return text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];
    }
}
