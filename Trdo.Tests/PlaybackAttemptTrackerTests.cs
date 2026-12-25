using Microsoft.VisualStudio.TestTools.UnitTesting;
using Trdo.Services.Playback;

namespace Trdo.Tests;

/// <summary>
/// Covers the single owner of "which playback attempt is current". The scenarios mirror the
/// overlaps seen in issue #174's logs: a watchdog retry and an engine switch running against the
/// user's own play, a superseded attempt cleaning up after its replacement, and a late event
/// restarting radio static after the failure had been reported.
/// </summary>
[TestClass]
public sealed class PlaybackAttemptTrackerTests
{
    [TestMethod]
    public void StartsIdleAndWantingNothing()
    {
        PlaybackAttemptTracker tracker = new();

        Assert.AreEqual(PlaybackAttemptPhase.Idle, tracker.Phase);
        Assert.IsFalse(tracker.WantsPlayback);
        Assert.IsFalse(tracker.IsInFlight);
        Assert.IsFalse(tracker.SuppressesBuffering);
    }

    [TestMethod]
    public void BeginPutsAnAttemptInFlight()
    {
        PlaybackAttemptTracker tracker = new();

        PlaybackAttempt attempt = tracker.Begin("user play", out string? superseded);

        Assert.IsNull(superseded, "Nothing was in flight to supersede.");
        Assert.AreEqual(PlaybackAttemptPhase.Starting, tracker.Phase);
        Assert.IsTrue(tracker.IsInFlight);
        Assert.IsTrue(tracker.WantsPlayback);
        Assert.IsTrue(tracker.IsCurrent(attempt));
        Assert.IsFalse(attempt.Token.IsCancellationRequested);
        Assert.AreEqual("user play", tracker.Owner);
    }

    [TestMethod]
    public void NewAttemptSupersedesTheOneInFlight()
    {
        // Issue #174: the user's resume was still connecting when the watchdog started a retry.
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt play = tracker.Begin("user play", out _);

        PlaybackAttempt retry = tracker.Begin("watchdog SoftRetry", out string? superseded);

        Assert.AreEqual("user play", superseded);
        Assert.IsTrue(play.Token.IsCancellationRequested, "The superseded attempt must be told to stand down.");
        Assert.IsFalse(tracker.IsCurrent(play));
        Assert.IsTrue(tracker.IsCurrent(retry));
        Assert.IsFalse(retry.Token.IsCancellationRequested);
        Assert.IsTrue(retry.Generation > play.Generation);
    }

    [TestMethod]
    public void BeginAfterASettledAttemptReportsNothingSuperseded()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt play = tracker.Begin("user play", out _);
        tracker.Settle(play);

        tracker.Begin("watchdog RebuildPipeline", out string? superseded);

        Assert.IsNull(superseded, "A settled attempt is not in flight, so nothing was cut short.");
    }

    [TestMethod]
    public void SettleHandsThePipelineBack()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);

        Assert.IsTrue(tracker.Settle(attempt));

        Assert.AreEqual(PlaybackAttemptPhase.Active, tracker.Phase);
        Assert.IsFalse(tracker.IsInFlight, "The watchdog may act once nothing is in flight.");
        Assert.IsTrue(tracker.WantsPlayback);
        Assert.IsTrue(tracker.IsCurrent(attempt), "Settling does not make the attempt stale.");
    }

    [TestMethod]
    public void SupersededAttemptCannotSettle()
    {
        // A late result from a superseded attempt must not mark the newer one as done.
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt old = tracker.Begin("user play", out _);
        tracker.Begin("user play", out _);

        Assert.IsFalse(tracker.Settle(old));
        Assert.AreEqual(PlaybackAttemptPhase.Starting, tracker.Phase, "The newer attempt is still in flight.");
    }

    [TestMethod]
    public void StopCancelsAndGoesIdle()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);

        Assert.IsTrue(tracker.Stop(), "An attempt was in flight.");

        Assert.AreEqual(PlaybackAttemptPhase.Idle, tracker.Phase);
        Assert.IsTrue(attempt.Token.IsCancellationRequested);
        Assert.IsFalse(tracker.IsCurrent(attempt));
        Assert.IsFalse(tracker.WantsPlayback);
    }

    [TestMethod]
    public void StopWithNothingInFlightReportsSo()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);
        tracker.Settle(attempt);

        Assert.IsFalse(tracker.Stop());
        Assert.AreEqual(PlaybackAttemptPhase.Idle, tracker.Phase);
    }

    [TestMethod]
    public void FailEntersTheTerminalStateAndStandsTheAttemptDown()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);

        Assert.IsTrue(tracker.Fail(attempt));

        Assert.AreEqual(PlaybackAttemptPhase.Failed, tracker.Phase);
        Assert.IsTrue(attempt.Token.IsCancellationRequested);
        Assert.IsFalse(tracker.IsCurrent(attempt),
            "Code still running for the failed attempt must see it is no longer current and not retry.");
        Assert.IsFalse(tracker.WantsPlayback);
        Assert.IsFalse(tracker.IsInFlight);
    }

    [TestMethod]
    public void FailedStateSuppressesBufferingUntilTheNextPlay()
    {
        // Issue #174: a late LibVLC buffering event restarted static after the failure was reported.
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);
        tracker.Fail(attempt);

        Assert.IsTrue(tracker.SuppressesBuffering);

        tracker.Begin("user play", out _);

        Assert.IsFalse(tracker.SuppressesBuffering, "A fresh play may report buffering again.");
    }

    [TestMethod]
    public void PauseAfterAFailureClearsIt()
    {
        PlaybackAttemptTracker tracker = new();
        tracker.Fail(tracker.Begin("user play", out _));

        tracker.Stop();

        Assert.AreEqual(PlaybackAttemptPhase.Idle, tracker.Phase);
        Assert.IsFalse(tracker.SuppressesBuffering);
    }

    [TestMethod]
    public void SupersededAttemptCannotFailTheNewerOne()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt old = tracker.Begin("user play", out _);
        PlaybackAttempt current = tracker.Begin("user play", out _);

        Assert.IsFalse(tracker.Fail(old));

        Assert.AreEqual(PlaybackAttemptPhase.Starting, tracker.Phase);
        Assert.IsFalse(current.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void FailingTwiceDoesNothingTheSecondTime()
    {
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);

        Assert.IsTrue(tracker.Fail(attempt));
        Assert.IsFalse(tracker.Fail(attempt));
        Assert.IsFalse(tracker.FailCurrent());
    }

    [TestMethod]
    public void FailCurrentFailsActivePlayback()
    {
        // The watchdog's ladder gave up on a stream that was playing and dropped.
        PlaybackAttemptTracker tracker = new();
        PlaybackAttempt attempt = tracker.Begin("user play", out _);
        tracker.Settle(attempt);

        Assert.IsTrue(tracker.FailCurrent());

        Assert.AreEqual(PlaybackAttemptPhase.Failed, tracker.Phase);
    }

    [TestMethod]
    public void FailCurrentDoesNothingWhenNothingIsWanted()
    {
        PlaybackAttemptTracker tracker = new();

        Assert.IsFalse(tracker.FailCurrent());
        Assert.AreEqual(PlaybackAttemptPhase.Idle, tracker.Phase);
    }

    [TestMethod]
    public void GenerationsOnlyGoUp()
    {
        PlaybackAttemptTracker tracker = new();
        long previous = tracker.Generation;

        PlaybackAttempt first = tracker.Begin("a", out _);
        Assert.IsTrue(first.Generation > previous);

        tracker.Stop();
        Assert.IsTrue(tracker.Generation > first.Generation);

        PlaybackAttempt second = tracker.Begin("b", out _);
        tracker.Fail(second);
        Assert.IsTrue(tracker.Generation > second.Generation);
    }
}
