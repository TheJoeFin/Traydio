using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using Trdo.Services.Playback;

namespace Trdo.Tests;

/// <summary>
/// Covers how long an engine gets to report playing before the attempt switches engines. In
/// issue #174's logs a flat 5s deadline declared LibVLC stalled 126ms after it had reached
/// Playing on a 5.3s reconnect, and the switch that followed tore down a working stream.
/// </summary>
[TestClass]
public sealed class PlaybackConfirmationPolicyTests
{
    private const int DefaultLibVlcCachingMs = 3000;

    [TestMethod]
    public void NativeWithNoBufferGetsTheFloor()
    {
        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.Zero, PlaybackBackendKind.Native, DefaultLibVlcCachingMs);

        Assert.AreEqual(PlaybackConfirmationPolicy.MinimumTimeout, timeout);
    }

    [TestMethod]
    public void NativeScalesWithTheBufferSetting()
    {
        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.FromSeconds(4), PlaybackBackendKind.Native, DefaultLibVlcCachingMs);

        Assert.AreEqual(TimeSpan.FromSeconds(8), timeout);
    }

    [TestMethod]
    public void NativeIgnoresLibVlcCaching()
    {
        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.Zero, PlaybackBackendKind.Native, 20_000);

        Assert.AreEqual(PlaybackConfirmationPolicy.MinimumTimeout, timeout);
    }

    [TestMethod]
    public void LibVlcGetsItsCacheOnTopOfTheConnectAllowance()
    {
        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.Zero, PlaybackBackendKind.LibVlc, DefaultLibVlcCachingMs);

        Assert.AreEqual(TimeSpan.FromMilliseconds(DefaultLibVlcCachingMs) + PlaybackConfirmationPolicy.LibVlcConnectAllowance, timeout);
    }

    [TestMethod]
    public void LibVlcCoversTheReconnectMeasuredInTheIssue()
    {
        TimeSpan measuredReconnect = TimeSpan.FromSeconds(5.3);

        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.Zero, PlaybackBackendKind.LibVlc, DefaultLibVlcCachingMs);

        Assert.IsTrue(timeout > measuredReconnect, $"{timeout} would cut off a {measuredReconnect} reconnect");
    }

    [TestMethod]
    public void LibVlcStillScalesWithALargeBufferSetting()
    {
        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.FromSeconds(8), PlaybackBackendKind.LibVlc, 8000);

        Assert.AreEqual(TimeSpan.FromSeconds(16), timeout, "2 x 8s buffer beats 8s cache + allowance");
    }

    [TestMethod]
    public void NegativeCachingIsTreatedAsNone()
    {
        TimeSpan timeout = PlaybackConfirmationPolicy.GetTimeout(TimeSpan.Zero, PlaybackBackendKind.LibVlc, -1);

        Assert.AreEqual(PlaybackConfirmationPolicy.LibVlcConnectAllowance, timeout);
    }
}
