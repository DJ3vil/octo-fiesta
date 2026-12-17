using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Audiobooks;

/// <summary>
/// Single place that decides whether an external album or song is an audiobook,
/// based on the configured Deezer genre ids.
/// </summary>
public class AudiobookDetector
{
    private readonly IOptions<AudiobookSettings> _settings;

    public AudiobookDetector(IOptions<AudiobookSettings> settings)
    {
        _settings = settings;
    }

    /// <summary>True when the audiobook feature is configured.</summary>
    public bool Enabled => _settings.Value.Enabled;

    /// <summary>False when the feature is off or no genre id matches.</summary>
    public bool IsAudiobook(IReadOnlyCollection<int>? genreIds)
    {
        if (!Enabled || genreIds == null || genreIds.Count == 0)
            return false;
        var wanted = _settings.Value.GenreIds;
        return genreIds.Any(id => wanted.Contains(id));
    }
}
