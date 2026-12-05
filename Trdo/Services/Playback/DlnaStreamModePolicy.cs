using System;
using System.Collections.Generic;

namespace Trdo.Services.Playback;

/// <summary>How a radio stream reaches a DLNA renderer.</summary>
public enum DlnaStreamMode
{
    /// <summary>Try the options below in turn, remembering the one that worked.</summary>
    Auto,

    /// <summary>The renderer fetches the station's own address itself. No load on this PC.</summary>
    Direct,

    /// <summary>This PC fetches the station and re-serves it over plain HTTP, with inline ICY metadata removed. Not for HLS.</summary>
    Relay,

    /// <summary>This PC re-encodes the station to MP3 with LibVLC and serves that. Handles HLS and codecs a renderer cannot play.</summary>
    Transcode,
}

/// <summary>
/// Decides which delivery modes to try for a DLNA renderer, and in what order. Pure, so the
/// ordering rules (what Auto tries, that HLS cannot be relayed, that Transcode needs LibVLC)
/// are unit tested without a network.
/// </summary>
public static class DlnaStreamModePolicy
{
    /// <summary>
    /// How much audio a renderer must have pulled from the relay before that alone proves it is
    /// playing (about six seconds of a 128 kbps stream), for renderers that never report PLAYING.
    /// </summary>
    public const long RelayEvidenceBytes = 96 * 1024;

    private static readonly TimeSpan EarlyAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LastAttemptTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The modes to try, first to last; never empty and never <see cref="DlnaStreamMode.Auto"/>.
    /// An explicit choice is the only mode tried, except that Relay on an HLS playlist becomes
    /// Transcode (a playlist cannot be passed through) and Transcode without LibVLC falls back
    /// to Direct. Auto tries what last worked for this device, then Direct, Relay, Transcode.
    /// </summary>
    public static IReadOnlyList<DlnaStreamMode> Plan(
        DlnaStreamMode chosen, DlnaStreamMode? learned, bool isHls, bool transcodeAvailable)
    {
        List<DlnaStreamMode> order = [];
        if (chosen == DlnaStreamMode.Auto)
        {
            if (learned is { } remembered && remembered != DlnaStreamMode.Auto)
            {
                order.Add(remembered);
            }

            foreach (DlnaStreamMode mode in new[] { DlnaStreamMode.Direct, DlnaStreamMode.Relay, DlnaStreamMode.Transcode })
            {
                if (!order.Contains(mode))
                {
                    order.Add(mode);
                }
            }
        }
        else
        {
            order.Add(chosen);
        }

        if (isHls)
        {
            bool hadRelay = order.Remove(DlnaStreamMode.Relay);
            if (hadRelay && !order.Contains(DlnaStreamMode.Transcode) && order.Count == 0)
            {
                order.Add(DlnaStreamMode.Transcode);
            }
        }

        if (!transcodeAvailable)
        {
            order.Remove(DlnaStreamMode.Transcode);
        }

        if (order.Count == 0)
        {
            order.Add(transcodeAvailable && isHls ? DlnaStreamMode.Transcode : DlnaStreamMode.Direct);
        }

        return order;
    }

    /// <summary>
    /// How long to wait for a renderer to report PLAYING. Shorter for an attempt that has a
    /// fallback behind it, so Auto does not make someone wait 20 seconds per mode.
    /// </summary>
    public static TimeSpan StartTimeout(bool isLastAttempt) => isLastAttempt ? LastAttemptTimeout : EarlyAttemptTimeout;

    /// <summary>Whether a failure should move on to the next mode rather than being reported.</summary>
    public static bool ShouldTryNext(int attemptIndex, int attemptCount) => attemptIndex + 1 < attemptCount;
}

/// <summary>
/// A per-device record of a <see cref="DlnaStreamMode"/>, keyed by the renderer's UDN, stored as
/// one short string ("udn=Mode;udn=Mode") in local settings. Used both for the mode someone picked
/// and for the mode Auto last found working.
/// </summary>
public static class DlnaStreamModeMap
{
    public static Dictionary<string, DlnaStreamMode> Parse(string? raw)
    {
        Dictionary<string, DlnaStreamMode> map = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return map;
        }

        foreach (string pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            string key = pair[..equals];
            if (Enum.TryParse(pair[(equals + 1)..], ignoreCase: true, out DlnaStreamMode mode) && Enum.IsDefined(mode))
            {
                map[key] = mode;
            }
        }

        return map;
    }

    public static string Serialize(IReadOnlyDictionary<string, DlnaStreamMode> map)
    {
        List<string> pairs = [];
        foreach ((string key, DlnaStreamMode mode) in map)
        {
            if (CanStore(key))
            {
                pairs.Add($"{key}={mode}");
            }
        }

        return string.Join(';', pairs);
    }

    /// <summary>A key that would not survive the format (empty, or holding a separator) is not stored.</summary>
    public static bool CanStore(string key) =>
        !string.IsNullOrWhiteSpace(key) && !key.Contains(';') && !key.Contains('=');

    /// <summary>The mode recorded for <paramref name="key"/>, or null when there is none.</summary>
    public static DlnaStreamMode? Get(string? raw, string key) =>
        Parse(raw).TryGetValue(key, out DlnaStreamMode mode) ? mode : null;

    /// <summary>The map with <paramref name="key"/> set to <paramref name="mode"/>; <see cref="DlnaStreamMode.Auto"/> removes it when <paramref name="dropAuto"/> is set.</summary>
    public static string With(string? raw, string key, DlnaStreamMode mode, bool dropAuto)
    {
        Dictionary<string, DlnaStreamMode> map = Parse(raw);
        if (!CanStore(key))
        {
            return Serialize(map);
        }

        if (dropAuto && mode == DlnaStreamMode.Auto)
        {
            map.Remove(key);
        }
        else
        {
            map[key] = mode;
        }

        return Serialize(map);
    }
}
