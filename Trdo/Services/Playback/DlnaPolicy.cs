using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Trdo.Models;

namespace Trdo.Services.Playback;

/// <summary>
/// What a DLNA / UPnP MediaRenderer's device description says about it: who it is and where
/// its two control endpoints are. <see cref="RenderingControlUrl"/> is null for a renderer
/// that offers no volume service. Both URLs are absolute.
/// </summary>
public sealed record DlnaDescription(
    string Udn,
    string FriendlyName,
    string Manufacturer,
    string ModelName,
    string AvTransportControlUrl,
    string? RenderingControlUrl,
    string? ConnectionManagerControlUrl = null);

/// <summary>
/// Pure decisions and parsing for casting to a generic DLNA renderer (a smart TV, an AV
/// receiver, a network speaker). Once a renderer's control URLs are known, playback is the
/// same UPnP AVTransport / RenderingControl conversation a Sonos player has, so this covers
/// only what differs: how renderers are found and told apart from Sonos, how their device
/// description is read, and what address and metadata they are handed. Free of WinUI and
/// sockets so it can be unit tested.
/// </summary>
public static class DlnaPolicy
{
    public const string MediaRendererSearchTarget = "urn:schemas-upnp-org:device:MediaRenderer:1";
    public const string DefaultAudioMimeType = "audio/mpeg";

    private const string AvTransportServicePrefix = "urn:schemas-upnp-org:service:AVTransport:";
    private const string RenderingControlServicePrefix = "urn:schemas-upnp-org:service:RenderingControl:";
    private const string ConnectionManagerServicePrefix = "urn:schemas-upnp-org:service:ConnectionManager:";

    public const string ConnectionManagerNamespace = "urn:schemas-upnp-org:service:ConnectionManager:1";

    private static readonly XNamespace Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";

    /// <summary>The M-SEARCH datagram that asks every MediaRenderer on the LAN to answer.</summary>
    public static string BuildSearchRequest(string multicastHost, int port, int maxWaitSeconds) =>
        "M-SEARCH * HTTP/1.1\r\n" +
        $"HOST: {multicastHost}:{port}\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        $"MX: {maxWaitSeconds}\r\n" +
        $"ST: {MediaRendererSearchTarget}\r\n" +
        "\r\n";

    /// <summary>
    /// The device-description URL out of an SSDP reply, or null when the datagram is not a
    /// successful reply from a renderer this app should list. A Sonos player is itself a
    /// MediaRenderer and answers this search too, but it is listed (and controlled) through
    /// its own Sonos path, so its replies are dropped here.
    /// </summary>
    public static string? ParseSearchResponseLocation(string datagram)
    {
        if (string.IsNullOrEmpty(datagram))
        {
            return null;
        }

        string[] lines = datagram.Split("\r\n");
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase) ||
            !lines[0].Contains(" 200", StringComparison.Ordinal))
        {
            return null;
        }

        string? location = null;
        string? searchTarget = null;
        string? usn = null;
        string? server = null;
        foreach (string line in lines)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (name.Equals("LOCATION", StringComparison.OrdinalIgnoreCase))
            {
                location = value;
            }
            else if (name.Equals("ST", StringComparison.OrdinalIgnoreCase))
            {
                searchTarget = value;
            }
            else if (name.Equals("USN", StringComparison.OrdinalIgnoreCase))
            {
                usn = value;
            }
            else if (name.Equals("SERVER", StringComparison.OrdinalIgnoreCase))
            {
                server = value;
            }
        }

        if (searchTarget is not null && !searchTarget.Contains("MediaRenderer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if ((usn is not null && usn.Contains("RINCON_", StringComparison.OrdinalIgnoreCase)) ||
            (server is not null && server.Contains("Sonos", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (location is null || !Uri.TryCreate(location, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttp)
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    /// <summary>
    /// Reads a UPnP device description. Null when the document is not XML, describes no
    /// MediaRenderer, offers no AVTransport service (nothing to play with), or is a Sonos
    /// player. The renderer may be the root device or one embedded in it; control URLs
    /// are resolved against the document's URLBase, or its own address when it has none.
    /// </summary>
    public static DlnaDescription? ParseDeviceDescription(string xml, string locationUrl)
    {
        if (string.IsNullOrWhiteSpace(xml) || !Uri.TryCreate(locationUrl, UriKind.Absolute, out Uri? location))
        {
            return null;
        }

        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (Exception)
        {
            return null;
        }

        XElement? renderer = document.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "device" &&
                                       (Child(element, "deviceType") ?? string.Empty)
                                       .Contains("MediaRenderer", StringComparison.OrdinalIgnoreCase));
        if (renderer is null)
        {
            return null;
        }

        string manufacturer = Child(renderer, "manufacturer") ?? string.Empty;
        string udn = (Child(renderer, "UDN") ?? string.Empty).Trim();
        if (IsSonos(manufacturer, udn) || udn.Length == 0)
        {
            return null;
        }

        if (udn.StartsWith("uuid:", StringComparison.OrdinalIgnoreCase))
        {
            udn = udn["uuid:".Length..];
        }

        if (udn.Length == 0)
        {
            return null;
        }

        Uri baseUri = location;
        string? urlBase = document.Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "URLBase")?.Value;
        if (!string.IsNullOrWhiteSpace(urlBase) && Uri.TryCreate(urlBase.Trim(), UriKind.Absolute, out Uri? declared) &&
            declared.Scheme == Uri.UriSchemeHttp)
        {
            baseUri = declared;
        }

        string? avTransport = null;
        string? renderingControl = null;
        string? connectionManager = null;
        XElement? serviceList = renderer.Elements().FirstOrDefault(element => element.Name.LocalName == "serviceList");
        IEnumerable<XElement> services = serviceList is null
            ? Enumerable.Empty<XElement>()
            : serviceList.Elements().Where(element => element.Name.LocalName == "service");
        foreach (XElement service in services)
        {
            string type = Child(service, "serviceType") ?? string.Empty;
            string? control = Child(service, "controlURL");
            if (string.IsNullOrWhiteSpace(control))
            {
                continue;
            }

            if (avTransport is null && type.StartsWith(AvTransportServicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                avTransport = ResolveControlUrl(baseUri, control);
            }
            else if (renderingControl is null && type.StartsWith(RenderingControlServicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                renderingControl = ResolveControlUrl(baseUri, control);
            }
            else if (connectionManager is null && type.StartsWith(ConnectionManagerServicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                connectionManager = ResolveControlUrl(baseUri, control);
            }
        }

        if (avTransport is null)
        {
            return null;
        }

        string name = (Child(renderer, "friendlyName") ?? string.Empty).Trim();
        string model = (Child(renderer, "modelName") ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            name = model.Length > 0 ? model : CastDevicePolicy.FallbackDeviceName;
        }

        return new DlnaDescription(udn, name, manufacturer.Trim(), model, avTransport, renderingControl, connectionManager);
    }

    /// <summary>
    /// The MIME types out of a renderer's ConnectionManager "Sink" list ("http-get:*:audio/mpeg:DLNA.ORG_PN=MP3,..."),
    /// lower-cased, with any parameters (";rate=44100") dropped. Empty when the list is missing or unreadable,
    /// which callers treat as "unknown".
    /// </summary>
    public static HashSet<string> ParseSinkMimeTypes(string? sink)
    {
        HashSet<string> types = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sink))
        {
            return types;
        }

        foreach (string entry in sink.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] fields = entry.Split(':');
            if (fields.Length < 3 || !fields[0].Equals("http-get", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string mime = fields[2].Split(';')[0].Trim();
            if (mime.Length > 0)
            {
                types.Add(mime);
            }
        }

        return types;
    }

    /// <summary>
    /// Whether a renderer that accepts <paramref name="sinkTypes"/> can play <paramref name="mimeType"/>.
    /// True when the list is empty (unknown, so assume yes) or names the type or a wildcard for it.
    /// </summary>
    public static bool SupportsMime(IReadOnlyCollection<string> sinkTypes, string mimeType)
    {
        if (sinkTypes.Count == 0)
        {
            return true;
        }

        string family = mimeType.Contains('/') ? mimeType[..mimeType.IndexOf('/')] + "/*" : mimeType;
        foreach (string supported in sinkTypes)
        {
            if (supported.Equals(mimeType, StringComparison.OrdinalIgnoreCase) ||
                supported == "*" || supported == "*/*" ||
                supported.Equals(family, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves a service's controlURL, which may be absolute or relative to the description's
    /// base. Null when the result is not an http address.
    /// </summary>
    public static string? ResolveControlUrl(Uri baseUri, string controlUrl)
    {
        if (!Uri.TryCreate(baseUri, controlUrl.Trim(), out Uri? resolved) || resolved.Scheme != Uri.UriSchemeHttp)
        {
            return null;
        }

        return resolved.AbsoluteUri;
    }

    public static bool IsSonos(string manufacturer, string udn) =>
        manufacturer.Contains("Sonos", StringComparison.OrdinalIgnoreCase) ||
        udn.Contains("RINCON_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The addresses worth handing a renderer for a stream. DLNA renderers want the plain
    /// http address (there is no Sonos-style radio scheme), so there is exactly one.
    /// </summary>
    public static IReadOnlyList<string> TransportUriCandidates(string streamUrl) =>
        string.IsNullOrWhiteSpace(streamUrl) ? [] : new[] { streamUrl.Trim() };

    /// <summary>
    /// The audio MIME type to declare for an address. Many renderers refuse a wildcard in the
    /// protocolInfo, so a concrete type is guessed from the file extension, and MP3 - what most
    /// radio streams are - is the default.
    /// </summary>
    public static string MimeTypeFor(string uri)
    {
        string path = uri;
        int cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            path = path[..cut];
        }

        int dot = path.LastIndexOf('.');
        string extension = dot >= 0 && dot > path.LastIndexOf('/') ? path[(dot + 1)..].ToLowerInvariant() : string.Empty;
        return extension switch
        {
            "aac" => "audio/aac",
            "m4a" or "mp4" => "audio/mp4",
            "flac" => "audio/flac",
            "ogg" or "oga" or "opus" => "audio/ogg",
            "wav" => "audio/wav",
            "wma" => "audio/x-ms-wma",
            _ => DefaultAudioMimeType,
        };
    }

    /// <summary>
    /// The DIDL-Lite sent with SetAVTransportURI. Plain and standard: no vendor namespaces, and a
    /// real MIME type in the protocolInfo, because strict renderers answer UPnP 714 to a
    /// wildcard. A station is an audioBroadcast and a local file a musicTrack.
    /// </summary>
    public static string BuildDidlLite(string title, string? albumArtUrl, AudioSourceKind sourceKind, string resourceUri)
    {
        bool isBroadcast = sourceKind != AudioSourceKind.Files;
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "Traydio" : title.Trim();

        XElement item = new(Didl + "item",
            new XAttribute("id", "-1"),
            new XAttribute("parentID", "-1"),
            new XAttribute("restricted", "true"),
            new XElement(Dc + "title", safeTitle),
            new XElement(Upnp + "class", isBroadcast ? "object.item.audioItem.audioBroadcast" : "object.item.audioItem.musicTrack"));

        if (!string.IsNullOrWhiteSpace(albumArtUrl) &&
            Uri.TryCreate(albumArtUrl, UriKind.Absolute, out Uri? art) &&
            (art.Scheme == Uri.UriSchemeHttp || art.Scheme == Uri.UriSchemeHttps))
        {
            item.Add(new XElement(Upnp + "albumArtURI", art.AbsoluteUri));
        }

        item.Add(new XElement(Didl + "res",
            new XAttribute("protocolInfo", $"http-get:*:{MimeTypeFor(resourceUri)}:*"),
            resourceUri));

        XElement root = new(Didl + "DIDL-Lite",
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "upnp", Upnp.NamespaceName),
            item);

        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Whether a rejected SetAVTransportURI is worth retrying without its metadata: some
    /// renderers refuse DIDL they cannot parse (714 unsupported format, 716 resource not found,
    /// 402 invalid args, 501 action failed) yet play the bare address.
    /// </summary>
    public static bool IsRetryableWithoutMetadata(int? upnpErrorCode) => upnpErrorCode is 714 or 716 or 402 or 501;

    private static string? Child(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(element => element.Name.LocalName == localName)?.Value;
}
