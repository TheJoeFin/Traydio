using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Trdo.Models;
using Trdo.Services.Playback;

namespace Trdo.Services;

/// <summary>
/// Casting to a Sonos player. Unlike a Chromecast, which LibVLC feeds from this PC, a Sonos
/// player is handed the stream's address and fetches it itself: this PC sends UPnP commands
/// (play, pause, stop, seek, volume) and polls the player for what it is doing, but no audio
/// passes through here. Local music is the one exception - the player cannot read a file on
/// this PC, so <see cref="LocalMediaHttpServer"/> serves it over HTTP for the duration.
/// <para>
/// While a Sonos target is set, radio and local music go to the speaker and every playback
/// state the app shows (<see cref="IsPlaying"/>, <see cref="IsBuffering"/>,
/// <see cref="Position"/>) reflects the speaker's report rather than a local engine. White
/// noise is generated locally and is not affected, matching the LibVLC cast path.
/// </para>
/// </summary>
public sealed partial class RadioPlayerService
{
    private enum SonosPlaybackState
    {
        Idle,
        Starting,
        Playing,
        Paused,
    }

    private const string SonosComponent = "RadioPlayerService.Sonos";
    private static readonly TimeSpan SonosStartTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SonosStoppedGrace = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan SonosPollWhileStarting = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan SonosPollWhilePlaying = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SonosPollWhileIdle = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan SonosVolumeEchoGuard = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SonosStopOnExitTimeout = TimeSpan.FromMilliseconds(1500);

    private SonosDevice? _sonosDevice;
    private SonosController? _sonosController;
    private LocalMediaHttpServer? _localMediaServer;

    // What this PC is serving to a DLNA renderer for the current play, when its station is relayed
    // or transcoded rather than fetched by the renderer itself. At most one is set.
    private StreamRelayServer? _streamRelay;
    private LibVlcTranscodeRelay? _transcodeRelay;
    private CancellationTokenSource? _sonosPollCts;
    private SonosPlaybackState _sonosState;

    // Bumped by every play, pause and target change so async work started for an earlier
    // request (a start still confirming, a stop still sending) recognises it is stale.
    private int _sonosSession;

    // The address last handed to a DLNA renderer and when it began playing, so a renderer that drops
    // the stream on its own timer can be reconnected (see TryRestartDlnaStreamAsync). A run shorter
    // than the minimum counts as a real failure rather than a timer.
    private string? _dlnaStreamUrl;
    private DateTime _dlnaStreamStartedUtc;
    private static readonly TimeSpan DlnaMinHealthyRun = TimeSpan.FromSeconds(20);

    // Bumped by every target change that gets past the no-op checks, so an older change can
    // tell a newer one replaced it (unlike _sonosSession, which a play or pause also bumps).
    private int _sonosTargetChange;

    // The transport URI the speaker currently holds, so resuming a paused local track can
    // send Play alone instead of re-setting the URI, which would restart it from the top.
    private string? _sonosCurrentUri;
    private bool _sonosUserStopped;

    private int _sonosSpeakerVolume;
    private bool _isSonosSpeakerMuted;
    private DateTime _sonosVolumeTouchedUtc = DateTime.MinValue;
    private readonly Lock _sonosVolumeLock = new();
    private bool _sonosVolumeDirty;
    private bool _sonosMuteDirty;
    private bool _sonosVolumeSendRunning;

    private TimeSpan _sonosPosition;
    private DateTime _sonosPositionSampledUtc;
    private TimeSpan? _sonosDuration;
    private string? _sonosStreamContent;

    /// <summary>
    /// Raised on the UI thread when the speaker's own volume or mute state changes, whether
    /// from the slider here or from the Sonos app or the buttons on the player.
    /// </summary>
    public event EventHandler? SonosSpeakerVolumeChanged;

    public bool IsCastingToSonos => _sonosDevice is not null;

    public SonosDevice? SonosTarget => _sonosDevice;

    /// <summary>
    /// Whether the active source is the speaker's to play. White noise stays local even
    /// while a Sonos target is set.
    /// </summary>
    private bool UsesSonosForActiveSource => _sonosDevice is not null && _activeSourceKind != AudioSourceKind.WhiteNoise;

    /// <summary>
    /// The speaker's own volume, 0–100, separate from the app's stream volume (which does
    /// not reach a speaker that fetches the stream itself). Setting it sends the change to
    /// the player; rapid changes while dragging are coalesced into one request at a time.
    /// </summary>
    public int SonosSpeakerVolume
    {
        get => _sonosSpeakerVolume;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (clamped == _sonosSpeakerVolume)
            {
                return;
            }

            _sonosSpeakerVolume = clamped;
            _sonosVolumeTouchedUtc = DateTime.UtcNow;
            SonosSpeakerVolumeChanged?.Invoke(this, EventArgs.Empty);
            QueueSonosVolumeSend(volume: true, mute: false);
        }
    }

    public bool IsSonosSpeakerMuted
    {
        get => _isSonosSpeakerMuted;
        set
        {
            if (value == _isSonosSpeakerMuted)
            {
                return;
            }

            _isSonosSpeakerMuted = value;
            _sonosVolumeTouchedUtc = DateTime.UtcNow;
            SonosSpeakerVolumeChanged?.Invoke(this, EventArgs.Empty);
            QueueSonosVolumeSend(volume: false, mute: true);
        }
    }

    /// <summary>
    /// Sends playback to <paramref name="device"/>, or back to this PC when null. If
    /// something is playing it carries on at the new output; otherwise the change applies to
    /// the next play. Replaces a LibVLC cast target if one is set.
    /// </summary>
    public Task SetSonosTargetAsync(SonosDevice? device, CancellationToken cancellationToken = default, CastAttempt? attempt = null)
    {
        if (_uiQueue is null || _uiQueue.HasThreadAccess)
        {
            return SetSonosTargetInternalAsync(device, cancellationToken, resumePlayback: true, attempt);
        }

        TaskCompletionSource<bool> tcs = new();
        if (!_uiQueue.TryEnqueue(async () =>
        {
            try
            {
                await SetSonosTargetInternalAsync(device, cancellationToken, resumePlayback: true, attempt);
                tcs.SetResult(true);
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }))
            tcs.SetException(new InvalidOperationException("The playback dispatcher is unavailable."));
        return tcs.Task;
    }

    private async Task SetSonosTargetInternalAsync(SonosDevice? device, CancellationToken cancellationToken, bool resumePlayback, CastAttempt? attempt = null)
    {
        if (device is null && _sonosDevice is null)
        {
            return;
        }

        if (_sonosDevice is { } current && device is not null && device.SameTargetAs(current) &&
            device.Address.Equals(current.Address) && device.Port == current.Port)
        {
            _pendingCastAttempt = attempt;
            if (UsesSonosForActiveSource && IsPlaying)
                ConfirmCastPlayback(attempt);
            return;
        }

        // Lets a switch notice a newer one took over while it was awaiting the old speaker.
        int change = Interlocked.Increment(ref _sonosTargetChange);

        // Decided before anything is torn down: IsPlaying reads whichever output is live now.
        bool resume = resumePlayback &&
                      IsPlaybackWanted &&
                      _activeSourceKind != AudioSourceKind.WhiteNoise &&
                      !string.IsNullOrWhiteSpace(_streamUrl);

        LogService.Info(SonosComponent, device is null
            ? $"Stopping cast to Sonos '{_sonosDevice?.Name}'; audio returns to this PC (resume={resume})"
            : $"Casting to Sonos '{device.Name}' ({device.Kind}) at {device.Address}:{device.Port} (resume={resume})");

        try
        {
            if (_sonosDevice is not null)
            {
                for (int stops = 0; ; stops++)
                {
                    Task stop = StopSonosSessionAsync(stopSpeaker: true, cancellationToken);
                    int session = Volatile.Read(ref _sonosSession);
                    await stop;
                    if (_isDisposed)
                        return;

                    // A newer target change owns the outcome now. Returning quietly would read as
                    // success to the caller while the speaker never switched, so say it did not.
                    if (change != Volatile.Read(ref _sonosTargetChange))
                    {
                        if (_sonosDevice is not null && _sonosPollCts is null)
                            StartSonosPolling();
                        throw new InvalidOperationException(LocalizationService.GetString(
                            "Sonos_SwitchSuperseded", "Another device was chosen before this one finished connecting."));
                    }

                    // A play or pause during the stop request is not a reason to abandon the
                    // switch: the target is still wanted. Stop again so the play it started on the
                    // old speaker is cancelled and silenced; bounded so a busy caller cannot hold it.
                    if (session == Volatile.Read(ref _sonosSession) || stops >= 2)
                        break;
                }
            }
            else if (resume)
            {
                // Leaving local output for the speaker: stop the local engine first so the
                // stream is not fetched twice, and drop its source so coming back later starts
                // clean rather than resuming a stale connection or a file mid-way.
                Pause();
            }

            if (device is not null && _castRenderer is not null)
            {
                // A Chromecast and a Sonos cannot both be the target. Nothing is playing at
                // this point, so the renderer can be dropped without resuming locally.
                await SetCastTargetInternalAsync(null, null, cancellationToken, resumePlayback: false);
            }

            if (device is not null)
            {
                ClearActiveBackendSource();
                _wasExternalPause = false;
            }

            _sonosDevice = device;
            _pendingCastAttempt = attempt;
            _sonosCurrentUri = null;
            _sonosStreamContent = null;
            _sonosDuration = null;
            _sonosPosition = TimeSpan.Zero;

            if (device is null)
            {
                StopSonosPolling();
                _sonosController?.Dispose();
                _sonosController = null;
                _localMediaServer?.Dispose();
                _localMediaServer = null;
            }
            else
            {
                _sonosController ??= new SonosController();
                StartSonosPolling();
            }
        }
        finally
        {
            TryEnqueueOnUi(() =>
            {
                CastTargetChanged?.Invoke(this, EventArgs.Empty);
                SonosSpeakerVolumeChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        if (resume)
        {
            Play();
        }
    }

    /// <summary>
    /// Takes over a speaker that is already playing this app's stream - one left running when
    /// the app last exited or crashed. Nothing is sent to the speaker: the target, transport
    /// state and current URI are set to match what it reports, and polling resumes. Must be
    /// called on the UI thread, after the matching station is selected. Returns false (and
    /// changes nothing) if the user has since started something themselves.
    /// </summary>
    public bool AdoptRunningSonos(SonosDevice device, string transportUri)
    {
        if (_isDisposed || _sonosDevice is not null || IsCasting || IsPlaying || IsBuffering ||
            _activeSourceKind != AudioSourceKind.Radio || string.IsNullOrWhiteSpace(_streamUrl))
        {
            return false;
        }

        LogService.Info(SonosComponent, $"Adopting Sonos '{device.Name}' already playing {LogService.Redact(transportUri)}");

        Interlocked.Increment(ref _sonosTargetChange);
        Interlocked.Increment(ref _sonosSession);
        _sonosController ??= new SonosController();
        _sonosDevice = device;
        _pendingCastAttempt = null;
        _sonosCurrentUri = transportUri;
        _sonosStreamContent = null;
        _sonosDuration = null;
        _sonosPosition = TimeSpan.Zero;
        _sonosPositionSampledUtc = DateTime.UtcNow;
        _sonosUserStopped = false;
        _hasPlayedOnce = true;
        SetSonosState(SonosPlaybackState.Playing);
        StartSonosPolling();

        TryEnqueueOnUi(() =>
        {
            CastTargetChanged?.Invoke(this, EventArgs.Empty);
            SonosSpeakerVolumeChanged?.Invoke(this, EventArgs.Empty);
        });
        return true;
    }

    /// <summary>Starts the active source on the speaker. Called from <see cref="Play"/> under a fresh play-attempt token.</summary>
    private async Task PlayOnSonosAsync(CancellationToken cancellationToken)
    {
        int session = Interlocked.Increment(ref _sonosSession);
        SonosDevice? device = _sonosDevice;
        CastAttempt? attempt = _pendingCastAttempt;
        SonosController? controller = _sonosController;
        string? streamUrl = _streamUrl;
        AudioSourceKind kind = _activeSourceKind;

        if (device is null || controller is null || string.IsNullOrWhiteSpace(streamUrl))
        {
            return;
        }

        _sonosUserStopped = false;
        bool resumingPaused = _sonosState == SonosPlaybackState.Paused;
        SetSonosState(SonosPlaybackState.Starting);

        try
        {
            string sourceUrl = streamUrl;
            string title = _currentStationName ?? "Traydio";
            string? albumArt = _currentStationFaviconUrl;

            if (kind == AudioSourceKind.Files)
            {
                string path = new Uri(streamUrl).LocalPath;
                _localMediaServer ??= new LocalMediaHttpServer();
                sourceUrl = _localMediaServer.Register(path, device.Address);
                title = Path.GetFileNameWithoutExtension(path);
                albumArt = null; // a favicon is a local path for these; nothing the speaker can fetch
                await StartOnSpeakerAsync(device, controller, sourceUrl, title, albumArt, kind, resumingPaused, SonosStartTimeout, cancellationToken);
            }
            else if (device.IsDlna)
            {
                // A DLNA renderer may not cope with the station as it is, so how it is delivered
                // (directly, relayed through this PC, or transcoded) is chosen per device.
                await StartDlnaRadioAsync(device, controller, streamUrl, title, albumArt, cancellationToken);
            }
            else
            {
                await StartOnSpeakerAsync(device, controller, sourceUrl, title, albumArt, kind, resumingPaused, SonosStartTimeout, cancellationToken);
            }

            if (session != Volatile.Read(ref _sonosSession))
            {
                return; // superseded by a pause or another play while confirming
            }

            _hasPlayedOnce = true;
            _sonosPosition = TimeSpan.Zero;
            _sonosPositionSampledUtc = DateTime.UtcNow;
            SetSonosState(SonosPlaybackState.Playing);
            LogService.Info(SonosComponent, $"Speaker '{device.Name}' is playing {LogService.Redact(streamUrl)}");

            TryEnqueueOnUi(() =>
            {
                if (session == Volatile.Read(ref _sonosSession) && device.SameTargetAs(_sonosDevice))
                    ConfirmCastPlayback(attempt);
                if (_activeSourceKind == AudioSourceKind.Files)
                {
                    // The once-per-track tag read works from the file, not the engine.
                    StartMetadataForActiveBackend();
                }

                ScheduleSystemMediaTransportControlsUpdate();
            });
        }
        catch (OperationCanceledException)
        {
            // A pause or a newer play cancelled this attempt; whoever did so set the state.
        }
        catch (Exception ex)
        {
            if (session != Volatile.Read(ref _sonosSession))
            {
                return;
            }

            LogService.Error(SonosComponent, $"Playing on Sonos '{device.Name}' failed", ex);
            Debug.WriteLine($"[RadioPlayerService] Sonos play failed: {ex}");
            DisposeStreamRelay(inBackground: true);
            SetSonosState(SonosPlaybackState.Idle);

            string detail = ex is SonosActionException { ErrorCode: null } plain
                ? plain.Message
                : string.Format(
                    LocalizationService.GetString("Sonos_ReportedDetail", "{0} reported: {1}"),
                    device.Name,
                    ex.Message);
            ReportPlaybackFailure(detail);
        }
    }

    /// <summary>
    /// Hands the speaker an address, plays it, and waits until it reports PLAYING. Throws when it
    /// refuses the address, stops, or does not start within <paramref name="startTimeout"/>.
    /// </summary>
    private async Task StartOnSpeakerAsync(
        SonosDevice device,
        SonosController controller,
        string sourceUrl,
        string title,
        string? albumArt,
        AudioSourceKind kind,
        bool resumingPaused,
        TimeSpan startTimeout,
        CancellationToken cancellationToken,
        Func<bool>? hasPlaybackEvidence = null)
    {
        bool isDlna = device.IsDlna;
        IReadOnlyList<string> candidates = isDlna
            ? DlnaPolicy.TransportUriCandidates(sourceUrl)
            : SonosPolicy.TransportUriCandidates(sourceUrl, kind);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("There is no address to send to the speaker.");
        }

        bool needsUri = !(resumingPaused && string.Equals(_sonosCurrentUri, candidates[0], StringComparison.Ordinal));
        if (needsUri)
        {
            SonosActionException? rejected = null;
            foreach (string uri in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string didl = isDlna
                    ? DlnaPolicy.BuildDidlLite(title, albumArt, kind, uri)
                    : SonosPolicy.BuildDidlLite(title, albumArt, kind, uri);

                // Some DLNA renderers refuse metadata they cannot parse yet play the bare
                // address, so a rejection is retried once without it.
                string[] metadataForms = isDlna ? [didl, string.Empty] : [didl];
                foreach (string metadata in metadataForms)
                {
                    try
                    {
                        await controller.SetTransportUriAsync(device, uri, metadata, cancellationToken);
                        _sonosCurrentUri = uri;
                        rejected = null;
                        LogService.Info(SonosComponent, $"Speaker '{device.Name}' accepted {LogService.Redact(uri)}" +
                            (metadata.Length == 0 ? " without metadata" : string.Empty));
                        break;
                    }
                    catch (SonosActionException ex) when (isDlna
                        ? DlnaPolicy.IsRetryableWithoutMetadata(ex.ErrorCode)
                        : ex.ErrorCode is 714 or 716 or 402)
                    {
                        // Wrong container for this address; the next form may suit it.
                        LogService.Warn(SonosComponent, $"Speaker rejected {LogService.Redact(uri)} (UPnP {ex.ErrorCode}); trying the next form");
                        rejected = ex;
                    }
                }

                if (rejected is null)
                {
                    break;
                }
            }

            if (rejected is not null)
            {
                throw rejected;
            }
        }

        await controller.PlayAsync(device, cancellationToken);

        // Play returns before the player has fetched anything. Watch the transport until
        // it reports PLAYING, or give up when it settles on STOPPED (a stream it cannot
        // decode) or never gets there at all.
        DateTime started = DateTime.UtcNow;
        bool confirmed = false;
        SonosTransportState? lastState = null;
        TimeSpan lastPosition = TimeSpan.Zero;
        while (DateTime.UtcNow - started < startTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(SonosPollWhileStarting, cancellationToken);

            SonosTransportState transport = await controller.GetTransportStateAsync(device, cancellationToken);
            if (transport != lastState)
            {
                lastState = transport;
                LogService.Info(SonosComponent, $"'{device.Name}' reports transport state {transport} while starting");
            }

            if (transport == SonosTransportState.Playing)
            {
                confirmed = true;
                break;
            }

            // Many DLNA renderers never say PLAYING for a live stream; they sit in TRANSITIONING, or
            // report something unexpected, while the audio plays. So the renderer counts as playing
            // when there is other proof: it is pulling audio from this PC, or its position is moving.
            if (isDlna && transport is not (SonosTransportState.Stopped or SonosTransportState.NoMediaPresent))
            {
                if (hasPlaybackEvidence?.Invoke() == true)
                {
                    LogService.Info(SonosComponent, $"'{device.Name}' is consuming the stream (state {transport}); treating it as playing");
                    confirmed = true;
                    break;
                }

                try
                {
                    SonosPositionInfo info = await controller.GetPositionInfoAsync(device, cancellationToken);
                    if (info.Position >= TimeSpan.FromSeconds(2) && info.Position > lastPosition)
                    {
                        LogService.Info(SonosComponent, $"'{device.Name}' position is advancing (state {transport}); treating it as playing");
                        confirmed = true;
                        break;
                    }

                    lastPosition = info.Position;
                }
                catch (SonosActionException)
                {
                    // Position is optional; the other signals still apply.
                }
            }

            if (transport is SonosTransportState.Stopped or SonosTransportState.NoMediaPresent &&
                DateTime.UtcNow - started > SonosStoppedGrace)
            {
                throw new SonosActionException("Play", null,
                    string.Format(
                        LocalizationService.GetString("Sonos_StoppedUnexpectedly", "{0} stopped playing the stream."),
                        device.Name));
            }
        }

        if (!confirmed)
        {
            LogService.Warn(SonosComponent, $"'{device.Name}' never reported PLAYING; last state {lastState?.ToString() ?? "none"}, position {lastPosition}");
            throw new SonosActionException("Play", null,
                string.Format(
                    LocalizationService.GetString("Sonos_StartTimeout", "{0} did not start playing in time."),
                    device.Name));
        }
    }

    /// <summary>
    /// Starts a radio station on a DLNA renderer, trying the delivery modes in the order
    /// <see cref="DlnaStreamModePolicy"/> plans. In Auto, a mode that fails moves on to the next and the
    /// one that works is remembered for this device; an explicit choice is the only one tried. Throws
    /// the last failure when nothing worked.
    /// </summary>
    private async Task StartDlnaRadioAsync(
        SonosDevice device,
        SonosController controller,
        string streamUrl,
        string title,
        string? albumArt,
        CancellationToken cancellationToken)
    {
        DlnaStreamMode chosen = SettingsService.GetDlnaStreamMode(device.Uuid);
        IReadOnlyList<DlnaStreamMode> plan = DlnaStreamModePolicy.Plan(
            chosen,
            SettingsService.GetLearnedDlnaMode(device.Uuid),
            SonosPolicy.LooksLikeHlsPlaylist(streamUrl),
            LibVlcTranscodeRelay.IsAvailable);

        // What the renderer says it can play. A renderer that only lists MP3 will accept a relayed AAC
        // stream's address and then sit in TRANSITIONING silently, so Relay refuses a format it can't play.
        HashSet<string> sinkTypes = [];
        try
        {
            using CancellationTokenSource sinkTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sinkTimeout.CancelAfter(TimeSpan.FromSeconds(4));
            sinkTypes = DlnaPolicy.ParseSinkMimeTypes(await controller.GetSinkProtocolInfoAsync(device, sinkTimeout.Token));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogService.Info(SonosComponent, $"Could not read the formats '{device.Name}' accepts: {ex.Message}");
        }

        if (sinkTypes.Count > 0)
        {
            LogService.Info(SonosComponent, $"'{device.Name}' accepts: {string.Join(", ", sinkTypes)}");
        }

        for (int i = 0; i < plan.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DlnaStreamMode mode = plan[i];
            bool hasFallback = DlnaStreamModePolicy.ShouldTryNext(i, plan.Count);

            try
            {
                DisposeStreamRelay(inBackground: true);
                string url = streamUrl;
                StreamRelayServer? relay = null;
                if (mode == DlnaStreamMode.Relay)
                {
                    relay = new StreamRelayServer(streamUrl, PublishSonosStreamContent);
                    _streamRelay = relay;
                    url = await relay.StartAsync(device.Address, cancellationToken);
                    if (!DlnaPolicy.SupportsMime(sinkTypes, relay.ContentType))
                    {
                        throw new InvalidOperationException(
                            $"{device.Name} does not play {relay.ContentType}; the station needs converting to MP3.");
                    }
                }
                else if (mode == DlnaStreamMode.Transcode)
                {
                    LibVlcTranscodeRelay transcode = await LibVlcTranscodeRelay.StartAsync(
                        streamUrl, device.Address, PublishSonosStreamContent, cancellationToken);
                    _transcodeRelay = transcode;

                    // Serve the converted stream through the relay rather than straight from LibVLC: the
                    // renderer may sit in TRANSITIONING while it plays, and the relay's byte count is what
                    // proves it is pulling audio. LibVLC listens on every interface, so loopback works.
                    Uri local = new(transcode.Url);
                    relay = new StreamRelayServer(
                        new UriBuilder(local) { Host = "127.0.0.1" }.Uri.AbsoluteUri, null);
                    _streamRelay = relay;
                    url = await relay.StartAsync(device.Address, cancellationToken);
                }

                await StartOnSpeakerAsync(
                    device, controller, url, title, albumArt, AudioSourceKind.Radio,
                    resumingPaused: false, DlnaStreamModePolicy.StartTimeout(isLastAttempt: !hasFallback), cancellationToken,
                    hasPlaybackEvidence: relay is null ? null : () => relay.BytesServed >= DlnaStreamModePolicy.RelayEvidenceBytes);

                if (chosen == DlnaStreamMode.Auto)
                {
                    SettingsService.SetLearnedDlnaMode(device.Uuid, mode);
                }

                _dlnaStreamUrl = url;
                _dlnaStreamStartedUtc = DateTime.UtcNow;
                LogService.Info(SonosComponent, $"DLNA renderer '{device.Name}' is playing via {mode}");
                return;
            }
            catch (OperationCanceledException)
            {
                DisposeStreamRelay(inBackground: true);
                throw;
            }
            catch (Exception ex)
            {
                DisposeStreamRelay(inBackground: true);
                if (!hasFallback)
                {
                    throw;
                }

                LogService.Warn(SonosComponent, $"DLNA renderer '{device.Name}' failed via {mode} ({ex.Message}); trying the next mode");
                try
                {
                    using CancellationTokenSource quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    quiet.CancelAfter(TimeSpan.FromSeconds(3));
                    await controller.StopAsync(device, quiet.Token);
                }
                catch (Exception)
                {
                    // It may already be stopped; the next attempt sets a new address regardless.
                }
            }
        }
    }

    /// <summary>
    /// Stops whatever this PC is serving to a DLNA renderer for the current play. The transcoder is
    /// stopped off the calling thread because LibVLC can block briefly doing so.
    /// </summary>
    private void DisposeStreamRelay(bool inBackground)
    {
        StreamRelayServer? relay = _streamRelay;
        LibVlcTranscodeRelay? transcode = _transcodeRelay;
        _streamRelay = null;
        _transcodeRelay = null;

        relay?.Dispose();
        if (transcode is null)
        {
            return;
        }

        if (inBackground)
        {
            _ = Task.Run(transcode.Dispose);
        }
        else
        {
            transcode.Dispose();
        }
    }

    /// <summary>Pauses (a local track) or stops (a live stream) the speaker. Called from <see cref="Pause"/>.</summary>
    private void PauseOnSonos()
    {
        SonosDevice? device = _sonosDevice;
        SonosController? controller = _sonosController;
        if (device is null || controller is null)
        {
            return;
        }

        int session = Interlocked.Increment(ref _sonosSession);
        _sonosUserStopped = true;
        CancelPendingPlayAttempt();

        TryEnqueueOnUi(() => PlaybackPausedByUser?.Invoke(this, EventArgs.Empty));
        _watchdog.NotifyUserIntentionToPause();
        SetManualBuffering(false);

        bool isLocalTrack = _activeSourceKind == AudioSourceKind.Files;
        SetSonosState(isLocalTrack ? SonosPlaybackState.Paused : SonosPlaybackState.Idle);
        if (!isLocalTrack)
        {
            _sonosCurrentUri = null;
            _sonosStreamContent = null;
            DisposeStreamRelay(inBackground: true);
            StopMetadata();
        }

        LogService.Info(SonosComponent, $"{(isLocalTrack ? "Pausing" : "Stopping")} Sonos '{device.Name}'");

        _ = Task.Run(async () =>
        {
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(8));
                if (isLocalTrack)
                {
                    try
                    {
                        await controller.PauseAsync(device, cts.Token);
                    }
                    catch (SonosActionException ex) when (ex.ErrorCode == 701)
                    {
                        // Nothing to pause (already stopped); make sure it is quiet anyway.
                        await controller.StopAsync(device, cts.Token);
                    }
                }
                else
                {
                    await controller.StopAsync(device, cts.Token);
                }
            }
            catch (Exception ex)
            {
                if (session == Volatile.Read(ref _sonosSession))
                {
                    LogService.Warn(SonosComponent, $"Could not stop Sonos '{device.Name}': {ex.Message}");
                }
            }
        });
    }

    private void SeekOnSonos(TimeSpan position)
    {
        SonosDevice? device = _sonosDevice;
        SonosController? controller = _sonosController;
        if (device is null || controller is null || _activeSourceKind != AudioSourceKind.Files)
        {
            return;
        }

        _sonosPosition = position;
        _sonosPositionSampledUtc = DateTime.UtcNow;

        _ = Task.Run(async () =>
        {
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(8));
                await controller.SeekAsync(device, position, cts.Token);
            }
            catch (Exception ex)
            {
                LogService.Warn(SonosComponent, $"Seek on Sonos '{device.Name}' failed: {ex.Message}");
            }
        });
    }

    private TimeSpan SonosPosition
    {
        get
        {
            TimeSpan position = _sonosPosition;
            if (_sonosState == SonosPlaybackState.Playing)
            {
                position += DateTime.UtcNow - _sonosPositionSampledUtc;
            }

            if (_sonosDuration is { } duration && position > duration)
            {
                position = duration;
            }

            return position < TimeSpan.Zero ? TimeSpan.Zero : position;
        }
    }

    private TimeSpan? SonosDuration => _activeSourceKind == AudioSourceKind.Files ? _sonosDuration : null;

    private void SetSonosState(SonosPlaybackState state)
    {
        SonosPlaybackState previous = _sonosState;
        if (previous == state)
        {
            return;
        }

        _sonosState = state;

        // Kept across launches so startup recovery only ever takes back this app's own cast,
        // not a speaker someone else is playing the same station on (SonosRecoveryService).
        // Sonos only: a DLNA renderer is never taken back at startup, and must not clear or
        // overwrite the record of a Sonos cast that may still be running.
        bool recordsRecovery = _sonosDevice is not { IsDlna: true };
        if (recordsRecovery && state == SonosPlaybackState.Idle)
        {
            SettingsService.ClearActiveSonosCast();
        }
        else if (recordsRecovery && state == SonosPlaybackState.Playing && _activeSourceKind == AudioSourceKind.Radio &&
                 _sonosDevice is { } castDevice &&
                 (SonosPolicy.StreamUrlFromTransportUri(_sonosCurrentUri) ?? _streamUrl) is { Length: > 0 } castStream)
        {
            // Both addresses: recovery checks the speaker is still on the stream it was given,
            // then finds the station by its saved address - a playlist's, for a .pls/.m3u station,
            // which is not what the speaker reports.
            string stationUrl = _requestedStreamUrl is { Length: > 0 } requested ? requested : castStream;
            SettingsService.SetActiveSonosCast(castDevice.Uuid, castStream, stationUrl);
        }

        bool wasPlaying = previous == SonosPlaybackState.Playing;
        bool isPlaying = state == SonosPlaybackState.Playing;
        bool wasBuffering = previous == SonosPlaybackState.Starting;
        bool isBuffering = state == SonosPlaybackState.Starting;

        TryEnqueueOnUi(() =>
        {
            if (wasBuffering != isBuffering)
            {
                BufferingStateChanged?.Invoke(this, isBuffering);
            }

            if (wasPlaying != isPlaying)
            {
                PlaybackStateChanged?.Invoke(this, isPlaying);
            }

            ScheduleSystemMediaTransportControlsUpdate();
        });
    }

    private void StartSonosPolling()
    {
        StopSonosPolling();
        CancellationTokenSource cts = new();
        _sonosPollCts = cts;
        _ = Task.Run(() => PollSonosAsync(cts.Token), CancellationToken.None);
    }

    private void StopSonosPolling()
    {
        CancellationTokenSource? cts = _sonosPollCts;
        _sonosPollCts = null;
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
    }

    /// <summary>
    /// Keeps the app's picture of the speaker current: transport state (someone may pause
    /// or resume it from the Sonos app), position for the scrub bar, the ICY title of a radio
    /// stream, and the speaker's volume. Runs for as long as a Sonos target is set.
    /// </summary>
    private async Task PollSonosAsync(CancellationToken cancellationToken)
    {
        int tick = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            SonosDevice? device = _sonosDevice;
            SonosController? controller = _sonosController;
            if (device is null || controller is null)
            {
                return;
            }

            SonosPlaybackState state = _sonosState;
            try
            {
                if (state is SonosPlaybackState.Playing or SonosPlaybackState.Paused)
                {
                    int session = Volatile.Read(ref _sonosSession);
                    SonosTransportState transport = await controller.GetTransportStateAsync(device, cancellationToken);
                    if (session == Volatile.Read(ref _sonosSession) && _sonosState == state)
                    {
                        await ApplySonosTransportAsync(device, controller, state, transport, cancellationToken);
                    }
                }

                if (tick % 2 == 0)
                {
                    await RefreshSonosVolumeAsync(device, controller, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogService.Warn(SonosComponent, $"Polling Sonos '{device.Name}' failed: {ex.Message}");
            }

            tick++;
            try
            {
                await Task.Delay(state == SonosPlaybackState.Playing ? SonosPollWhilePlaying : SonosPollWhileIdle, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ApplySonosTransportAsync(
        SonosDevice device,
        SonosController controller,
        SonosPlaybackState state,
        SonosTransportState transport,
        CancellationToken cancellationToken)
    {
        switch (state)
        {
            case SonosPlaybackState.Playing:
                switch (transport)
                {
                    case SonosTransportState.Playing:
                        SonosPositionInfo info = await controller.GetPositionInfoAsync(device, cancellationToken);
                        _sonosPosition = info.Position;
                        _sonosPositionSampledUtc = DateTime.UtcNow;
                        _sonosDuration = info.Duration;
                        if (!device.IsDlna)
                        {
                            // A DLNA renderer reports no ICY title; the relay or transcoder supplies it.
                            PublishSonosStreamContent(info.StreamContent);
                        }
                        break;

                    case SonosTransportState.PausedPlayback:
                        LogService.Info(SonosComponent, $"Sonos '{device.Name}' was paused from elsewhere");
                        SetSonosState(SonosPlaybackState.Paused);
                        break;

                    case SonosTransportState.Stopped:
                    case SonosTransportState.NoMediaPresent:
                        if (await TryRestartDlnaStreamAsync(device, controller, cancellationToken))
                        {
                            break;
                        }

                        HandleSonosStoppedRemotely(device, transport);
                        break;
                }

                break;

            case SonosPlaybackState.Paused:
                if (transport == SonosTransportState.Playing)
                {
                    LogService.Info(SonosComponent, $"Sonos '{device.Name}' was resumed from elsewhere");
                    _sonosUserStopped = false;
                    _sonosPositionSampledUtc = DateTime.UtcNow;
                    SetSonosState(SonosPlaybackState.Playing);
                }
                else if (transport is SonosTransportState.Stopped or SonosTransportState.NoMediaPresent)
                {
                    _sonosCurrentUri = null;
                    SetSonosState(SonosPlaybackState.Idle);
                }

                break;
        }
    }

    /// <summary>
    /// Some renderers (Encore closes each fetch after 60 seconds) drop a live stream on a timer even
    /// though nothing is wrong. When a DLNA renderer stops by itself after a healthy run and this PC's
    /// relay is still up, send it the same address again. Returns true if playback was restored. A stop
    /// soon after a (re)start is a real failure and is not retried.
    /// </summary>
    private async Task<bool> TryRestartDlnaStreamAsync(
        SonosDevice device, SonosController controller, CancellationToken cancellationToken)
    {
        StreamRelayServer? relay = _streamRelay;
        string? url = _dlnaStreamUrl;
        if (!device.IsDlna || _sonosUserStopped || _activeSourceKind != AudioSourceKind.Radio ||
            relay is null || url is null ||
            DateTime.UtcNow - _dlnaStreamStartedUtc < DlnaMinHealthyRun)
        {
            return false;
        }

        int session = Volatile.Read(ref _sonosSession);
        LogService.Info(SonosComponent,
            $"DLNA renderer '{device.Name}' ended the stream after {(DateTime.UtcNow - _dlnaStreamStartedUtc).TotalSeconds:0}s; reconnecting it");
        try
        {
            long baseline = relay.BytesServed;
            await StartOnSpeakerAsync(
                device, controller, url, _currentStationName ?? "Traydio", _currentStationFaviconUrl, AudioSourceKind.Radio,
                resumingPaused: false, TimeSpan.FromSeconds(10), cancellationToken,
                hasPlaybackEvidence: () => relay.BytesServed - baseline >= DlnaStreamModePolicy.RelayEvidenceBytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Warn(SonosComponent, $"Reconnecting '{device.Name}' failed: {ex.Message}");
            return false;
        }

        if (session != Volatile.Read(ref _sonosSession))
        {
            return true; // superseded meanwhile; whoever did that owns the state now
        }

        _dlnaStreamStartedUtc = DateTime.UtcNow;
        _sonosPositionSampledUtc = DateTime.UtcNow;
        LogService.Info(SonosComponent, $"DLNA renderer '{device.Name}' is playing again");
        return true;
    }

    /// <summary>
    /// The speaker stopped without being asked to by this app. For a local track that is the
    /// end of the file and the folder moves on; for a radio stream it means the stream
    /// dropped (or someone stopped it from the Sonos app), which is reported like any other
    /// playback failure.
    /// </summary>
    private void HandleSonosStoppedRemotely(SonosDevice device, SonosTransportState transport)
    {
        if (_sonosUserStopped)
        {
            return;
        }

        _sonosCurrentUri = null;
        DisposeStreamRelay(inBackground: true);
        if (SonosPolicy.IsNaturalEnd(_activeSourceKind, transport))
        {
            LogService.Info(SonosComponent, $"Sonos '{device.Name}' reached the end of the track");
            SetSonosState(SonosPlaybackState.Idle);
            OnBackendPlaybackEnded(this, EventArgs.Empty);
            return;
        }

        LogService.Warn(SonosComponent, $"Sonos '{device.Name}' stopped on its own ({transport})");
        SetSonosState(SonosPlaybackState.Idle);
        TryEnqueueOnUi(() =>
        {
            StopMetadata();
            ReportPlaybackFailure(string.Format(
                LocalizationService.GetString("Sonos_StoppedUnexpectedly", "{0} stopped playing the stream."),
                device.Name));
        });
    }

    /// <summary>
    /// The speaker relays the stream's ICY title in its position report, which stands in
    /// for the ICY reader this PC would run if it were fetching the stream itself.
    /// </summary>
    private void PublishSonosStreamContent(string? streamContent)
    {
        if (_activeSourceKind != AudioSourceKind.Radio)
        {
            return;
        }

        if (string.Equals(streamContent, _sonosStreamContent, StringComparison.Ordinal))
        {
            return;
        }

        _sonosStreamContent = streamContent;
        if (string.IsNullOrWhiteSpace(streamContent))
        {
            return;
        }

        StreamMetadata metadata = new() { StreamTitle = streamContent };
        StreamMetadataService.ParseArtistAndTitle(metadata);
        _publishGate.Submit(metadata);
    }

    private async Task RefreshSonosVolumeAsync(SonosDevice device, SonosController controller, CancellationToken cancellationToken)
    {
        if (!device.HasVolumeControl)
        {
            return;
        }

        // A reading taken while the user is dragging the slider would land after their
        // change and snap the thumb back, so recent local changes win over the speaker.
        if (DateTime.UtcNow - _sonosVolumeTouchedUtc < SonosVolumeEchoGuard)
        {
            return;
        }

        int volume = await controller.GetVolumeAsync(device, cancellationToken);
        bool muted = await controller.GetMuteAsync(device, cancellationToken);

        if (DateTime.UtcNow - _sonosVolumeTouchedUtc < SonosVolumeEchoGuard)
        {
            return;
        }

        if (volume == _sonosSpeakerVolume && muted == _isSonosSpeakerMuted)
        {
            return;
        }

        _sonosSpeakerVolume = volume;
        _isSonosSpeakerMuted = muted;
        TryEnqueueOnUi(() => SonosSpeakerVolumeChanged?.Invoke(this, EventArgs.Empty));
    }

    private void QueueSonosVolumeSend(bool volume, bool mute)
    {
        lock (_sonosVolumeLock)
        {
            _sonosVolumeDirty |= volume;
            _sonosMuteDirty |= mute;
            if (_sonosVolumeSendRunning)
            {
                return;
            }

            _sonosVolumeSendRunning = true;
        }

        _ = Task.Run(SendSonosVolumeAsync);
    }

    /// <summary>One request in flight at a time; whatever changed while it was out goes in the next one.</summary>
    private async Task SendSonosVolumeAsync()
    {
        while (true)
        {
            bool sendVolume;
            bool sendMute;
            lock (_sonosVolumeLock)
            {
                sendVolume = _sonosVolumeDirty;
                sendMute = _sonosMuteDirty;
                _sonosVolumeDirty = false;
                _sonosMuteDirty = false;
                if (!sendVolume && !sendMute)
                {
                    _sonosVolumeSendRunning = false;
                    return;
                }
            }

            SonosDevice? device = _sonosDevice;
            SonosController? controller = _sonosController;
            if (device is null || controller is null || !device.HasVolumeControl)
            {
                lock (_sonosVolumeLock)
                {
                    _sonosVolumeSendRunning = false;
                }

                return;
            }

            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(8));
                if (sendVolume)
                {
                    await controller.SetVolumeAsync(device, _sonosSpeakerVolume, cts.Token);
                }

                if (sendMute)
                {
                    await controller.SetMuteAsync(device, _isSonosSpeakerMuted, cts.Token);
                }
            }
            catch (Exception ex)
            {
                LogService.Warn(SonosComponent, $"Setting volume on Sonos '{device.Name}' failed: {ex.Message}");
            }

            // The player takes a moment to report the new level back; hold the poll off so
            // it cannot echo the previous value over what the user just set.
            _sonosVolumeTouchedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Ends the speaker session without changing the target: stops polling and, optionally, the speaker itself.</summary>
    private async Task StopSonosSessionAsync(bool stopSpeaker, CancellationToken cancellationToken)
    {
        SonosDevice? device = _sonosDevice;
        SonosController? controller = _sonosController;

        Interlocked.Increment(ref _sonosSession);
        CancelPendingPlayAttempt();
        StopSonosPolling();
        _sonosUserStopped = true;

        bool wasActive = _sonosState != SonosPlaybackState.Idle;
        SetSonosState(SonosPlaybackState.Idle);
        _sonosCurrentUri = null;
        _sonosStreamContent = null;
        DisposeStreamRelay(inBackground: true);

        if (_activeSourceKind == AudioSourceKind.Radio)
        {
            StopMetadata();
        }

        if (stopSpeaker && wasActive && device is not null && controller is not null)
        {
            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await controller.StopAsync(device, timeout.Token);
            }
            catch (Exception ex)
            {
                LogService.Warn(SonosComponent, $"Could not stop Sonos '{device.Name}' while leaving it: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// App shutdown. A speaker fetching a radio stream would otherwise carry on after this
    /// PC's player is gone, so it is told to stop, but only for as long as a quick request
    /// takes - exit must not hang on an unreachable player.
    /// </summary>
    private void DisposeSonosTarget()
    {
        SonosDevice? device = _sonosDevice;
        SonosController? controller = _sonosController;
        bool wasActive = _sonosState != SonosPlaybackState.Idle;

        Interlocked.Increment(ref _sonosSession);
        StopSonosPolling();
        DisposeStreamRelay(inBackground: false);
        _sonosDevice = null;
        _sonosState = SonosPlaybackState.Idle;

        if (device is not null && controller is not null && wasActive)
        {
            try
            {
                using CancellationTokenSource cts = new(SonosStopOnExitTimeout);
                if (controller.StopAsync(device, cts.Token).Wait(SonosStopOnExitTimeout))
                {
                    // Stopped, so there is nothing for the next launch to take back. If it could
                    // not be stopped the speaker plays on, and the record lets recovery adopt it.
                    SettingsService.ClearActiveSonosCast();
                }
            }
            catch (Exception ex)
            {
                LogService.Warn(SonosComponent, $"Could not stop Sonos '{device.Name}' on exit: {ex.Message}");
            }
        }

        controller?.Dispose();
        _sonosController = null;
        _localMediaServer?.Dispose();
        _localMediaServer = null;
    }
}
