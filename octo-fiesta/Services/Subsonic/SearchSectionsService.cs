using System.Xml.Linq;
using Microsoft.Extensions.Options;
using octo_fiesta.Models.Settings;

namespace octo_fiesta.Services.Subsonic;

/// <summary>Search behaviour of chosen apps (see <see cref="SearchSectionsSettings"/>).</summary>
public class SearchSectionsService
{
    private readonly SearchSectionsSettings _settings;
    private readonly TimeProvider _time;

    public SearchSectionsService(IOptions<SearchSectionsSettings> settings, TimeProvider time)
    {
        _settings = settings.Value;
        _time = time;
    }

    /// <summary>True when this user's app shows provider hits in its normal sections.</summary>
    public bool InlinesExternal(string? user, string? client) =>
        _settings.AppliesTo(user, client) && _settings.InlineExternal;

    /// <summary>
    /// Marks the items as library items (isExternal false). Ids and order stay. Items that are
    /// neither a JSON dictionary nor an XML element are left as they are.
    /// </summary>
    public static void MarkAsLibrary(IEnumerable<object> items)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case Dictionary<string, object> dict:
                    dict["isExternal"] = false;
                    break;
                case XElement element:
                    element.SetAttributeValue("isExternal", "false");
                    break;
            }
        }
    }
}
