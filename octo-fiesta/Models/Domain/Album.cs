namespace octo_fiesta.Models.Domain;

/// <summary>
/// Represents an album
/// </summary>
public class Album
{
    public string Id { get; set; } = string.Empty;
    public bool? IsExplicit { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? ArtistId { get; set; }
    public int? Year { get; set; }
    /// <summary>Full release date of the provider (Deezer: release_date), null when missing or invalid.</summary>
    public DateOnly? ReleaseDate { get; set; }

    /// <summary>Fixed created time for Subsonic output; when null the converters use the current time.</summary>
    public DateTime? Created { get; set; }
    public int? SongCount { get; set; }
    public string? ReleaseType { get; set; }
    public string? CoverArtUrl { get; set; }
    public string? CoverArtUrlLarge { get; set; }
    public string? Genre { get; set; }

    /// <summary>All genre ids of the provider (Deezer: genres.data[].id).</summary>
    public List<int> GenreIds { get; set; } = new();
    public bool IsLocal { get; set; }
    public string? ExternalProvider { get; set; }
    public string? ExternalId { get; set; }
    public List<Song> Songs { get; set; } = new();
}
