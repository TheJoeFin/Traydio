using Microsoft.VisualStudio.TestTools.UnitTesting;
using Trdo.Services.Playback;

namespace Trdo.Tests;

/// <summary>
/// Covers when the watchdog may start a recovery. In issue #174's logs it fired a retry 2.5s into
/// the user's resume, while the resume was still connecting; the two then fought over the
/// pipeline. The rule now: recover only when playback is wanted and nothing is in flight.
/// </summary>
[TestClass]
public sealed class WatchdogRecoveryDecisionTests
{
    [TestMethod]
    public void PlayingIsHealthyWhateverThePhase()
    {
        foreach (PlaybackAttemptPhase phase in new[]
                 {
                     PlaybackAttemptPhase.Idle, PlaybackAttemptPhase.Starting,
                     PlaybackAttemptPhase.Active, PlaybackAttemptPhase.Failed
                 })
        {
            Assert.AreEqual(WatchdogVerdict.Healthy, WatchdogRecoveryDecision.ForHealthCheck(isPlaying: true, phase), phase.ToString());
        }
    }

    [TestMethod]
    public void NotPlayingWhileAnAttemptIsConnectingDefersToIt()
    {
        Assert.AreEqual(
            WatchdogVerdict.AttemptInFlight,
            WatchdogRecoveryDecision.ForHealthCheck(isPlaying: false, PlaybackAttemptPhase.Starting));
    }

    [TestMethod]
    public void NotPlayingWhenWantedAndNothingInFlightRecovers()
    {
        Assert.AreEqual(
            WatchdogVerdict.Recover,
            WatchdogRecoveryDecision.ForHealthCheck(isPlaying: false, PlaybackAttemptPhase.Active));
    }

    [TestMethod]
    public void NotPlayingWhenPausedIsLeftAlone()
    {
        Assert.AreEqual(
            WatchdogVerdict.NotWanted,
            WatchdogRecoveryDecision.ForHealthCheck(isPlaying: false, PlaybackAttemptPhase.Idle));
    }

    [TestMethod]
    public void NotPlayingAfterAReportedFailureIsLeftAlone()
    {
        // Retrying here is what kept static and reconnects going after the error was shown.
        Assert.AreEqual(
            WatchdogVerdict.Failed,
            WatchdogRecoveryDecision.ForHealthCheck(isPlaying: false, PlaybackAttemptPhase.Failed));
    }

    [TestMethod]
    public void SilenceRecoversOnlyActivePlayback()
    {
        Assert.AreEqual(WatchdogVerdict.Recover, WatchdogRecoveryDecision.ForSilence(PlaybackAttemptPhase.Active));
        Assert.AreEqual(WatchdogVerdict.AttemptInFlight, WatchdogRecoveryDecision.ForSilence(PlaybackAttemptPhase.Starting));
        Assert.AreEqual(WatchdogVerdict.NotWanted, WatchdogRecoveryDecision.ForSilence(PlaybackAttemptPhase.Idle));
        Assert.AreEqual(WatchdogVerdict.Failed, WatchdogRecoveryDecision.ForSilence(PlaybackAttemptPhase.Failed));
    }

    [TestMethod]
    public void PollRecoveryIsDroppedIfTheStreamCameBackDuringTheDelay()
    {
        Assert.IsFalse(WatchdogRecoveryDecision.IsStillNeeded(RecoveryTrigger.NotPlaying, isPlaying: true, PlaybackAttemptPhase.Active));
        Assert.IsTrue(WatchdogRecoveryDecision.IsStillNeeded(RecoveryTrigger.NotPlaying, isPlaying: false, PlaybackAttemptPhase.Active));
    }

    [TestMethod]
    public void SilenceRecoveryIsNotDroppedJustBecauseTheEngineSaysPlaying()
    {
        // A silent stream still reports playing; that is the whole point of the silence monitor.
        Assert.IsTrue(WatchdogRecoveryDecision.IsStillNeeded(RecoveryTrigger.Silence, isPlaying: true, PlaybackAttemptPhase.Active));
    }

    [TestMethod]
    public void RecoveryIsDroppedIfTheUserActedDuringTheDelay()
    {
        foreach (RecoveryTrigger trigger in new[] { RecoveryTrigger.NotPlaying, RecoveryTrigger.Silence })
        {
            // Paused.
            Assert.IsFalse(WatchdogRecoveryDecision.IsStillNeeded(trigger, isPlaying: false, PlaybackAttemptPhase.Idle), trigger.ToString());

            // Pressed play, or another attempt started.
            Assert.IsFalse(WatchdogRecoveryDecision.IsStillNeeded(trigger, isPlaying: false, PlaybackAttemptPhase.Starting), trigger.ToString());

            // Failed and reported.
            Assert.IsFalse(WatchdogRecoveryDecision.IsStillNeeded(trigger, isPlaying: false, PlaybackAttemptPhase.Failed), trigger.ToString());
        }
    }

    [TestMethod]
    public void EveryVerdictHasADescription()
    {
        foreach (WatchdogVerdict verdict in System.Enum.GetValues<WatchdogVerdict>())
        {
            string description = WatchdogRecoveryDecision.Describe(verdict);
            Assert.IsFalse(string.IsNullOrWhiteSpace(description), verdict.ToString());
            Assert.AreNotEqual(verdict.ToString(), description, $"{verdict} fell through to the default description");
        }
    }
}
