using System.Text.RegularExpressions;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Services.Audiobooks;

/// <summary>
/// Builds the folder an audiobook episode is stored in: <c>Artist/Artist/Episode</c>,
/// the layout Audiobookshelf reads as author / series / book.
/// </summary>
public static class AudiobookFolderNamer
{
    private static readonly Regex EpisodePattern = new(
        @"^\s*Folge\s+(\d+)\s*[:.\-–]\s*(.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    // Trailing "(... Hörspiel ...)" is marketing noise, not part of the episode title.
    private static readonly Regex HoerspielSuffix = new(
        @"\s*\([^()]*hörspiel[^()]*\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Relative folder below the audiobook download path. Every part is safe for the file system
    /// and never hidden.
    /// </summary>
    public static string RelativeFolder(string artist, string albumTitle)
    {
        var artistFolder = SafePart(artist);
        return Path.Combine(artistFolder, artistFolder, EpisodeFolder(albumTitle));
    }

    private static string EpisodeFolder(string albumTitle)
    {
        var match = EpisodePattern.Match(albumTitle ?? string.Empty);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var number))
        {
            return SafePart(albumTitle);
        }

        var title = HoerspielSuffix.Replace(match.Groups[2].Value, string.Empty).Trim();
        return SafePart($"{number:D3} - {title}");
    }

    /// <summary>A sanitized folder name without leading dots or spaces, so no hidden folder is created.</summary>
    private static string SafePart(string? name)
    {
        var part = PathHelper.SanitizeFolderName(name ?? string.Empty).TrimStart('.', ' ');
        // Nothing left: the sanitizer's own name for an empty folder
        return part.Length > 0 ? part : PathHelper.SanitizeFolderName(part);
    }
}
