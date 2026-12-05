using LibVLCSharp.Shared;

namespace Trdo.Services.Playback;

/// <summary>
/// A device the cast picker lists: either a renderer LibVLC found on the network (a
/// Chromecast), a Sonos player found by <see cref="SonosDiscovery"/>, or a generic DLNA renderer
/// found by <see cref="DlnaDiscovery"/>. Exactly one of <see cref="Item"/>, <see cref="Sonos"/>
/// and <see cref="Dlna"/> is set.
/// </summary>
public sealed class CastDevice
{
    internal CastDevice(RendererItem item)
    {
        Item = item;
        Name = CastDevicePolicy.DisplayName(item.Name);
        Kind = CastDevicePolicy.DescribeKind(item.Type);
    }

    internal CastDevice(SonosDevice sonos)
    {
        Sonos = sonos;
        Name = CastDevicePolicy.DisplayName(sonos.Name);
        Kind = sonos.Kind;
    }

    private CastDevice(SonosDevice dlna, bool isDlna)
    {
        Dlna = dlna;
        Name = CastDevicePolicy.DisplayName(dlna.Name);
        Kind = dlna.Kind;
    }

    internal static CastDevice FromDlna(SonosDevice renderer) => new(renderer, isDlna: true);

    /// <summary>
    /// The LibVLC handle. Always owned by the <see cref="CastRendererDiscovery"/> that found it,
    /// which disposes it when the row leaves the list; <see cref="CastRendererDiscovery.Claim"/>
    /// gives the player its own separate wrapper. Null for a Sonos row.
    /// </summary>
    internal RendererItem? Item { get; }

    /// <summary>
    /// The Sonos player, or null for any other kind of row. Deliberately not set for a DLNA
    /// renderer, so everything that reads this as "grouping, topology, recovery" stays Sonos-only.
    /// </summary>
    public SonosDevice? Sonos { get; }

    /// <summary>
    /// A generic DLNA / UPnP MediaRenderer found by <see cref="DlnaDiscovery"/>, or null. Driven
    /// by the Sonos playback path (see <see cref="SonosDevice.IsDlna"/>).
    /// </summary>
    public SonosDevice? Dlna { get; }

    /// <summary>The device audio is sent to over UPnP, Sonos or DLNA alike; null for a LibVLC renderer.</summary>
    internal SonosDevice? UpnpTarget => Sonos ?? Dlna;

    public bool IsSonos => Sonos is not null;

    public string Name { get; }

    /// <summary>What sort of device this is, e.g. "Chromecast" or "Sonos".</summary>
    public string Kind { get; }

    /// <summary>Segoe Fluent glyph for the row: a speaker for Sonos, a generic device otherwise.</summary>
    public string Glyph => IsSonos ? "" : "";

    internal CastHistoryDevice ToHistoryDevice() => Dlna is { } dlna
        ? new CastHistoryDevice
        {
            Protocol = CastProtocol.Dlna,
            Name = Name,
            Kind = Kind,
            Uuid = dlna.Uuid,
            Address = dlna.Address.ToString(),
            Port = dlna.Port,
            Location = dlna.DescriptionUrl,
        }
        : Sonos is { } sonos
        ? new CastHistoryDevice
        {
            Protocol = CastProtocol.Sonos,
            Name = Name,
            Kind = Kind,
            Uuid = sonos.Uuid,
            Address = sonos.Address.ToString(),
            Port = sonos.Port,
            Rooms = sonos.Rooms,
            RoomUuids = sonos.RoomUuids,
        }
        : new CastHistoryDevice
        {
            Protocol = CastProtocol.Renderer,
            Name = Name,
            Kind = Kind,
            RendererType = Item?.Type ?? string.Empty,
        };

    /// <summary>
    /// Whether a later discovery report refers to this device. The native pointer is the
    /// reliable test; the name/type comparison catches a re-announcement on another interface.
    /// </summary>
    internal bool Matches(RendererItem other) =>
        Item is not null &&
        (other.NativeReference == Item.NativeReference ||
         CastDevicePolicy.IsSameDevice(Item.Name, Item.Type, other.Name, other.Type));
}
