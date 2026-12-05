using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Trdo.Services.Playback;

/// <summary>
/// Relays one live radio station to a DLNA renderer. The renderer is given a plain
/// <c>http://this-pc:port/live/token.mp3</c> address; this PC fetches the real station itself, so the
/// renderer never needs HTTPS, redirects, a playlist file or tolerance for inline ICY metadata. The
/// audio is passed through byte for byte (nothing is re-encoded), the interleaved ICY titles are
/// removed and reported through the title callback, and a dropped station connection is re-opened
/// without the renderer noticing. It is not for HLS playlists, which cannot be passed through.
/// <para>
/// Lives for one play: the caller creates it when starting a station on the renderer and disposes it
/// when playback stops. It accepts only the one unguessable path it hands out.
/// </para>
/// </summary>
public sealed class StreamRelayServer : IDisposable
{
    private const string Component = "StreamRelayServer";
    private const int MaxUpstreamFailures = 5;
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly string _upstreamUrl;
    private readonly Action<string>? _onTitle;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private string _path = string.Empty;
    private string _contentType = DlnaPolicy.DefaultAudioMimeType;
    private long _bytesServed;
    private bool _isDisposed;

    /// <summary>Audio bytes sent to renderers so far. A renderer that has pulled a few seconds' worth is playing, whatever state it reports.</summary>
    public long BytesServed => Interlocked.Read(ref _bytesServed);

    /// <summary>The audio type the relay declares to renderers; known once <see cref="StartAsync"/> has returned.</summary>
    public string ContentType => _contentType;

    public StreamRelayServer(string upstreamUrl, Action<string>? onTitle)
    {
        _upstreamUrl = upstreamUrl;
        _onTitle = onTitle;

        // Redirects are followed by hand: HttpClient will not follow an https to http one,
        // and plenty of stations do exactly that.
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            ConnectTimeout = UpstreamConnectTimeout,
            AutomaticDecompression = DecompressionMethods.None,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Traydio/2.1 (Windows)");
    }

    /// <summary>
    /// Checks the station answers, starts listening, and returns the address a renderer at
    /// <paramref name="remoteAddress"/> should fetch. Throws if the station cannot be reached, so
    /// the caller can fall back to another mode before the renderer is involved.
    /// </summary>
    public async Task<string> StartAsync(IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        // One probe request, only to learn what the station sends so the address and
        // Content-Type it is served under agree with each other.
        using (HttpResponseMessage probe = await OpenUpstreamAsync(cancellationToken).ConfigureAwait(false))
        {
            _contentType = NormalizeContentType(probe.Content.Headers.ContentType?.MediaType);
        }

        TcpListener listener = new(IPAddress.Any, 0);
        listener.Start();
        _listener = listener;
        _path = $"/live/{RandomNumberGenerator.GetHexString(24, lowercase: true)}{ExtensionFor(_contentType)}";
        _ = AcceptLoopAsync(listener, _cts.Token);

        IPAddress local = LocalMediaHttpServer.LocalAddressFor(remoteAddress);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string url = $"http://{local}:{port.ToString(CultureInfo.InvariantCulture)}{_path}";
        LogService.Info(Component, $"Relaying {LogService.Redact(_upstreamUrl)} as {_contentType} on port {port}");
        return url;
    }

    /// <summary>The audio type to declare for what a station sent; anything unrecognised is treated as MP3.</summary>
    public static string NormalizeContentType(string? mediaType) => mediaType?.Trim().ToLowerInvariant() switch
    {
        "audio/aac" or "audio/aacp" or "audio/x-aac" => "audio/aac",
        "audio/ogg" or "application/ogg" or "audio/opus" => "audio/ogg",
        "audio/mp4" or "audio/x-m4a" => "audio/mp4",
        _ => DlnaPolicy.DefaultAudioMimeType,
    };

    public static string ExtensionFor(string contentType) => contentType switch
    {
        "audio/aac" => ".aac",
        "audio/ogg" => ".ogg",
        "audio/mp4" => ".m4a",
        _ => ".mp3",
    };

    private async Task<HttpResponseMessage> OpenUpstreamAsync(CancellationToken cancellationToken)
    {
        string url = _upstreamUrl;
        for (int hop = 0; hop < 6; hop++)
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(UpstreamConnectTimeout);

            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Icy-MetaData", "1");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException("The station did not answer in time.");
            }

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                url = new Uri(new Uri(url), location).AbsoluteUri;
                response.Dispose();
                continue;
            }

            try
            {
                response.EnsureSuccessStatusCode();
            }
            catch
            {
                response.Dispose();
                throw;
            }

            return response;
        }

        throw new HttpRequestException("The station redirected too many times.");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = ServeAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogService.Error(Component, "Accept loop ended unexpectedly", ex);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using NetworkStream stream = client.GetStream();

                using CancellationTokenSource headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headerCts.CancelAfter(HeaderReadTimeout);
                (string method, string target, Dictionary<string, string> headers)? request =
                    await LocalMediaHttpServer.ReadRequestAsync(stream, headerCts.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                (string method, string target, Dictionary<string, string> requestHeaders) = request.Value;
                LogService.Info(Component,
                    $"{method} from {client.Client.RemoteEndPoint}: Range={requestHeaders.GetValueOrDefault("Range") ?? "-"}, " +
                    $"User-Agent={requestHeaders.GetValueOrDefault("User-Agent") ?? "-"}, " +
                    $"Icy-MetaData={requestHeaders.GetValueOrDefault("Icy-MetaData") ?? "-"}");
                if (method is not ("GET" or "HEAD"))
                {
                    await WriteStatusAsync(stream, "405 Method Not Allowed", cancellationToken).ConfigureAwait(false);
                    return;
                }

                int query = target.IndexOfAny(['?', '#']);
                if (!string.Equals(query >= 0 ? target[..query] : target, _path, StringComparison.Ordinal))
                {
                    await WriteStatusAsync(stream, "404 Not Found", cancellationToken).ConfigureAwait(false);
                    return;
                }

                await WriteHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
                if (method == "GET")
                {
                    long before = BytesServed;
                    DateTime began = DateTime.UtcNow;
                    try
                    {
                        await PumpAsync(stream, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        LogService.Info(Component,
                            $"Renderer connection ended after {(DateTime.UtcNow - began).TotalSeconds:0.0}s having been sent {BytesServed - before} bytes");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
                // The renderer hung up, which is how it stops or retries.
            }
            catch (SocketException)
            {
            }
            catch (Exception ex)
            {
                LogService.Warn(Component, $"Request failed: {ex.Message}");
            }
        }
    }

    private async Task WriteHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        // No Content-Length and no ranges: it is a live stream, delimited by the connection closing.
        string header =
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {_contentType}\r\n" +
            "Accept-Ranges: none\r\n" +
            "transferMode.dlna.org: Streaming\r\n" +
            "contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies the station to the renderer until the renderer leaves. A station connection that drops
    /// is re-opened (a few times, backing off) and the renderer simply keeps receiving audio.
    /// A failure writing to the renderer ends the copy: it means the renderer is gone.
    /// </summary>
    private async Task PumpAsync(NetworkStream client, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1 << 14];
        int failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using HttpResponseMessage response = await OpenUpstreamAsync(cancellationToken).ConfigureAwait(false);
                int metaInt = response.Headers.TryGetValues("icy-metaint", out IEnumerable<string>? values) &&
                              int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                    ? parsed
                    : 0;

                await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using IcyMetadataStrippingStream audio = new(body, metaInt);
                if (_onTitle is not null)
                {
                    audio.TitleChanged += _onTitle;
                }

                while (true)
                {
                    int read;
                    try
                    {
                        read = await audio.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
                    {
                        read = 0;
                    }

                    if (read <= 0)
                    {
                        break;
                    }

                    failures = 0;
                    try
                    {
                        await client.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        Interlocked.Add(ref _bytesServed, read);
                    }
                    catch (Exception)
                    {
                        return; // the renderer is gone; that is not a station failure
                    }
                }

                // The station ended or dropped; fall through to reconnect.
                failures++;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                failures++;
                LogService.Warn(Component, $"Station connection failed ({failures}/{MaxUpstreamFailures}): {ex.Message}");
            }

            if (failures >= MaxUpstreamFailures)
            {
                LogService.Warn(Component, "Station kept dropping; ending the relay");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Min(failures, 4)), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteStatusAsync(NetworkStream stream, string status, CancellationToken cancellationToken)
    {
        string response = $"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
        _http.Dispose();
        LogService.Info(Component, "Stream relay stopped");
    }
}
