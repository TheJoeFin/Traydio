using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Xml.Linq;
using Trdo.Models;
using Trdo.Services.Playback;

namespace Trdo.Tests;

/// <summary>
/// Covers the pure half of casting to a generic DLNA renderer: telling its SSDP replies apart
/// from Sonos's, reading its device description, and the address and metadata it is handed.
/// </summary>
[TestClass]
public sealed class DlnaPolicyTests
{
    private const string Location = "http://192.168.1.50:49152/description.xml";

    private static string Reply(string st, string usn, string server, string location = Location) =>
        "HTTP/1.1 200 OK\r\n" +
        "CACHE-CONTROL: max-age=1800\r\n" +
        $"LOCATION: {location}\r\n" +
        $"SERVER: {server}\r\n" +
        $"ST: {st}\r\n" +
        $"USN: {usn}\r\n\r\n";

    private static string Description(
        string manufacturer = "Acme",
        string udn = "uuid:1234-abcd",
        string avTransportControl = "/upnp/control/AVTransport",
        string? renderingControl = "/upnp/control/RenderingControl",
        string? urlBase = null,
        string name = "Living Room TV") =>
        "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\">" +
        (urlBase is null ? string.Empty : $"<URLBase>{urlBase}</URLBase>") +
        "<device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>" +
        $"<friendlyName>{name}</friendlyName><manufacturer>{manufacturer}</manufacturer>" +
        $"<modelName>Model 9</modelName><UDN>{udn}</UDN><serviceList>" +
        "<service><serviceType>urn:schemas-upnp-org:service:ConnectionManager:1</serviceType>" +
        "<controlURL>/upnp/control/ConnectionManager</controlURL></service>" +
        "<service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>" +
        $"<controlURL>{avTransportControl}</controlURL></service>" +
        (renderingControl is null
            ? string.Empty
            : "<service><serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>" +
              $"<controlURL>{renderingControl}</controlURL></service>") +
        "</serviceList></device></root>";

    [TestMethod]
    public void BuildSearchRequest_AsksForMediaRenderers()
    {
        string request = DlnaPolicy.BuildSearchRequest("239.255.255.250", 1900, 2);

        StringAssert.Contains(request, "M-SEARCH * HTTP/1.1\r\n");
        StringAssert.Contains(request, "ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n");
        StringAssert.Contains(request, "MAN: \"ssdp:discover\"\r\n");
        Assert.IsTrue(request.EndsWith("\r\n\r\n", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ParseSearchResponseLocation_Renderer_ReturnsLocation()
    {
        string? location = DlnaPolicy.ParseSearchResponseLocation(Reply(
            DlnaPolicy.MediaRendererSearchTarget, "uuid:1234-abcd::" + DlnaPolicy.MediaRendererSearchTarget, "Linux UPnP/1.0 Acme/1.0"));

        Assert.AreEqual(Location, location);
    }

    [TestMethod]
    public void ParseSearchResponseLocation_SonosByUsn_IsDropped()
    {
        string? location = DlnaPolicy.ParseSearchResponseLocation(Reply(
            DlnaPolicy.MediaRendererSearchTarget, "uuid:RINCON_ABC01400::" + DlnaPolicy.MediaRendererSearchTarget, "Linux UPnP/1.0"));

        Assert.IsNull(location);
    }

    [TestMethod]
    public void ParseSearchResponseLocation_SonosByServerHeader_IsDropped()
    {
        string? location = DlnaPolicy.ParseSearchResponseLocation(Reply(
            DlnaPolicy.MediaRendererSearchTarget, "uuid:abc::" + DlnaPolicy.MediaRendererSearchTarget, "Linux UPnP/1.0 Sonos/80.1 (ZPS9)"));

        Assert.IsNull(location);
    }

    [TestMethod]
    public void ParseSearchResponseLocation_OtherDeviceTypeOrBadReply_IsDropped()
    {
        Assert.IsNull(DlnaPolicy.ParseSearchResponseLocation(Reply("upnp:rootdevice", "uuid:abc::upnp:rootdevice", "x")));
        Assert.IsNull(DlnaPolicy.ParseSearchResponseLocation(Reply(DlnaPolicy.MediaRendererSearchTarget, "uuid:abc", "x", "https://192.168.1.50/d.xml")));
        Assert.IsNull(DlnaPolicy.ParseSearchResponseLocation("NOTIFY * HTTP/1.1\r\nLOCATION: " + Location + "\r\n\r\n"));
        Assert.IsNull(DlnaPolicy.ParseSearchResponseLocation(string.Empty));
    }

    [TestMethod]
    public void ParseDeviceDescription_ReadsIdentityAndResolvesRelativeControlUrls()
    {
        DlnaDescription? description = DlnaPolicy.ParseDeviceDescription(Description(), Location);

        Assert.IsNotNull(description);
        Assert.AreEqual("1234-abcd", description.Udn);
        Assert.AreEqual("Living Room TV", description.FriendlyName);
        Assert.AreEqual("Acme", description.Manufacturer);
        Assert.AreEqual("Model 9", description.ModelName);
        Assert.AreEqual("http://192.168.1.50:49152/upnp/control/AVTransport", description.AvTransportControlUrl);
        Assert.AreEqual("http://192.168.1.50:49152/upnp/control/RenderingControl", description.RenderingControlUrl);
    }

    [TestMethod]
    public void ParseDeviceDescription_UrlBaseAndAbsoluteUrls_AreHonoured()
    {
        DlnaDescription? withBase = DlnaPolicy.ParseDeviceDescription(
            Description(urlBase: "http://192.168.1.50:8080/", avTransportControl: "ctl/av", renderingControl: "ctl/rc"), Location);
        DlnaDescription? absolute = DlnaPolicy.ParseDeviceDescription(
            Description(avTransportControl: "http://192.168.1.50:9000/av", renderingControl: "http://192.168.1.50:9000/rc"), Location);

        Assert.AreEqual("http://192.168.1.50:8080/ctl/av", withBase?.AvTransportControlUrl);
        Assert.AreEqual("http://192.168.1.50:8080/ctl/rc", withBase?.RenderingControlUrl);
        Assert.AreEqual("http://192.168.1.50:9000/av", absolute?.AvTransportControlUrl);
        Assert.AreEqual("http://192.168.1.50:9000/rc", absolute?.RenderingControlUrl);
    }

    [TestMethod]
    public void ParseDeviceDescription_NoRenderingControl_LeavesVolumeUnavailable()
    {
        DlnaDescription? description = DlnaPolicy.ParseDeviceDescription(Description(renderingControl: null), Location);

        Assert.IsNotNull(description);
        Assert.IsNull(description.RenderingControlUrl);
    }

    [TestMethod]
    public void ParseDeviceDescription_RendererEmbeddedInRootDevice_IsFound()
    {
        const string xml =
            "<root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device>" +
            "<deviceType>urn:schemas-upnp-org:device:Basic:1</deviceType><friendlyName>Box</friendlyName>" +
            "<deviceList><device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>" +
            "<friendlyName>Inner</friendlyName><manufacturer>Acme</manufacturer><UDN>uuid:inner-1</UDN>" +
            "<serviceList><service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>" +
            "<controlURL>/av</controlURL></service></serviceList></device></deviceList></device></root>";

        DlnaDescription? description = DlnaPolicy.ParseDeviceDescription(xml, Location);

        Assert.AreEqual("inner-1", description?.Udn);
        Assert.AreEqual("Inner", description?.FriendlyName);
    }

    [TestMethod]
    public void ParseDeviceDescription_NotARendererSonosOrUnusable_ReturnsNull()
    {
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription("not xml", Location));
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(string.Empty, Location));
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(Description(), "not a url"));
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(Description(manufacturer: "Sonos, Inc."), Location));
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(Description(udn: "uuid:RINCON_ABC01400"), Location));
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(Description(udn: ""), Location));
        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(
            "<root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>" +
            "<UDN>uuid:router</UDN></device></root>", Location));
    }

    [TestMethod]
    public void ParseDeviceDescription_NoAvTransport_ReturnsNull()
    {
        string xml = Description().Replace("AVTransport:1", "Other:1", StringComparison.Ordinal);

        Assert.IsNull(DlnaPolicy.ParseDeviceDescription(xml, Location));
    }

    [TestMethod]
    public void TransportUriCandidates_IsThePlainAddressOnly()
    {
        CollectionAssert.AreEqual(
            new[] { "http://stream.example.com:8000/live" },
            DlnaPolicy.TransportUriCandidates("  http://stream.example.com:8000/live ").ToArray());
        Assert.AreEqual(0, DlnaPolicy.TransportUriCandidates(" ").Count);
    }

    [TestMethod]
    public void MimeTypeFor_UsesExtensionAndDefaultsToMp3()
    {
        Assert.AreEqual("audio/mpeg", DlnaPolicy.MimeTypeFor("http://stream.example.com:8000/live"));
        Assert.AreEqual("audio/mpeg", DlnaPolicy.MimeTypeFor("http://h/a.mp3?x=1.flac"));
        Assert.AreEqual("audio/aac", DlnaPolicy.MimeTypeFor("http://h/radio.aac"));
        Assert.AreEqual("audio/flac", DlnaPolicy.MimeTypeFor("http://192.168.1.10:5123/media/abc.FLAC"));
        Assert.AreEqual("audio/mpeg", DlnaPolicy.MimeTypeFor("http://host.example.com/path.with.dot/stream"));
    }

    [TestMethod]
    public void BuildDidlLite_UsesAConcreteMimeTypeAndNoVendorNamespace()
    {
        string didl = DlnaPolicy.BuildDidlLite("My <Station>", "https://img.example.com/a.png", AudioSourceKind.Radio, "http://s.example.com/live.aac");

        XDocument document = XDocument.Parse(didl);
        XNamespace didlNs = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
        XElement item = document.Root!.Element(didlNs + "item")!;

        Assert.AreEqual("My <Station>", item.Element(dc + "title")!.Value);
        Assert.AreEqual("object.item.audioItem.audioBroadcast", item.Element(upnp + "class")!.Value);
        Assert.AreEqual("https://img.example.com/a.png", item.Element(upnp + "albumArtURI")!.Value);
        XElement res = item.Element(didlNs + "res")!;
        Assert.AreEqual("http-get:*:audio/aac:*", (string?)res.Attribute("protocolInfo"));
        Assert.AreEqual("http://s.example.com/live.aac", res.Value);
        Assert.IsFalse(didl.Contains("rincon", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void BuildDidlLite_LocalFile_IsAMusicTrack()
    {
        string didl = DlnaPolicy.BuildDidlLite("Song", null, AudioSourceKind.Files, "http://192.168.1.10:5123/media/abc.mp3");

        StringAssert.Contains(didl, "object.item.audioItem.musicTrack");
        Assert.IsFalse(didl.Contains("albumArtURI", StringComparison.Ordinal));
    }

    [TestMethod]
    public void IsRetryableWithoutMetadata_OnlyForFormatAndArgumentRejections()
    {
        Assert.IsTrue(DlnaPolicy.IsRetryableWithoutMetadata(714));
        Assert.IsTrue(DlnaPolicy.IsRetryableWithoutMetadata(402));
        Assert.IsFalse(DlnaPolicy.IsRetryableWithoutMetadata(701));
        Assert.IsFalse(DlnaPolicy.IsRetryableWithoutMetadata(null));
    }

    [TestMethod]
    public void History_DlnaDevicesMatchByUuidAndValidateTheirLocation()
    {
        CastHistoryDevice a = new() { Protocol = CastProtocol.Dlna, Name = "TV", Kind = "DLNA", Uuid = "1234-ABCD", Location = Location };
        CastHistoryDevice renamed = a with { Name = "Den TV", Uuid = "1234-abcd" };
        CastHistoryDevice sonosSameUuid = a with { Protocol = CastProtocol.Sonos };

        Assert.IsTrue(CastHistoryPolicy.Matches(a, renamed));
        Assert.IsFalse(CastHistoryPolicy.Matches(a, sonosSameUuid));

        CastHistoryDocument document = CastHistoryPolicy.CreateDocument();
        document.Networks.Add(new NetworkCastHistory { NetworkKey = "k", Devices = [a] });
        CastHistoryPolicy.Validate(document);

        document.Networks[0].Devices[0] = a with { Location = null };
        Assert.ThrowsExactly<FormatException>(() => CastHistoryPolicy.Validate(document));
    }

    [TestMethod]
    public void History_DlnaDeviceSurvivesAStorageRoundTrip()
    {
        CastHistoryDevice device = new() { Protocol = CastProtocol.Dlna, Name = "TV", Kind = "DLNA", Uuid = "u1", Location = Location };
        CastHistoryDocument document = CastHistoryPolicy.CreateDocument();
        document.Networks.Add(new NetworkCastHistory { NetworkKey = "k", Devices = [device] });

        CastHistoryDocument parsed = CastHistoryStorageFormat.Parse(CastHistoryStorageFormat.Serialize(document));

        CastHistoryDevice restored = parsed.Networks.Single().Devices.Single();
        Assert.AreEqual(CastProtocol.Dlna, restored.Protocol);
        Assert.AreEqual(Location, restored.Location);
    }
}
