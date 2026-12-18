using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using octo_fiesta.Models.Subsonic;
using octo_fiesta.Services.Common;

namespace octo_fiesta.Controllers;

/// <summary>
/// The playlists ListenBrainz makes for a user (Weekly Exploration, Weekly Jams, Daily Jams,
/// fresh releases), listed with the user's own playlists. They are read-only.
/// </summary>
public partial class SubsonicController
{
    /// <summary>
    /// The Subsonic server's playlists, with the audiobook wishlist and the ListenBrainz playlists
    /// of the user asking in front. They are never listed for another user (the "username"
    /// parameter), since whether the user asking may see them is the Subsonic server's to decide.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/getPlaylists")]
    [Route("rest/getPlaylists.view")]
    public async Task<IActionResult> GetPlaylists()
    {
        var parameters = await ExtractAllParameters();
        var owner = parameters.GetValueOrDefault("u");
        var username = parameters.GetValueOrDefault("username");
        if (!string.IsNullOrEmpty(username) && !string.Equals(username, owner, StringComparison.OrdinalIgnoreCase))
        {
            owner = null;
        }

        var playlists = WithWishlist(owner, _listenBrainz?.GetPlaylists(owner) ?? Array.Empty<VirtualPlaylist>());
        if (playlists.Count == 0)
        {
            return await GenericEndpoint(Request.Path.Value!.TrimStart('/'));
        }

        var format = parameters.GetValueOrDefault("f", "xml");
        var result = await _proxyService.RelaySafeAsync("rest/getPlaylists", parameters);
        if (!result.Success || result.Body == null)
        {
            return _responseBuilder.CreateError(format, 0, "Error connecting to Subsonic server");
        }

        var isJson = format == "json" || result.ContentType?.Contains("json") == true;
        var merged = isJson
            ? AddPlaylistsJson(result.Body, playlists)
            : AddPlaylistsXml(result.Body, playlists);

        return merged ?? File(result.Body, result.ContentType ?? $"application/{format}");
    }

    /// <summary>
    /// Deletes a playlist of the Subsonic server. A ListenBrainz playlist or the wishlist cannot
    /// be deleted.
    /// </summary>
    [HttpGet, HttpPost]
    [Route("rest/deletePlaylist")]
    [Route("rest/deletePlaylist.view")]
    public async Task<IActionResult> DeletePlaylist()
    {
        var parameters = await ExtractAllParameters();
        if (NamesListenBrainzPlaylist(parameters, "id"))
        {
            return ListenBrainzPlaylistIsReadOnly(parameters.GetValueOrDefault("f", "xml"));
        }

        if (NamesWishlist(parameters, "id"))
        {
            return WishlistCannotBeDeleted(parameters);
        }

        return await GenericEndpoint(Request.Path.Value!.TrimStart('/'));
    }

    private IActionResult? AddPlaylistsJson(byte[] body, IReadOnlyList<VirtualPlaylist> playlists)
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

        if (root?["subsonic-response"] is not JsonObject response || response["status"]?.GetValue<string>() != "ok")
        {
            return null;
        }

        var list = response["playlists"] as JsonObject ?? new JsonObject();
        response["playlists"] = list;
        var existing = list["playlist"] is JsonArray array
            ? array.Select(p => p?.DeepClone()).ToList()
            : new List<JsonNode?>();

        var added = playlists.Select(p => (JsonNode?)JsonSerializer.SerializeToNode(_responseBuilder.ConvertVirtualPlaylistToJson(p, withEntries: false)));
        list["playlist"] = new JsonArray(added.Concat(existing).ToArray());
        return Content(root.ToJsonString(), "application/json; charset=utf-8");
    }

    private IActionResult? AddPlaylistsXml(byte[] body, IReadOnlyList<VirtualPlaylist> playlists)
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
        var list = root.Elements().FirstOrDefault(e => e.Name.LocalName == "playlists");
        if (list == null)
        {
            list = new XElement(ns + "playlists");
            root.Add(list);
        }

        list.AddFirst(playlists.Select(p => _responseBuilder.ConvertVirtualPlaylistToXml(p, ns, withEntries: false)));
        return new ContentResult { Content = root.Document!.ToString(), ContentType = "application/xml; charset=utf-8" };
    }

    /// <summary>True when one of the parameters names a ListenBrainz playlist (ids may be repeated).</summary>
    private static bool NamesListenBrainzPlaylist(Dictionary<string, string> parameters, params string[] keys) =>
        keys.Any(key => parameters.TryGetValue(key, out var value)
                        && value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .Any(PlaylistIdHelper.IsListenBrainzPlaylist));

    private IActionResult ListenBrainzPlaylistIsReadOnly(string format) =>
        _responseBuilder.CreateError(format, 50, "ListenBrainz playlists are read-only");
}
