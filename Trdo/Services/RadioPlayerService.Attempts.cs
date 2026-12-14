using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Trdo.Services.Playback;

namespace Trdo.Services;

/// <summary>
/// Playback attempt ownership: one attempt at a time, and one place that decides it failed.
/// <para>
/// The user's play, a backend's failure fallback and the watchdog's recovery ladder used to
/// act independently. Each prepared streams, switched engines and retried on its own timer,
/// so they overlapped and undid each other's work. Every one of them now starts an attempt
/// from <see cref="_attempts"/>. Starting one cancels the previous attempt's token. Code
/// still running for a superseded attempt checks whether it is current before touching the
/// pipeline. The watchdog only recovers when no attempt is in flight.
/// </para>
/// </summary>
public sealed partial class RadioPlayerService
{
    private const string AttemptLog = "PlaybackAttempt";

    private readonly PlaybackAttemptTracker _attempts = new();

    // A backend failure that arrived while an attempt was in flight. That attempt's
    // confirmation wait picks it up and ends early, so the attempt decides whether to
    // switch engines. The failure event no longer starts a second, competing switch.
    // Written and read on the UI thread.
    private volatile PendingBackendFailure? _pendingBackendFailure;

    // What the engine said when the current attempt's backend failed, for the error message.
    private string? _lastAttemptFailureDetail;

    private sealed record PendingBackendFailure(long Generation, PlaybackBackendKind Backend, string Message);

    /// <summary>
    /// Where the current playback attempt stands. The watchdog reads this so it never starts a
    /// recovery while an attempt is still connecting.
    /// </summary>
    public PlaybackAttemptPhase AttemptPhase => _attempts.Phase;

    /// <summary>
    /// Whether the user currently wants audio: either a backend is already playing, or an
    /// attempt is in flight or active. Pause, Stop and a reported failure all clear it.
    /// <para>
    /// Recovery paths need this rather than <c>ActiveBackend.IsPlaying</c>: they run because a
    /// backend just failed, and a backend that failed on the first play never reached Playing.
    /// </para>
    /// </summary>
    private bool IsPlaybackWanted => IsPlaying || _attempts.WantsPlayback;

    /// <summary>
    /// Starts a new playback attempt, superseding any attempt in flight.
    /// </summary>
    private PlaybackAttempt BeginPlaybackAttempt(string owner)
    {
        PlaybackAttempt attempt = _attempts.Begin(owner, out string? superseded);
        _pendingBackendFailure = null;
        _lastAttemptFailureDetail = null;

        LogService.Info(AttemptLog, superseded is null
            ? $"Attempt #{attempt.Generation} started ({owner})"
            : $"Attempt #{attempt.Generation} started ({owner}); attempt superseded: '{superseded}' was still in flight and stands down");

        return attempt;
    }

    /// <summary>
    /// Cancels any in-flight attempt because the user no longer wants audio (pause, stop,
    /// station change). Used so a play/pause toggle received while still buffering aborts the
    /// attempt instead of letting it resume playback after the user asked to stop.
    /// </summary>
    private void CancelPendingPlayAttempt()
    {
        _pendingBackendFailure = null;
        if (_attempts.Stop())
        {
            LogService.Info(AttemptLog, "Attempt superseded: the in-flight attempt was cancelled (pause, stop or station change)");
        }
    }

    /// <summary>
    /// Hands the pipeline back after an attempt has finished trying. Callers arm the watchdog
    /// themselves when playback was confirmed.
    /// </summary>
    /// <returns>False if the attempt was superseded before it finished.</returns>
    private bool SettlePlaybackAttempt(PlaybackAttempt attempt, bool confirmed)
    {
        if (!_attempts.Settle(attempt))
        {
            LogService.Info(AttemptLog, $"Attempt #{attempt.Generation} finished after it was superseded; ignoring its result");
            return false;
        }

        LogService.Info(AttemptLog, confirmed
            ? $"Attempt #{attempt.Generation} confirmed playback"
            : $"Attempt #{attempt.Generation} settled without confirmed playback; the watchdog may recover it");
        return true;
    }

    /// <summary>
    /// Takes a backend failure that was handed to the current attempt, if the backend that
    /// failed is still the active one.
    /// </summary>
    private bool TryTakePendingBackendFailure(out string? message)
    {
        PendingBackendFailure? pending = _pendingBackendFailure;
        if (pending is not null &&
            pending.Generation == _attempts.Generation &&
            pending.Backend == ActivePlaybackBackend)
        {
            _pendingBackendFailure = null;
            _lastAttemptFailureDetail = pending.Message;
            message = pending.Message;
            return true;
        }

        message = null;
        return false;
    }

    /// <summary>
    /// Reports a failure for <paramref name="attempt"/> and enters the failed state, unless a
    /// newer attempt has taken over (in which case this one's failure is moot).
    /// </summary>
    private void FailPlaybackAttempt(PlaybackAttempt attempt, string? detail, bool tooManyAttempts = false)
    {
        if (!_attempts.IsCurrent(attempt))
        {
            LogService.Info(AttemptLog, $"Attempt #{attempt.Generation} failed after it was superseded; not reporting ({detail ?? "no detail"})");
            return;
        }

        EnterFailedState(attempt, detail);
        ReportPlaybackFailure(detail, tooManyAttempts);
    }

    /// <summary>
    /// As <see cref="FailPlaybackAttempt"/>, but probes the stream first so the message says
    /// what is actually wrong. The failed state is entered before the probe, so retries and
    /// radio static stop at once rather than after the probe's round trip.
    /// </summary>
    private async Task FailPlaybackAttemptWithDiagnosisAsync(PlaybackAttempt attempt, string? engineDetail, bool tooManyAttempts)
    {
        if (!_attempts.IsCurrent(attempt))
        {
            LogService.Info(AttemptLog, $"Attempt #{attempt.Generation} failed after it was superseded; not reporting ({engineDetail ?? "no detail"})");
            return;
        }

        EnterFailedState(attempt, engineDetail);
        await ReportPlaybackFailureWithDiagnosisAsync(engineDetail, tooManyAttempts);
    }

    /// <summary>
    /// The single terminal state for a radio stream that could not be played. Cancels the
    /// attempt, closes every connection, stops metadata polling, disarms the watchdog and
    /// says "not buffering", which is what stops radio static. Buffering stays suppressed
    /// until the next Play, so a late engine event cannot restart the static.
    /// </summary>
    /// <param name="attempt">The attempt that failed, or null to fail whatever is current.</param>
    private void EnterFailedState(PlaybackAttempt? attempt, string? reason)
    {
        bool entered = attempt is { } owned ? _attempts.Fail(owned) : _attempts.FailCurrent();
        if (!entered)
        {
            LogService.Info(AttemptLog, $"Not entering failed state ({reason ?? "no detail"}): the attempt was already superseded or stopped");
            return;
        }

        LogService.Warn(AttemptLog,
            $"Entered failed state ({reason ?? "no detail"}); retries, buffering and connections stop until the next Play");
        _pendingBackendFailure = null;

        try
        {
            SetInternalStateChange(true);
            ActiveBackend.Pause();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RadioPlayerService] Error pausing on failure: {ex.Message}");
        }

        StopMetadata();

        // Both engines, not just the active one: an engine switch mid-attempt can leave the
        // other one holding a connection that still counts against the server's client limit.
        try
        {
            _nativeBackend.ClearSource();
            _libVlcBackend?.ClearSource();
            _player.Source = null;
        }
        catch (Exception ex)
        {
            LogService.Warn(AttemptLog, $"Clearing sources on failure threw: {ex.Message}");
        }

        _watchdog.NotifyPlaybackFailed();

        // Raised even when manual buffering was already off: the backend's own buffering
        // signal may have been the one that started the static.
        _isManuallyBuffering = false;
        TryEnqueueOnUi(() =>
        {
            BufferingStateChanged?.Invoke(this, false);
            PlaybackStateChanged?.Invoke(this, false);
            ScheduleSystemMediaTransportControlsUpdate();
        });
    }

    /// <summary>
    /// Called by the watchdog when its recovery ladder has run out. Enters the failed state and
    /// tells the user, instead of leaving the player buffering (and radio static playing) with
    /// nothing left to try.
    /// </summary>
    public void FailPlaybackAfterRecoveryGaveUp()
    {
        TryEnqueueOnUi(() =>
        {
            if (UsesSonosForActiveSource)
            {
                return;
            }

            // Only fail playback that is active and stuck. A user play that began after the
            // ladder gave up is a fresh attempt and must not be killed by the old ladder's verdict.
            PlaybackAttemptPhase phase = _attempts.Phase;
            if (phase != PlaybackAttemptPhase.Active)
            {
                LogService.Info(AttemptLog, $"Watchdog gave up, but playback is {phase}; leaving it alone");
                return;
            }

            const string detail = "the stream kept stopping and could not be recovered";
            EnterFailedState(null, detail);
            _ = ReportPlaybackFailureWithDiagnosisAsync(detail, tooManyAttempts: true);
        });
    }

    /// <summary>
    /// Runs one rung of the watchdog's recovery ladder as a playback attempt, on the UI thread
    /// like every other attempt. A user pause or play supersedes it, which cancels it.
    /// </summary>
    /// <returns>
    /// Whether the rung reached confirmed playback, failed, or was skipped or superseded. A
    /// superseded rung must not count as a failure: the ladder would escalate because the user
    /// pressed pause.
    /// </returns>
    public Task<RecoveryAttemptResult> RunRecoveryAttemptAsync(RecoveryAction action, CancellationToken cancellationToken)
    {
        if (_uiQueue is null || _uiQueue.HasThreadAccess)
        {
            return RunRecoveryAttemptOnUiAsync(action, cancellationToken);
        }

        TaskCompletionSource<RecoveryAttemptResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = _uiQueue.TryEnqueue(async () =>
        {
            try
            {
                tcs.SetResult(await RunRecoveryAttemptOnUiAsync(action, cancellationToken));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });

        if (!queued)
        {
            tcs.TrySetResult(RecoveryAttemptResult.Skipped);
        }

        return tcs.Task;
    }

    private async Task<RecoveryAttemptResult> RunRecoveryAttemptOnUiAsync(RecoveryAction action, CancellationToken cancellationToken)
    {
        // Final check, on the thread where attempts change: the watchdog decided from a
        // snapshot, and the user may have paused or pressed play since.
        PlaybackAttemptPhase phase = _attempts.Phase;
        if (phase != PlaybackAttemptPhase.Active || string.IsNullOrWhiteSpace(_streamUrl) || UsesSonosForActiveSource)
        {
            LogService.Info(AttemptLog, $"Watchdog skipped {action}: playback is {phase}");
            return RecoveryAttemptResult.Skipped;
        }

        PlaybackAttempt attempt = BeginPlaybackAttempt($"watchdog {action}");
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, cancellationToken);
        bool started = false;
        bool superseded = false;

        try
        {
            started = action switch
            {
                RecoveryAction.SoftRetry => await SoftRetryCoreAsync(linked.Token),
                RecoveryAction.RebuildPipeline => await RebuildPlaybackPipelineInternalAsync(recycleBackend: true, linked.Token),
                RecoveryAction.SwitchBackend => await SwitchBackendAndRebuildCoreAsync(linked.Token),
                _ => false
            };
        }
        catch (OperationCanceledException) when (!_attempts.IsCurrent(attempt))
        {
            // Reported below.
        }
        finally
        {
            superseded = !_attempts.IsCurrent(attempt);
            if (!superseded)
            {
                if (!started)
                {
                    // Still ours (the rung failed, or the watchdog itself was stopped): make
                    // sure nothing is left saying "buffering" before handing the pipeline back.
                    SetManualBuffering(false);
                }

                SettlePlaybackAttempt(attempt, started);
            }
        }

        if (superseded)
        {
            LogService.Info(AttemptLog, $"Attempt #{attempt.Generation} (watchdog {action}) superseded; standing down");
            return RecoveryAttemptResult.Skipped;
        }

        return started ? RecoveryAttemptResult.Recovered : RecoveryAttemptResult.Failed;
    }

    /// <summary>
    /// The gentlest rung: drop the source and play the same URL again on the same engine.
    /// </summary>
    private async Task<bool> SoftRetryCoreAsync(CancellationToken cancellationToken)
    {
        StopMetadata();
        ClearActiveBackendSource();
        return await PlayWithBufferAsync(cancellationToken);
    }

    /// <summary>
    /// Whether a "buffering" signal must be kept from listeners because playback has failed.
    /// Logged so a suppressed late event is visible when reading a log.
    /// </summary>
    private bool SuppressBufferingAfterFailure(bool isBuffering, string source)
    {
        if (!isBuffering || !_attempts.SuppressesBuffering)
        {
            return false;
        }

        LogService.Info(AttemptLog, $"Stale event ignored: {source} reported buffering after playback failed");
        return true;
    }
}
