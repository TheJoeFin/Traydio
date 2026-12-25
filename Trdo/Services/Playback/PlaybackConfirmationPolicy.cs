using System;

namespace Trdo.Services.Playback;

/// <summary>
/// How long a backend gets to report playing after Play() before the attempt counts as
/// stalled and switches engines. Kept free of WinRT so it can be unit tested.
/// </summary>
public static class PlaybackConfirmationPolicy
{
    /// <summary>The floor for any engine.</summary>
    public static readonly TimeSpan MinimumTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// What LibVLC needs on top of its network cache before it reports playing: connect,
    /// HTTP response, first decode. A reconnect to a busy server has been measured at 5.3s,
    /// which made the old flat 5s deadline declare LibVLC stalled 126ms after it had started
    /// playing, and then switch engines away from a working stream.
    /// </summary>
    public static readonly TimeSpan LibVlcConnectAllowance = TimeSpan.FromSeconds(6);

    /// <param name="requiredBuffer">The user's buffer setting; the native engine waits this long before playing.</param>
    /// <param name="backend">The engine being confirmed.</param>
    /// <param name="libVlcNetworkCachingMs">LibVLC's effective network cache, which it fills before it reports playing.</param>
    public static TimeSpan GetTimeout(TimeSpan requiredBuffer, PlaybackBackendKind backend, int libVlcNetworkCachingMs)
    {
        TimeSpan scaled = requiredBuffer + requiredBuffer;
        TimeSpan timeout = scaled > MinimumTimeout ? scaled : MinimumTimeout;

        if (backend == PlaybackBackendKind.LibVlc)
        {
            TimeSpan libVlcNeeds = TimeSpan.FromMilliseconds(Math.Max(0, libVlcNetworkCachingMs)) + LibVlcConnectAllowance;
            if (libVlcNeeds > timeout)
            {
                timeout = libVlcNeeds;
            }
        }

        return timeout;
    }
}
