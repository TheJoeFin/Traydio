using Microsoft.UI.Dispatching;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Trdo.Services.Playback;

/// <summary>
/// Finds generic DLNA / UPnP MediaRenderers (smart TVs, AV receivers, network speakers) and
/// keeps them in the cast picker's list for as long as it runs. Like <see cref="SonosDiscovery"/>
/// it lives only while a picker is open: an SSDP search every few seconds, each answer's device
/// description fetched once and cached, and disposing stops it and removes the rows it added.
/// <para>
/// Sonos players answer this search too; they are dropped so each shows once, through
/// <see cref="SonosDiscovery"/>. A renderer is only removed after it has stayed silent for
/// several rounds in a row, since one lost UDP reply is not the device leaving.
/// </para>
/// </summary>
public sealed class DlnaDiscovery : IDisposable
{
    private const string Component = "DlnaDiscovery";
    private const int MissedRoundsBeforeRemoval = 3;
    private static readonly TimeSpan RoundInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DescriptionTimeout = TimeSpan.FromSeconds(5);

    private readonly DispatcherQueue _uiQueue;
    private readonly ObservableCollection<CastDevice> _devices;
    private readonly HttpClient _http = new() { Timeout = DescriptionTimeout };
    private readonly CancellationTokenSource _cts = new();

    // Description lookups by LOCATION, so a 5-second round does not refetch what it has seen.
    // A null value is a device that answered but is not one to list. Touched only by the search loop.
    private readonly Dictionary<string, SonosDevice?> _resolved = new(StringComparer.OrdinalIgnoreCase);

    // Consecutive rounds each listed renderer has gone unanswered. Touched only on the UI thread.
    private readonly Dictionary<string, int> _missedRounds = new(StringComparer.OrdinalIgnoreCase);
    private bool _isDisposed;

    public DlnaDiscovery(DispatcherQueue uiQueue, ObservableCollection<CastDevice> devices)
    {
        _uiQueue = uiQueue;
        _devices = devices;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Traydio/2.1 (Windows)");
    }

    /// <summary>Begins searching. False when no network interface could be used at all.</summary>
    public bool Start()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        int interfaces = SonosDiscovery.LocalIPv4Addresses().Count;
        if (interfaces == 0)
        {
            LogService.Warn(Component, "No IPv4 network interface is up; cannot search for DLNA renderers");
            return false;
        }

        _ = RunAsync(_cts.Token);
        LogService.Info(Component, $"DLNA search started on {interfaces} interface(s)");
        return true;
    }

    /// <summary>
    /// Reads a renderer's device description. Null when it cannot be reached or is not
    /// something to list (no AVTransport, or a Sonos player). Used for the periodic search and to
    /// check a remembered renderer is still there.
    /// </summary>
    public static async Task<SonosDevice?> ResolveAsync(HttpClient http, string locationUrl, CancellationToken cancellationToken)
    {
        string xml = await http.GetStringAsync(locationUrl, cancellationToken).ConfigureAwait(false);
        return DlnaPolicy.ParseDeviceDescription(xml, locationUrl) is { } description
            ? SonosDevice.FromDlna(description, locationUrl)
            : null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                DateTime roundStart = DateTime.UtcNow;
                try
                {
                    List<string> locations = await SonosDiscovery.SearchAsync(
                        DlnaPolicy.BuildSearchRequest(SonosDiscovery.SsdpMulticastAddress.ToString(), SonosDiscovery.SsdpPort, 2),
                        DlnaPolicy.ParseSearchResponseLocation,
                        cancellationToken).ConfigureAwait(false);

                    List<SonosDevice> seen = [];
                    foreach (string location in locations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (await ResolveCachedAsync(location, cancellationToken).ConfigureAwait(false) is { } device &&
                            !seen.Exists(existing => existing.SameTargetAs(device)))
                        {
                            seen.Add(device);
                        }
                    }

                    if (!_uiQueue.TryEnqueue(() => ReconcileOnUiThread(seen)))
                    {
                        LogService.Warn(Component, "UI queue is gone; dropping a discovery result");
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogService.Warn(Component, $"Search round failed: {ex.Message}");
                }

                TimeSpan wait = RoundInterval - (DateTime.UtcNow - roundStart);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<SonosDevice?> ResolveCachedAsync(string location, CancellationToken cancellationToken)
    {
        if (_resolved.TryGetValue(location, out SonosDevice? cached))
        {
            return cached;
        }

        try
        {
            SonosDevice? device = await ResolveAsync(_http, location, cancellationToken).ConfigureAwait(false);
            _resolved[location] = device;
            return device;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not cached: a renderer that is still booting may answer next round.
            LogService.Warn(Component, $"Could not read the description at {location}: {ex.Message}");
            return null;
        }
    }

    private void ReconcileOnUiThread(List<SonosDevice> seen)
    {
        if (_isDisposed)
        {
            return;
        }

        foreach (SonosDevice device in seen)
        {
            _missedRounds[device.Uuid] = 0;

            int index = IndexOf(device);
            if (index >= 0)
            {
                SonosDevice existing = _devices[index].Dlna!;
                if (string.Equals(existing.Name, device.Name, StringComparison.Ordinal) &&
                    existing.Address.Equals(device.Address) && existing.Port == device.Port &&
                    string.Equals(existing.AvTransportControlUrl, device.AvTransportControlUrl, StringComparison.Ordinal))
                {
                    continue;
                }

                LogService.Info(Component, $"DLNA renderer '{existing.Name}' changed");
                _devices.RemoveAt(index);
            }

            CastDevice cast = CastDevice.FromDlna(device);
            List<string> names = new(_devices.Count);
            foreach (CastDevice row in _devices)
            {
                names.Add(row.Name);
            }

            _devices.Insert(CastDevicePolicy.InsertionIndex(names, cast.Name), cast);
            LogService.Info(Component,
                $"Found DLNA renderer '{device.Name}' at {device.Address}:{device.Port} (volume={device.HasVolumeControl})");
        }

        for (int i = _devices.Count - 1; i >= 0; i--)
        {
            if (_devices[i].Dlna is not { } existing || seen.Exists(device => device.SameTargetAs(existing)))
            {
                continue;
            }

            int missed = _missedRounds.GetValueOrDefault(existing.Uuid) + 1;
            if (missed < MissedRoundsBeforeRemoval)
            {
                _missedRounds[existing.Uuid] = missed;
                continue;
            }

            _missedRounds.Remove(existing.Uuid);
            LogService.Info(Component, $"DLNA renderer '{existing.Name}' left the network");
            _devices.RemoveAt(i);
        }
    }

    private int IndexOf(SonosDevice device)
    {
        for (int i = 0; i < _devices.Count; i++)
        {
            if (_devices[i].Dlna is { } existing && existing.SameTargetAs(device))
            {
                return i;
            }
        }

        return -1;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _http.Dispose();

        for (int i = _devices.Count - 1; i >= 0; i--)
        {
            if (_devices[i].Dlna is not null)
            {
                _devices.RemoveAt(i);
            }
        }

        LogService.Info(Component, "DLNA search stopped");
    }
}
