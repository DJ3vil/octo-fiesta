namespace octo_fiesta.Models.Settings;

/// <summary>
/// Audiobook wishlist: audiobooks found on Deezer are never added to the music library but
/// downloaded on request into their own folder. Bound from the "Audiobooks" section
/// (environment variables Audiobooks__*).
/// </summary>
public class AudiobookSettings
{
    public const string SectionName = "Audiobooks";

    /// <summary>Target folder for downloaded audiobooks. Empty (the default) turns the whole feature off.</summary>
    public string? DownloadPath { get; set; }

    /// <summary>Name of the virtual wishlist playlist.</summary>
    public string PlaylistName { get; set; } = "Hörspiel-Wünsche";

    /// <summary>Deezer genre ids that mark an album as audiobook (457 = Audiobooks).</summary>
    public List<int> GenreIds { get; set; } = new() { 457 };

    public string StatusWaiting { get; set; } = "wartet";
    public string StatusDownloading { get; set; } = "lädt";
    public string StatusFailed { get; set; } = "Fehler";

    public bool Enabled => !string.IsNullOrWhiteSpace(DownloadPath);
}
