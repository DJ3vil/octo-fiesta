namespace octo_fiesta.Services.Common;

/// <summary>
/// Comma separated lists of names from the settings, such as "dj3vil, tggl".
/// </summary>
public static class NameList
{
    /// <summary>
    /// True when one entry of the list is exactly this name, ignoring case and the spaces around
    /// entries. An empty name or an empty list never matches.
    /// </summary>
    public static bool Contains(string? list, string? name)
    {
        if (string.IsNullOrWhiteSpace(list) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase));
    }
}
