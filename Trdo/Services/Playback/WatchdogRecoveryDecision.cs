namespace Trdo.Services.Playback;

/// <summary>What the watchdog should do about what it just observed.</summary>
public enum WatchdogVerdict
{
    /// <summary>The stream is playing; nothing to do.</summary>
    Healthy,

    /// <summary>Not playing, and the user does not want it to be.</summary>
    NotWanted,

    /// <summary>A play or recovery attempt owns the pipeline; let it finish.</summary>
    AttemptInFlight,

    /// <summary>Playback has failed and the user was told; wait for them to play again.</summary>
    Failed,

    /// <summary>Playback is wanted, nothing is in flight, and it is not working: start recovering.</summary>
    Recover
}

/// <summary>How one rung of the recovery ladder ended.</summary>
public enum RecoveryAttemptResult
{
    /// <summary>Playback was confirmed.</summary>
    Recovered,

    /// <summary>The rung ran and did not reach playback; the ladder should escalate.</summary>
    Failed,

    /// <summary>The rung did not run, or a user action superseded it. Not a failure.</summary>
    Skipped
}

/// <summary>What made the watchdog look at the stream.</summary>
public enum RecoveryTrigger
{
    /// <summary>The 5-second health poll found the backend not playing.</summary>
    NotPlaying,

    /// <summary>The output went silent while the backend reported playing.</summary>
    Silence
}

/// <summary>
/// The watchdog's "should I recover now?" rule, kept free of WinRT so it can be unit tested.
/// <para>
/// The watchdog used to decide from its own intent flag and the time since its last poll.
/// The poll time was not updated while playback was unwanted, so the first poll after the
/// user pressed play looked overdue and fired a retry while the user's own attempt was still
/// connecting. The two then fought over the pipeline. The watchdog now defers to the playback
/// attempt phase, which the player keeps: it only recovers when playback is wanted and nothing is in flight.
/// </para>
/// </summary>
public static class WatchdogRecoveryDecision
{
    /// <summary>The 5-second health poll's verdict.</summary>
    public static WatchdogVerdict ForHealthCheck(bool isPlaying, PlaybackAttemptPhase phase)
    {
        if (isPlaying)
        {
            return WatchdogVerdict.Healthy;
        }

        return FromPhase(phase);
    }

    /// <summary>
    /// Verdict when the output has gone silent. The backend still claims to be playing, so only
    /// the phase matters: silence during an attempt in flight is that attempt connecting.
    /// </summary>
    public static WatchdogVerdict ForSilence(PlaybackAttemptPhase phase) => FromPhase(phase);

    /// <summary>
    /// Re-checked after the recovery delay, just before acting. The stream may have come back
    /// on its own, the user may have paused, or another attempt may have started in the
    /// meantime. Any of those means this recovery is no longer wanted.
    /// </summary>
    public static bool IsStillNeeded(RecoveryTrigger trigger, bool isPlaying, PlaybackAttemptPhase phase)
    {
        if (phase != PlaybackAttemptPhase.Active)
        {
            return false;
        }

        // A silent stream still reports playing, so "playing" says nothing about whether the
        // silence is over. A poll-triggered recovery is moot once the stream is playing again.
        return trigger == RecoveryTrigger.Silence || !isPlaying;
    }

    /// <summary>One-line explanation of a verdict, for the log.</summary>
    public static string Describe(WatchdogVerdict verdict) => verdict switch
    {
        WatchdogVerdict.Healthy => "stream is playing",
        WatchdogVerdict.NotWanted => "playback is not wanted",
        WatchdogVerdict.AttemptInFlight => "a playback attempt is in flight",
        WatchdogVerdict.Failed => "playback already failed and was reported",
        WatchdogVerdict.Recover => "recovery needed",
        _ => verdict.ToString()
    };

    private static WatchdogVerdict FromPhase(PlaybackAttemptPhase phase) => phase switch
    {
        PlaybackAttemptPhase.Active => WatchdogVerdict.Recover,
        PlaybackAttemptPhase.Starting => WatchdogVerdict.AttemptInFlight,
        PlaybackAttemptPhase.Failed => WatchdogVerdict.Failed,
        _ => WatchdogVerdict.NotWanted
    };
}
