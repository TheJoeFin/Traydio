using System;
using System.Threading;
using System.Threading.Tasks;

namespace Trdo.Services.Playback;

/// <summary>
/// Runs work on the thread pool one item at a time, in the order it was queued, without the
/// caller waiting for it.
/// <para>
/// <c>LibVlcPlaybackBackend</c> closes streams on one of these. LibVLC's stop blocks
/// until its network thread has exited, which took most of a second on a live stream, and the
/// caller is usually the UI thread: a pause, an engine switch, a failure. Running the closes in
/// order keeps two of them off the same player at once, and <see cref="Idle"/> lets the next
/// prepare wait for the last close without blocking anyone.
/// </para>
/// </summary>
public sealed class SerialWorkQueue
{
    private readonly object _lock = new();
    private readonly Action<Exception>? _onError;
    private Task _tail = Task.CompletedTask;

    /// <param name="onError">
    /// Told about an exception from a work item. The item is dropped and the queue carries on.
    /// </param>
    public SerialWorkQueue(Action<Exception>? onError = null)
    {
        _onError = onError;
    }

    /// <summary>Completes once everything queued so far has run. Never faults.</summary>
    public Task Idle
    {
        get
        {
            lock (_lock)
            {
                return _tail;
            }
        }
    }

    /// <summary>
    /// Queues <paramref name="work"/> behind everything already queued and returns at once,
    /// without running any of it on the caller's thread.
    /// </summary>
    /// <returns>A task that completes when this item has run. Never faults.</returns>
    public Task Enqueue(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);

        lock (_lock)
        {
            // Not ExecuteSynchronously: when the queue is idle that would run the work inline,
            // on the caller's thread, which is the one thing this class exists to avoid.
            _tail = _tail.ContinueWith(
                _ => Run(work),
                CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach,
                TaskScheduler.Default);
            return _tail;
        }
    }

    /// <summary>
    /// Blocks until the queued work has run or <paramref name="timeout"/> passes. Meant for
    /// shutdown, where there is nothing left to keep responsive.
    /// </summary>
    /// <returns>False if work was still running when the timeout passed.</returns>
    public bool WaitIdle(TimeSpan timeout) => Idle.Wait(timeout);

    private void Run(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            try
            {
                _onError?.Invoke(ex);
            }
            catch
            {
                // Reporting a failure must not stop the items queued behind it.
            }
        }
    }
}
