namespace octo_fiesta.Services.Audiobooks;

public enum WishState
{
    Waiting,
    Downloading,
    Failed
}

/// <summary>One wished audiobook album of one user.</summary>
public class AudiobookWish
{
    public string Owner { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string AlbumId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string FirstSongId { get; set; } = string.Empty;
    public int Duration { get; set; }
    public string? CoverArtUrl { get; set; }
    public WishState State { get; set; } = WishState.Waiting;
    public int Attempts { get; set; }
    public DateTime AddedUtc { get; set; }
    public DateTime NextAttemptUtc { get; set; }
    public string? Error { get; set; }

    public AudiobookWish Clone() => (AudiobookWish)MemberwiseClone();
}
