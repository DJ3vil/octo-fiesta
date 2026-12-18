using System.Text.Json;
using octo_fiesta.Models.Domain;

namespace octo_fiesta.Models.Subsonic;

/// <summary>
/// A playlist octo-fiesta makes up for one Subsonic user, such as a ListenBrainz Weekly
/// Exploration or the audiobook wishlist. It is listed with the user's playlists but has no
/// record on the Subsonic server: its songs are either library songs or the provider's.
/// </summary>
public class VirtualPlaylist
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Comment { get; init; }

    /// <summary>The Subsonic user the playlist is made for, and the only one who sees it.</summary>
    public string Owner { get; init; } = string.Empty;

    /// <summary>Whether the user may change it (OpenSubsonic "readonly"); only the wishlist can be changed.</summary>
    public bool ReadOnly { get; init; } = true;

    public DateTime Created { get; init; }
    public DateTime Changed { get; init; }

    /// <summary>When the playlist is refreshed next (OpenSubsonic validUntil).</summary>
    public DateTime? ValidUntil { get; init; }

    public IReadOnlyList<PlaylistEntry> Entries { get; init; } = Array.Empty<PlaylistEntry>();

    public int Duration => Entries.Sum(e => e.Duration);

    /// <summary>Cover of the first song that has one.</summary>
    public string? CoverArt => Entries.Select(e => e.CoverArt).FirstOrDefault(c => !string.IsNullOrEmpty(c));
}

/// <summary>
/// A song of a <see cref="VirtualPlaylist"/>: a library song as the Subsonic server describes it
/// (in JSON), or a song of the provider.
/// </summary>
public class PlaylistEntry
{
    /// <summary>The library song as the Subsonic server's search returned it, or null.</summary>
    public JsonElement? Library { get; private init; }

    /// <summary>The provider's song, or null.</summary>
    public Song? External { get; private init; }

    public static PlaylistEntry FromLibrary(JsonElement song) => new() { Library = song };

    public static PlaylistEntry FromProvider(Song song) => new() { External = song };

    public bool IsLibrary => Library.HasValue;

    public int Duration => Library is { } song
        ? song.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var seconds) ? seconds : 0
        : External?.Duration ?? 0;

    public string? CoverArt => Library is { } song
        ? song.TryGetProperty("coverArt", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null
        : External is { } external && !string.IsNullOrEmpty(external.CoverArtUrl)
            ? $"ext-{external.ExternalProvider}-song-{external.ExternalId}"
            : null;
}
