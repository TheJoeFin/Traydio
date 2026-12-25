using LibVLCSharp.Shared;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Trdo.Services.Playback;

/// <summary>
/// LibVLC-based playback fallback for streams Windows Media Foundation cannot play.
/// </summary>
public sealed partial class LibVlcPlaybackBackend : IPlaybackBackend
{
    private readonly LibVLC _libVlc;
    private readonly LibVlcLogCapture? _logCapture;
    private VlcMediaPlayer _mediaPlayer;
    private Media? _currentMedia;
    private bool _isBuffering;
    private string? _currentStreamUrl;
    private RendererItem? _renderer;
    private readonly object _eventChainLock = new();
    private Task _eventChain = Task.CompletedTask;
    private bool _isDisposed;

    // Streams close on this queue rather than on the caller's thread: see ClearSource.
    private readonly SerialWorkQueue _closeQueue = new(ex =>
        LogService.Warn("LibVlcPlaybackBackend", $"Closing the previous stream failed: {ex.Message}"));

    // Guards _currentMedia and _sourceGeneration together. The generation moves on every
    // ClearSource, so a prepare that waited for a close can tell whether anything cleared the
    // source while it waited.
    private readonly object _sourceLock = new();
    private long _sourceGeneration;

    // Set on the close queue's thread while CloseSource stops a stream. LibVLC detaches a
    // stream's own event callbacks before it stops it, and raises what the stop itself causes
    // (Stopped) synchronously on the thread that called it, so anything raised on this thread
    // meanwhile is about the stream being closed. When the close ran inside the pause, those
    // events were harmless; now it runs a moment later, and they would land in the middle of
    // the next attempt, cutting off its radio static or reporting it as stopped. Thread-static
    // rather than read under _sourceLock: the raw handlers run on LibVLC's threads and must not
    // take a lock that PrepareAsync holds across a libvlc call.
    [ThreadStatic]
    private static bool t_isClosingSource;

    public LibVlcPlaybackBackend(LibVLC libVlc, LibVlcLogCapture? logCapture = null)
    {
        _libVlc = libVlc;
        _logCapture = logCapture;
        _mediaPlayer = CreateMediaPlayer();
    }

    private VlcMediaPlayer CreateMediaPlayer()
    {
        VlcMediaPlayer player = new(_libVlc);

        player.Playing += OnPlayerPlaying;
        player.Paused += OnPlayerStopped;
        player.Stopped += OnPlayerStopped;
        player.EndReached += OnPlayerStopped;
        player.EndReached += OnPlayerEndReached;
        player.Buffering += OnPlayerBuffering;
        player.EncounteredError += OnPlayerEncounteredError;

        // A recycled player must keep casting where the one it replaces did.
        if (_renderer is not null && !player.SetRenderer(_renderer))
        {
            LogService.Warn("LibVlcPlaybackBackend", "Could not re-apply the cast renderer to a fresh media player");
        }

        return player;
    }

    private void DetachMediaPlayer(VlcMediaPlayer player)
    {
        player.Playing -= OnPlayerPlaying;
        player.Paused -= OnPlayerStopped;
        player.Stopped -= OnPlayerStopped;
        player.EndReached -= OnPlayerStopped;
        player.EndReached -= OnPlayerEndReached;
        player.Buffering -= OnPlayerBuffering;
        player.EncounteredError -= OnPlayerEncounteredError;
    }

    // The event tells us the new state, so it is carried across to the dispatch rather than
    // re-read from the player there: by the time a queued Playing is delivered the player may
    // already have failed, and reporting that back would flip the UI to the wrong state.
    private void OnPlayerPlaying(object? sender, EventArgs e)
    {
        if (RaisedByClose("Playing"))
        {
            return;
        }

        RaiseStateChanged(isPlaying: true);
    }

    private void OnPlayerStopped(object? sender, EventArgs e)
    {
        if (RaisedByClose("Stopped"))
        {
            return;
        }

        RaiseStateChanged(isPlaying: false);
    }

    /// <summary>
    /// True when the event comes from <see cref="CloseSource"/> stopping a stream we have
    /// already let go of (see <see cref="t_isClosingSource"/>), and should be dropped.
    /// </summary>
    private static bool RaisedByClose(string eventName)
    {
        if (!t_isClosingSource)
        {
            return false;
        }

        LogService.Info("LibVlcPlaybackBackend", $"Ignored {eventName} raised by closing the previous stream");
        return true;
    }

    // Kept separate from OnPlayerStopped: that one must keep mapping EndReached onto
    // PlaybackStateChanged(false) for radio (a dropped stream reads as "stopped"), while this
    // is the one genuinely new signal - "the item finished on its own" - that local music's
    // auto-advance needs and nothing else here provides.
    private void OnPlayerEndReached(object? sender, EventArgs e)
    {
        if (RaisedByClose("EndReached"))
        {
            return;
        }

        RaiseOffVlcThread(() => PlaybackEnded?.Invoke(this, EventArgs.Empty));
    }

    private void OnPlayerBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        if (RaisedByClose("Buffering"))
        {
            return;
        }

        // Cache genuinely dips below 100 under ordinary network jitter for a live stream even
        // while audio keeps playing smoothly from what is already buffered - LibVLC reports the
        // read-ahead fill level here, not whether anything audible is actually stalling. A cache
        // dip only means the stream is really buffering (and radio static should react to it) if
        // the player has actually left the Playing state; otherwise this fires many times a
        // second throughout ordinary playback and reads as near-continuous static.
        bool isBuffering = e.Cache < 100f && !_mediaPlayer.IsPlaying;

        // LibVLC reports the cache percentage on nearly every read tick, not just when it
        // actually changes - a jittery live stream can call this dozens of times a second even
        // though the derived isBuffering value never moves. Without this guard, every one of
        // those redundant ticks still spawns a dispatch and re-runs RadioStaticService's fade
        // logic, which is needless overhead on a hot path and a plausible source of its own
        // audio glitches. Only a genuine transition is worth telling anyone about.
        if (_isBuffering == isBuffering)
            return;

        _isBuffering = isBuffering;
        RaiseOffVlcThread(() => BufferingStateChanged?.Invoke(this, isBuffering));
    }

    private void OnPlayerEncounteredError(object? sender, EventArgs e)
    {
        // An error from the stream being closed would be handed to the next attempt as its own.
        if (RaisedByClose("EncounteredError"))
        {
            return;
        }

        // Read the reason here, while the capture still describes this attempt: the fallback
        // that follows re-prepares a backend and resets it. Everything that touches the media
        // player itself waits until the dispatch has left LibVLC's thread.
        string reason = DescribeLastError();

        Debug.WriteLine($"[LibVlcPlaybackBackend] EncounteredError: {reason}");
        _logCapture?.DumpTo("LibVLC playback error");

        RaiseOffVlcThread(() =>
        {
            LogService.Error("LibVlcPlaybackBackend",
                $"LibVLC failed on {LogService.Redact(_currentStreamUrl)}: {reason} (state={DescribeState()})");

            PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs(
                PlaybackBackendKind.LibVlc,
                reason,
                canRetryWithFallback: true));
        });
    }

    private void RaiseStateChanged(bool isPlaying)
    {
        bool isBuffering = _isBuffering;
        RendererItem? renderer = _renderer;
        Media? media = _currentMedia;
        RaiseOffVlcThread(() =>
        {
            PlaybackStateChanged?.Invoke(this, isPlaying);
            BufferingStateChanged?.Invoke(this, isBuffering);
            if (isPlaying && renderer is not null && media is not null &&
                ReferenceEquals(renderer, _renderer) && ReferenceEquals(media, _currentMedia) && _mediaPlayer.IsPlaying)
                RendererPlaybackStarted?.Invoke(this, renderer);
        });
    }

    /// <summary>
    /// Hands an event on from the thread pool rather than from the LibVLC thread that raised it.
    /// <para>
    /// LibVLC forbids calling back into libvlc from inside one of its event callbacks: the
    /// callback runs with the media player's lock held, so <c>Stop</c> or assigning
    /// <c>Media</c> waits on a lock only the caller could release, and the process deadlocks.
    /// Our subscribers do exactly that — a playback failure switches engines, which clears
    /// this player's source — so nothing LibVLC raises may reach them on LibVLC's own thread
    /// (see issue #109).
    /// </para>
    /// <para>
    /// Events are chained rather than each queued independently so they still arrive in the
    /// order LibVLC produced them; a Stopped overtaking the Playing before it would leave the
    /// UI showing the wrong state. Deferring them does open a window in which
    /// <see cref="Recycle"/> replaces the player, so the one that raised the event is captured
    /// here — this runs on the raising thread, before any recycle could have swapped it — and
    /// anything from a player we have since moved off is dropped rather than reported as the
    /// current one's state. LibVLCSharp's own <c>sender</c> is the event manager rather than
    /// the player, so it cannot be used for this.
    /// </para>
    /// </summary>
    private void RaiseOffVlcThread(Action raise)
    {
        VlcMediaPlayer origin = _mediaPlayer;

        lock (_eventChainLock)
        {
            if (_isDisposed)
            {
                return;
            }

            _eventChain = _eventChain.ContinueWith(
                _ =>
                {
                    try
                    {
                        if (_isDisposed || !ReferenceEquals(origin, _mediaPlayer))
                        {
                            return;
                        }

                        raise();
                    }
                    catch (Exception ex)
                    {
                        LogService.Error("LibVlcPlaybackBackend", "Error dispatching LibVLC event", ex);
                        Debug.WriteLine($"[LibVlcPlaybackBackend] Error dispatching LibVLC event: {ex}");
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// The reason LibVLC gave for the most recent failure, taken from its native log.
    /// Falls back to a generic string when the log had nothing (older LibVLC builds, or a
    /// failure raised before any line was written).
    /// </summary>
    public string DescribeLastError() =>
        _logCapture?.BuildFailureReason() ?? "LibVLC playback error (no detail in the LibVLC log)";

    /// <summary>
    /// Writes LibVLC's retained log lines and the player's state to the app log under the
    /// given context, so a failure that produced no error event still leaves an explanation.
    /// </summary>
    public void DumpDiagnostics(string context)
    {
        LogService.Warn("LibVlcPlaybackBackend", $"{context}: state={DescribeState()}");
        _logCapture?.DumpTo(context);
    }

    /// <summary>The player's current state, for logs and failure reports.</summary>
    public string DescribeState()
    {
        try
        {
            return $"{_mediaPlayer.State}, buffering={_isBuffering}";
        }
        catch (Exception ex)
        {
            return $"unavailable ({ex.GetType().Name})";
        }
    }

    /// <summary>
    /// Disposes the current media player and creates a fresh one on the same LibVLC
    /// instance. Used by the recovery ladder when re-preparing the media alone hasn't
    /// restored playback and the player's internal pipeline is suspect.
    /// </summary>
    public void Recycle()
    {
        Debug.WriteLine("[LibVlcPlaybackBackend] Recycling media player");

        VlcMediaPlayer old = _mediaPlayer;
        ClearSource();
        DetachMediaPlayer(old);

        _mediaPlayer = CreateMediaPlayer();

        // Behind its close on the queue: disposing a player while it is still stopping would
        // pull it out from under LibVLC.
        _closeQueue.Enqueue(() =>
        {
            try
            {
                old.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LibVlcPlaybackBackend] Error disposing recycled player: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Network cache duration passed to LibVLC at prepare time, mirroring the
    /// user's buffer setting. Values of zero or less use the LibVLC default.
    /// </summary>
    public int NetworkCachingMs { get; set; }

    /// <summary>LibVLC's own default when <see cref="NetworkCachingMs"/> is unset.</summary>
    public const int DefaultNetworkCachingMs = 3000;

    /// <summary>
    /// The network cache value that would actually be handed to LibVLC, after the default
    /// substitution. Logging <see cref="NetworkCachingMs"/> directly is misleading, because
    /// a value of zero silently becomes <see cref="DefaultNetworkCachingMs"/>.
    /// </summary>
    public int EffectiveNetworkCachingMs =>
        NetworkCachingMs > 0 ? NetworkCachingMs : DefaultNetworkCachingMs;

    /// <summary>
    /// Sends the audio to a renderer LibVLC discovered on the network instead of the local
    /// output, or back to the local output when null. LibVLC applies it to the next input it
    /// opens, so callers with something already playing re-prepare afterwards rather than
    /// expecting a live switch. The caller keeps ownership of the item; LibVLC holds its own
    /// reference for as long as the player uses it.
    /// </summary>
    public bool SetRenderer(RendererItem? renderer)
    {
        bool applied = _mediaPlayer.SetRenderer(renderer);

        if (applied)
        {
            _renderer = renderer;
            LogService.Info("LibVlcPlaybackBackend", renderer is null
                ? "Renderer cleared; audio goes to the local output"
                : $"Renderer set to '{renderer.Name}' ({renderer.Type})");
        }
        else
        {
            LogService.Warn("LibVlcPlaybackBackend", "LibVLC refused to set the renderer");
        }

        return applied;
    }

    /// <summary>True while audio is routed to a network renderer rather than the local output.</summary>
    public bool IsCasting => _renderer is not null;

    public PlaybackBackendKind Kind => PlaybackBackendKind.LibVlc;

    public Windows.Media.Playback.MediaPlaybackItem? CurrentPlaybackItem => null;

    public VlcMediaPlayer VlcMediaPlayer => _mediaPlayer;

    /// <summary>
    /// True while a stream is loaded. It turns false as soon as <see cref="ClearSource"/> is
    /// called, while the player itself can hold the old stream for the second or so it takes to
    /// close, so ask this rather than the player's own <c>Media</c>.
    /// </summary>
    public bool HasSource
    {
        get
        {
            lock (_sourceLock)
            {
                return _currentMedia is not null;
            }
        }
    }

    // A stream still closing in the background isn't ours any more. Reporting it as playing
    // would look like playback had survived the clear.
    public bool IsPlaying => HasSource && _mediaPlayer.IsPlaying;

    public bool IsBuffering => _isBuffering;

    public double BufferingProgress => _isBuffering ? 0.5 : 1.0;

    // Both read through LibVLC's input lock, which a close holds for as long as it runs, so
    // they aren't asked while there is no stream of ours to describe.
    public TimeSpan Position => HasSource ? TimeSpan.FromMilliseconds(_mediaPlayer.Time) : TimeSpan.Zero;

    public TimeSpan? Duration =>
        HasSource && _mediaPlayer.Length > 0 ? TimeSpan.FromMilliseconds(_mediaPlayer.Length) : null;

    public event EventHandler<bool>? PlaybackStateChanged;
    public event EventHandler<RendererItem>? RendererPlaybackStarted;
    public event EventHandler<bool>? BufferingStateChanged;
    public event EventHandler<PlaybackFailureEventArgs>? PlaybackFailed;
    public event EventHandler? PlaybackEnded;

    public IReadOnlyList<MediaTimeRange> GetBufferedRanges() => [];

    // volume is a fraction where 1.0 == 100%; LibVLC accepts 0-200 (200% = amplified).
    public void SetVolume(double volume) => _mediaPlayer.Volume = (int)Math.Clamp(volume * 100, 0, 200);

    /// <exception cref="OperationCanceledException">
    /// The source was cleared again (a pause, a newer prepare, an engine switch) while this
    /// prepare waited for the previous stream to close, or the token was cancelled. Whatever
    /// cleared it owns the player now.
    /// </exception>
    public async Task<PlaybackPrepareResult> PrepareAsync(string streamUrl, CancellationToken cancellationToken = default)
    {
        ClearSource();

        long generation;
        lock (_sourceLock)
        {
            generation = _sourceGeneration;
        }

        // The previous stream may still be closing (see ClearSource), and LibVLC can't open
        // another on this player until it has. Awaiting it keeps the caller, usually the UI
        // thread, free in the meantime.
        Task closing = _closeQueue.Idle;
        if (!closing.IsCompleted)
        {
            Stopwatch waited = Stopwatch.StartNew();
            await closing;
            LogService.Info("LibVlcPlaybackBackend",
                $"Waited {waited.ElapsedMilliseconds}ms for the previous stream to close");
        }

        try
        {
            lock (_sourceLock)
            {
                if (generation != _sourceGeneration || cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        "The LibVLC source was cleared again while this prepare waited for the previous stream to close.",
                        cancellationToken);
                }

                // Start each attempt from a clean log so a failure is explained by this attempt
                // rather than by whatever the previous station left behind. After the wait, so
                // the old stream's closing lines aren't counted against this one.
                _logCapture?.Reset();
                _currentStreamUrl = streamUrl;

                _currentMedia = new Media(_libVlc, streamUrl, FromType.FromLocation);
                _currentMedia.AddOption($":network-caching={EffectiveNetworkCachingMs}");

                // Shoutcast/Icecast servers drop long-lived connections routinely. Without
                // reconnect, LibVLC treats the drop as end-of-stream and stops instead of
                // resuming, which the watchdog then has to recover from.
                _currentMedia.AddOption(":http-reconnect");

                // Quick: the close above has finished, so the player has nothing to stop.
                _mediaPlayer.Media = _currentMedia;
            }
        }
        catch (OperationCanceledException)
        {
            LogService.Info("LibVlcPlaybackBackend",
                $"Prepare for {LogService.Redact(streamUrl)} superseded while the previous stream closed; standing down");
            throw;
        }
        catch (Exception ex)
        {
            string error = $"LibVLC could not open the stream: {ex.Message}";
            LogService.Error("LibVlcPlaybackBackend", $"Prepare failed for {LogService.Redact(streamUrl)}", ex);
            return PlaybackPrepareResult.Failed(PlaybackBackendKind.LibVlc, error);
        }

        LogService.Info("LibVlcPlaybackBackend",
            $"Prepared {LogService.Redact(streamUrl)} (networkCaching={EffectiveNetworkCachingMs}ms)");
        Debug.WriteLine($"[LibVlcPlaybackBackend] Prepared source for {streamUrl}");
        return PlaybackPrepareResult.Succeeded(PlaybackBackendKind.LibVlc);
    }

    public void Play()
    {
        // Play returns false when LibVLC rejects the media outright. That is the one
        // synchronous failure signal it offers, and it used to be discarded.
        if (!_mediaPlayer.Play())
        {
            string reason = DescribeLastError();
            LogService.Error("LibVlcPlaybackBackend",
                $"LibVLC refused to start {LogService.Redact(_currentStreamUrl)}: {reason}");
            _logCapture?.DumpTo("LibVLC refused to start playback");

            PlaybackFailed?.Invoke(this, new PlaybackFailureEventArgs(
                PlaybackBackendKind.LibVlc,
                reason,
                canRetryWithFallback: true));
        }
    }

    public void Pause()
    {
        // Nothing of ours to pause. Pausing a player whose old stream is still closing would
        // wait on that close, on the caller's thread.
        if (!HasSource)
        {
            return;
        }

        _mediaPlayer.Pause();
    }

    public void Seek(TimeSpan position)
    {
        // Same reason as Pause: nothing to seek, and the old stream's close would block it.
        if (!HasSource)
        {
            return;
        }

        _mediaPlayer.Time = (long)position.TotalMilliseconds;
    }

    /// <summary>
    /// Drops the current stream and returns at once; the stream itself closes in the
    /// background.
    /// <para>
    /// LibVLC's stop (and replacing a player's media, which stops it too) blocks until the
    /// player's network thread has exited: 0.8–1s per pause on a live stream. The pause path,
    /// engine switches and failure handling call this from the UI thread, so the whole window
    /// froze for that second every time. The close is queued instead, and
    /// <see cref="PrepareAsync"/> waits for it, without blocking its caller, before opening the
    /// next stream on the same player.
    /// </para>
    /// </summary>
    public void ClearSource()
    {
        Media? media;
        lock (_sourceLock)
        {
            _sourceGeneration++;
            media = _currentMedia;
            _currentMedia = null;
            _isBuffering = false;
        }

        if (media is null)
        {
            return;
        }

        Media closing = media;
        VlcMediaPlayer player = _mediaPlayer;
        _closeQueue.Enqueue(() => CloseSource(player, closing));
    }

    /// <summary>
    /// The blocking half of <see cref="ClearSource"/>, run on the close queue. The same steps
    /// that used to run on the caller's thread, so LibVLC raises the same events as before.
    /// </summary>
    private static void CloseSource(VlcMediaPlayer player, Media media)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        t_isClosingSource = true;
        try
        {
            if (player.IsPlaying)
            {
                player.Stop();
            }

            player.Media = null;
        }
        finally
        {
            t_isClosingSource = false;

            // Even if the stop threw: the media is ours and nothing else will release it.
            media.Dispose();
        }

        LogService.Info("LibVlcPlaybackBackend",
            $"Closed the previous stream in {stopwatch.ElapsedMilliseconds}ms (off the UI thread)");
    }

    public void Dispose()
    {
        lock (_eventChainLock)
        {
            _isDisposed = true;
        }

        VlcMediaPlayer player = _mediaPlayer;
        ClearSource();
        DetachMediaPlayer(player);
        _closeQueue.Enqueue(player.Dispose);

        // Shutting down, so there is nothing left to keep responsive: let the close finish
        // rather than exit with LibVLC mid-stop. Bounded, so a stuck stream can't hold up the exit.
        if (!_closeQueue.WaitIdle(TimeSpan.FromSeconds(3)))
        {
            LogService.Warn("LibVlcPlaybackBackend", "The last stream was still closing at shutdown");
        }
    }
}
