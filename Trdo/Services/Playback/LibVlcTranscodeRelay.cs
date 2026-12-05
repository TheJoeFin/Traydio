using LibVLCSharp.Shared;
using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Trdo.Services.Playback;

/// <summary>
/// Re-encodes a station to MP3 with LibVLC and serves the result over HTTP, for a renderer that
/// cannot play what the station sends (HLS, Opus, HE-AAC, an unusual container). The work is done by
/// a dedicated LibVLC player whose output is a stream-out chain rather than the speakers, so
/// nothing plays on this PC. LibVLC runs the HTTP server itself, on a port picked here.
/// <para>
/// Costs some CPU and about one to three seconds of added delay, and needs LibVLC to have loaded.
/// Lives for one play: create it, hand <see cref="Url"/> to the renderer, dispose it when playback stops.
/// </para>
/// </summary>
public sealed class LibVlcTranscodeRelay : IDisposable
{
    private const string Component = "LibVlcTranscodeRelay";
    private const int BitrateKbps = 128;
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(8);

    private readonly LibVLC _libVlc;
    private readonly Action<string>? _onTitle;
    private Media? _media;
    private LibVLCSharp.Shared.MediaPlayer? _player;
    private bool _isDisposed;

    private LibVlcTranscodeRelay(LibVLC libVlc, Action<string>? onTitle)
    {
        _libVlc = libVlc;
        _onTitle = onTitle;
    }

    /// <summary>Whether LibVLC loaded, which is what transcoding needs.</summary>
    public static bool IsAvailable => LibVlcHost.Instance is not null;

    /// <summary>The address the renderer should fetch.</summary>
    public string Url { get; private set; } = string.Empty;

    /// <summary>
    /// Starts transcoding <paramref name="sourceUrl"/> and returns once LibVLC is serving, or throws
    /// (so the caller can report it or try another mode). <paramref name="remoteAddress"/> picks
    /// which of this PC's addresses goes in the URL.
    /// </summary>
    public static async Task<LibVlcTranscodeRelay> StartAsync(
        string sourceUrl, IPAddress remoteAddress, Action<string>? onTitle, CancellationToken cancellationToken)
    {
        LibVLC libVlc = LibVlcHost.Instance ?? throw new InvalidOperationException("LibVLC is not available on this machine.");
        LibVlcTranscodeRelay relay = new(libVlc, onTitle);
        try
        {
            await relay.BeginAsync(sourceUrl, remoteAddress, cancellationToken).ConfigureAwait(false);
            return relay;
        }
        catch
        {
            relay.Dispose();
            throw;
        }
    }

    /// <summary>The stream-out chain: audio only, re-encoded to stereo MP3, served by LibVLC's own HTTP output.</summary>
    internal static string BuildSoutChain(int port, string audioCodec) =>
        $"#transcode{{vcodec=none,acodec={audioCodec},ab={BitrateKbps.ToString(CultureInfo.InvariantCulture)},channels=2,samplerate=44100}}" +
        $":std{{access=http{{mime=audio/mpeg}},mux=raw,dst=:{port.ToString(CultureInfo.InvariantCulture)}/stream.mp3}}";

    /// <summary>
    /// "mp3" is the LAME encoder, which not every LibVLC build ships (a build can lack it and fail
    /// to open the output); "mpga" is MPEG audio from the encoder every build has. Tried in that order.
    /// </summary>
    private static readonly string[] AudioCodecs = ["mp3", "mpga"];

    private async Task BeginAsync(string sourceUrl, IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        string? error = null;
        foreach (string codec in AudioCodecs)
        {
            error = await TryStartAsync(sourceUrl, remoteAddress, codec, cancellationToken).ConfigureAwait(false);
            if (error is null)
            {
                return;
            }

            LogService.Warn(Component, $"Transcoding with '{codec}' failed: {error}");
            ReleasePlayer();
        }

        throw new InvalidOperationException(error);
    }

    private void ReleasePlayer()
    {
        try
        {
            _player?.Stop();
            _player?.Dispose();
            _media?.Dispose();
        }
        catch (Exception ex)
        {
            LogService.Warn(Component, $"Error releasing the transcoder: {ex.Message}");
        }

        _player = null;
        _media = null;
    }

    /// <summary>One attempt with one encoder. Null once LibVLC is serving; otherwise why it did not.</summary>
    private async Task<string?> TryStartAsync(string sourceUrl, IPAddress remoteAddress, string audioCodec, CancellationToken cancellationToken)
    {
        int port = FreePort();
        TaskCompletionSource<string> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LibVlcHost.LogCapture?.Reset();

        _media = new Media(_libVlc, sourceUrl, FromType.FromLocation);
        _media.AddOption(":no-video");
        _media.AddOption(":network-caching=1500");
        _media.AddOption(":http-reconnect");
        _media.AddOption(":sout=" + BuildSoutChain(port, audioCodec));
        _media.AddOption(":sout-keep");
        _media.AddOption(":no-sout-all");

        // LibVLC raises these on its own thread, and calling back into it from there can
        // deadlock, so the title is read on a pool thread.
        _media.MetaChanged += (_, e) =>
        {
            if (e.MetadataType == MetadataType.NowPlaying && _onTitle is not null)
            {
                _ = Task.Run(ReadTitle);
            }
        };

        _player = new LibVLCSharp.Shared.MediaPlayer(_media);
        _player.EncounteredError += (_, _) => failure.TrySetResult("LibVLC could not open the station to transcode it.");

        if (!_player.Play())
        {
            return DescribeFailure("LibVLC refused to start transcoding the station.");
        }

        // The output is ready once LibVLC's HTTP server accepts a connection.
        DateTime deadline = DateTime.UtcNow + ReadyTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (failure.Task.IsCompleted)
            {
                return DescribeFailure(failure.Task.Result);
            }

            if (await CanConnectAsync(port, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            if (DateTime.UtcNow > deadline)
            {
                return DescribeFailure("The transcoder did not start in time.");
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        IPAddress local = LocalMediaHttpServer.LocalAddressFor(remoteAddress);
        Url = $"http://{local}:{port.ToString(CultureInfo.InvariantCulture)}/stream.mp3";
        LogService.Info(Component, $"Transcoding {LogService.Redact(sourceUrl)} to MP3 ({audioCodec}) on port {port}");
        return null;
    }

    /// <summary>The failure with LibVLC's own explanation attached, and its recent log lines written to the app log.</summary>
    private static string DescribeFailure(string message)
    {
        LibVlcLogCapture? capture = LibVlcHost.LogCapture;
        capture?.DumpTo("Transcoding failed");
        return capture?.BuildFailureReason() is { } reason ? $"{message} ({reason})" : message;
    }

    private void ReadTitle()
    {
        try
        {
            if (!_isDisposed && _media?.Meta(MetadataType.NowPlaying) is { Length: > 0 } title)
            {
                _onTitle?.Invoke(title.Trim());
            }
        }
        catch (Exception ex)
        {
            LogService.Warn(Component, $"Could not read the station title: {ex.Message}");
        }
    }

    private static int FreePort()
    {
        TcpListener probe = new(IPAddress.Any, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    private static async Task<bool> CanConnectAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using TcpClient client = new();
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        try
        {
            _player?.Stop();
            _player?.Dispose();
            _media?.Dispose();
        }
        catch (Exception ex)
        {
            LogService.Warn(Component, $"Error stopping the transcoder: {ex.Message}");
        }

        _player = null;
        _media = null;
        LogService.Info(Component, "Transcoder stopped");
    }
}
