using System;
using System.Diagnostics;
using System.Net.NetworkInformation;
using Windows.Networking.Connectivity;

namespace Trdo.Services;

/// <summary>
/// Answers "is this machine online?" for playback. It gives two answers of different
/// strength, and only the strong one may stop a play attempt.
/// <para>
/// <see cref="IsDefinitelyOffline"/> is true only when no network adapter is connected at
/// all: cable unplugged, Wi-Fi off, airplane mode. Windows knows that for certain, so
/// refusing to play on it is safe.
/// </para>
/// <para>
/// <see cref="WindowsReportsInternetAccess"/> is Windows' own opinion of whether the
/// connection reaches the internet, the one behind the taskbar's "No internet" icon. It is
/// a guess, and it is wrong on some machines with a working connection: Windows decides by
/// contacting a Microsoft test server, so a DNS filter, firewall, proxy or policy that gets
/// in the way of that check, or a network Windows has not finished identifying, leaves it
/// reporting no internet (no internet connection profile, or local access only). Playback
/// used to be refused on that opinion, and those users were told "No internet connection"
/// on every press of Play until Windows changed its mind. It is now consulted only to
/// explain a failure that has already happened, never to prevent an attempt.
/// </para>
/// </summary>
public static class NetworkStatusService
{
    // Each signal is logged when it changes rather than on every call. null = not yet observed.
    private static bool? _lastAdapterConnected;
    private static bool? _lastWindowsReportsInternet;

    /// <summary>
    /// True only when no network adapter is connected, so no stream could possibly play.
    /// Returns false when the check itself fails: an attempt that fails explains itself,
    /// whereas a refusal on a false positive leaves the user with no way to play.
    /// </summary>
    public static bool IsDefinitelyOffline()
    {
        try
        {
            // False only when every adapter other than loopback and tunnel adapters is down.
            bool connected = NetworkInterface.GetIsNetworkAvailable();
            LogTransition(ref _lastAdapterConnected, connected,
                connected ? "Network adapter connected" : "No network adapter connected");
            return !connected;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NetworkStatusService] Failed to check network adapters, assuming connected: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Whether Windows believes the current connection reaches the internet. A hint only:
    /// see the class remarks for why it must never stop playback on its own. Returns true
    /// when Windows can't be asked.
    /// </summary>
    public static bool WindowsReportsInternetAccess()
    {
        try
        {
            ConnectionProfile? profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null)
            {
                LogTransition(ref _lastWindowsReportsInternet, false,
                    "Windows reports no internet (no internet connection profile)");
                return false;
            }

            NetworkConnectivityLevel level = profile.GetNetworkConnectivityLevel();
            bool hasInternet = level is NetworkConnectivityLevel.InternetAccess
                or NetworkConnectivityLevel.ConstrainedInternetAccess;
            LogTransition(ref _lastWindowsReportsInternet, hasInternet,
                $"Windows reports {(hasInternet ? "internet" : "no internet")} (connectivity level {level})");
            return hasInternet;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NetworkStatusService] Failed to ask Windows about connectivity, assuming internet: {ex.Message}");
            return true;
        }
    }

    private static void LogTransition(ref bool? last, bool current, string message)
    {
        Debug.WriteLine($"[NetworkStatusService] {message}");

        if (last == current)
        {
            return;
        }

        last = current;
        LogService.Info("NetworkStatusService", message);
    }
}
