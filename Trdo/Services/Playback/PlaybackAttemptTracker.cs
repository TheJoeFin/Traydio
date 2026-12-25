using System;
using System.Threading;

namespace Trdo.Services.Playback;

/// <summary>
/// Where the current playback attempt stands. See <see cref="PlaybackAttemptTracker"/>.
/// </summary>
public enum PlaybackAttemptPhase
{
    /// <summary>Nobody wants audio: nothing played yet, or the user paused, stopped or changed station.</summary>
    Idle,

    /// <summary>
    /// An attempt is opening the stream and has not settled yet. It owns the playback pipeline:
    /// nothing else may prepare, switch engines or recover until it settles, fails or is superseded.
    /// </summary>
    Starting,

    /// <summary>
    /// The user wants audio and no attempt is in flight. Either playback was confirmed, or the last
    /// attempt settled without it. If the stream is not playing now, the watchdog may start a recovery attempt.
    /// </summary>
    Active,

    /// <summary>
    /// The last attempt gave up and told the user. Nothing retries, and buffering is not reported
    /// (so radio static stays off), until the user plays again.
    /// </summary>
    Failed
}

/// <summary>
/// One playback attempt: its generation number, and a token that is cancelled the moment
/// the attempt is superseded, stopped or failed.
/// </summary>
public readonly record struct PlaybackAttempt(long Generation, CancellationToken Token);

/// <summary>
/// The single owner of "which playback attempt is current".
/// <para>
/// Before this existed, the user's play, the confirmation-deadline engine switch, a backend's
/// failure fallback and the watchdog's recovery ladder each decided for themselves when to
/// prepare, switch engines or retry. They overlapped: a watchdog retry would start while the
/// user's play was still connecting, an engine switch would race the fallback, and a
/// superseded prepare would leave an orphaned connection open. Every one of those paths now
/// runs as an attempt from here. Starting an attempt cancels the previous one's token, and
/// code still running for a superseded attempt checks <see cref="IsCurrent"/> before it
/// touches the pipeline.
/// </para>
/// <para>
/// Free of WinRT types so it can be unit tested.
/// </para>
/// </summary>
public sealed class PlaybackAttemptTracker
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;
    private long _generation;
    private PlaybackAttemptPhase _phase = PlaybackAttemptPhase.Idle;
    private string _owner = "none";

    public PlaybackAttemptPhase Phase
    {
        get
        {
            lock (_lock)
            {
                return _phase;
            }
        }
    }

    public long Generation
    {
        get
        {
            lock (_lock)
            {
                return _generation;
            }
        }
    }

    /// <summary>Who started the current attempt, for the log.</summary>
    public string Owner
    {
        get
        {
            lock (_lock)
            {
                return _owner;
            }
        }
    }

    /// <summary>Whether the user currently wants audio: an attempt is in flight or playback is active.</summary>
    public bool WantsPlayback => Phase is PlaybackAttemptPhase.Starting or PlaybackAttemptPhase.Active;

    /// <summary>Whether an attempt is in flight and owns the pipeline.</summary>
    public bool IsInFlight => Phase == PlaybackAttemptPhase.Starting;

    /// <summary>
    /// Whether a "buffering" signal should be swallowed. A failed attempt has torn its source
    /// down, so any buffering reported now is a late event from that teardown, not a stream
    /// searching for signal. Without this a late LibVLC buffering event restarted radio static
    /// after the failure had already been reported.
    /// </summary>
    public bool SuppressesBuffering => Phase == PlaybackAttemptPhase.Failed;

    /// <summary>
    /// Starts a new attempt and supersedes whatever was current: its token is cancelled.
    /// </summary>
    /// <param name="owner">Who is starting it, for the log ("user play", "watchdog SoftRetry"...).</param>
    /// <param name="supersededOwner">
    /// The owner of the attempt this one replaced if that attempt was still in flight, otherwise null.
    /// </param>
    public PlaybackAttempt Begin(string owner, out string? supersededOwner)
    {
        CancellationTokenSource? previous;
        PlaybackAttempt attempt;

        lock (_lock)
        {
            supersededOwner = _phase == PlaybackAttemptPhase.Starting ? _owner : null;
            previous = _cts;
            _cts = new CancellationTokenSource();
            _generation++;
            _phase = PlaybackAttemptPhase.Starting;
            _owner = owner;
            attempt = new PlaybackAttempt(_generation, _cts.Token);
        }

        CancelAndDispose(previous);
        return attempt;
    }

    /// <summary>
    /// The user no longer wants audio (pause, stop, station change). Cancels any attempt in
    /// flight and returns to <see cref="PlaybackAttemptPhase.Idle"/>.
    /// </summary>
    /// <returns>True if an attempt was in flight and has been cancelled.</returns>
    public bool Stop()
    {
        CancellationTokenSource? previous;
        bool wasInFlight;

        lock (_lock)
        {
            wasInFlight = _phase == PlaybackAttemptPhase.Starting;
            previous = _cts;
            _cts = null;
            _generation++;
            _phase = PlaybackAttemptPhase.Idle;
            _owner = "none";
        }

        CancelAndDispose(previous);
        return wasInFlight;
    }

    /// <summary>Whether <paramref name="attempt"/> is still the current attempt.</summary>
    public bool IsCurrent(PlaybackAttempt attempt)
    {
        lock (_lock)
        {
            return attempt.Generation == _generation;
        }
    }

    /// <summary>
    /// The attempt has finished trying, whether or not it reached playback. It hands the
    /// pipeline back (<see cref="PlaybackAttemptPhase.Starting"/> to <see cref="PlaybackAttemptPhase.Active"/>),
    /// so the watchdog can act if the stream is not playing.
    /// </summary>
    /// <returns>False if the attempt had already been superseded, stopped or failed.</returns>
    public bool Settle(PlaybackAttempt attempt)
    {
        lock (_lock)
        {
            if (attempt.Generation != _generation || _phase != PlaybackAttemptPhase.Starting)
            {
                return false;
            }

            _phase = PlaybackAttemptPhase.Active;
            return true;
        }
    }

    /// <summary>
    /// The attempt gave up. Moves to <see cref="PlaybackAttemptPhase.Failed"/> and cancels its
    /// token, so anything still running for it stands down. The attempt stops being current.
    /// </summary>
    /// <returns>False if the attempt had already been superseded or stopped.</returns>
    public bool Fail(PlaybackAttempt attempt)
    {
        CancellationTokenSource? previous;

        lock (_lock)
        {
            if (attempt.Generation != _generation || _phase is PlaybackAttemptPhase.Idle or PlaybackAttemptPhase.Failed)
            {
                return false;
            }

            previous = MarkFailedLocked();
        }

        CancelAndDispose(previous);
        return true;
    }

    /// <summary>
    /// Fails whatever is current, for a failure that does not come from a particular attempt:
    /// the watchdog's ladder giving up, or a backend failing under active playback with nothing left to try.
    /// </summary>
    /// <returns>False if nothing wanted playback (idle, or already failed).</returns>
    public bool FailCurrent()
    {
        CancellationTokenSource? previous;

        lock (_lock)
        {
            if (_phase is PlaybackAttemptPhase.Idle or PlaybackAttemptPhase.Failed)
            {
                return false;
            }

            previous = MarkFailedLocked();
        }

        CancelAndDispose(previous);
        return true;
    }

    private CancellationTokenSource? MarkFailedLocked()
    {
        CancellationTokenSource? previous = _cts;
        _cts = null;

        // A new generation, so code still running for the failed attempt sees it is no longer
        // current and stands down rather than treating its cancellation as a fresh error to retry.
        _generation++;
        _phase = PlaybackAttemptPhase.Failed;
        return previous;
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (AggregateException)
        {
            // A registered callback threw. The token is cancelled regardless, which is all we need.
        }

        cts.Dispose();
    }
}
