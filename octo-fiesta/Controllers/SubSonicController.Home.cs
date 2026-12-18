using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using octo_fiesta.Models.Domain;

namespace octo_fiesta.Controllers;

/// <summary>
/// The "New Releases" row of the apps' home screens (Narjo, Tempus), which lists the library's
/// albums of the current year. Recent provider releases of the user's top artists come first.
/// </summary>
public partial class SubsonicController
{
    /// <summary>
    /// The Subsonic server's album list. When an enabled user and app ask for the first page of
    /// albums by year, the user's releases of those years are put in front, each created just
    /// before the answer, since the apps order the row by created. Every other request (Music
    /// Assistant reads this list for its library sync) gets the server's answer unchanged.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getAlbumList2")]
    [Route("rest/getAlbumList2.view")]
    public async Task<IActionResult> GetAlbumList2()
    {
        var parameters = await ExtractAllParameters();
        var releases = NewReleasesFor(parameters);
        if (releases.Count == 0)
        {
            return await GenericEndpoint(Request.Path.Value!.TrimStart('/'));
        }

        var result = await _proxyService.RelaySafeAsync("rest/getAlbumList2", parameters);
        if (!result.Success || result.Body == null)
        {
            return await GenericEndpoint(Request.Path.Value!.TrimStart('/'));
        }

        // The whole library page stays: trimming to size would lose albums between two pages
        var format = parameters.GetValueOrDefault("f", "xml");
        var isJson = format == "json" || result.ContentType?.Contains("json") == true;
        var merged = isJson
            ? AddAlbumsJson(result.Body, releases)
            : AddAlbumsXml(result.Body, releases);

        return merged ?? File(result.Body, result.ContentType ?? $"application/{format}");
    }

    /// <summary>
    /// The user's releases of the requested years, newest first, when an enabled user and app ask
    /// for the first page of albums by year in JSON or XML; empty for any other request. The first
    /// is created at the service's current time, each next one a minute earlier.
    /// </summary>
    private IReadOnlyList<Album> NewReleasesFor(Dictionary<string, string> parameters)
    {
        if (_homeNewReleases == null
            || !string.Equals(parameters.GetValueOrDefault("type"), "byYear", StringComparison.OrdinalIgnoreCase)
            || (parameters.TryGetValue("offset", out var offset) && !(TryReadInt(offset, out var skip) && skip == 0))
            || parameters.GetValueOrDefault("f") is not (null or "json" or "xml")
            || !TryReadInt(parameters.GetValueOrDefault("fromYear"), out var fromYear)
            || !TryReadInt(parameters.GetValueOrDefault("toYear"), out var toYear))
        {
            return [];
        }

        var user = parameters.GetValueOrDefault("u");
        if (user == null || !_homeNewReleases.AppliesTo(user, parameters.GetValueOrDefault("c")))
        {
            return [];
        }

        var (first, last) = (Math.Min(fromYear, toYear), Math.Max(fromYear, toYear));
        var releases = _homeNewReleases.Get(user)
            .Where(album => album.ReleaseDate is { Year: var year } && year >= first && year <= last)
            .ToList();

        // UtcNow is of kind Utc, so created is written as that very time
        var now = _homeNewReleases.UtcNow;
        for (var i = 0; i < releases.Count; i++)
        {
            releases[i].Created = now - TimeSpan.FromMinutes(i);
        }

        return releases;
    }

    private static bool TryReadInt(string? value, out int number) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);

    private IActionResult? AddAlbumsJson(byte[] body, IReadOnlyList<Album> albums)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is not JsonObject document
            || document["subsonic-response"] is not JsonObject response
            || response["status"] is not JsonValue status
            || !status.TryGetValue<string>(out var statusText)
            || statusText != "ok")
        {
            return null;
        }

        if (response["albumList2"] is not JsonObject list)
        {
            list = new JsonObject();
            response["albumList2"] = list;
        }

        if (list["album"] is not JsonArray entries)
        {
            entries = new JsonArray();
            list["album"] = entries;
        }

        for (var i = 0; i < albums.Count; i++)
        {
            entries.Insert(i, JsonSerializer.SerializeToNode(_responseBuilder.ConvertAlbumToJson(albums[i])));
        }

        return Content(root.ToJsonString(), "application/json; charset=utf-8");
    }

    private IActionResult? AddAlbumsXml(byte[] body, IReadOnlyList<Album> albums)
    {
        XElement? root;
        try
        {
            root = XDocument.Parse(Encoding.UTF8.GetString(body)).Root;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        if (root == null || root.Attribute("status")?.Value != "ok")
        {
            return null;
        }

        var ns = root.Name.Namespace;
        var list = root.Elements().FirstOrDefault(e => e.Name.LocalName == "albumList2");
        if (list == null)
        {
            list = new XElement(ns + "albumList2");
            root.Add(list);
        }

        list.AddFirst(albums.Select(a => _responseBuilder.ConvertAlbumToXml(a, ns)));
        return new ContentResult { Content = root.Document!.ToString(), ContentType = "application/xml; charset=utf-8" };
    }
}
