// A local radio "station" server that misbehaves on purpose, to exercise Traydio's playback
// retry and recovery paths with the real engines (WinRT MediaPlayer and LibVLC). Compiled at
// run time by Start-ChallengingStations.ps1 via Add-Type, so it needs no project or build.
//
// Raw sockets rather than HttpListener, because the faults need exact control: when the
// response headers go out, how fast audio trickles, holding a socket open with nothing on it,
// and resetting a connection mid-stream.
//
// Kept to C# that PowerShell's in-process compiler accepts (no file-scoped namespaces,
// collection expressions or primary constructors).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ChallengingStations
{
    public enum StreamBehavior
    {
        /// <summary>Stream forever at the real-time bitrate.</summary>
        Normal,

        /// <summary>Stream for a while, then stop sending but keep the socket open.</summary>
        StallAfter,

        /// <summary>Stream for a while, then reset the connection.</summary>
        DropAfter
    }

    public sealed class Scenario
    {
        public string Path = "";
        public string Title = "";
        public string Description = "";
        public string Format = "aac";

        /// <summary>Delay before response headers on the first connection after a quiet spell.</summary>
        public int FirstHeaderDelayMs;

        /// <summary>Delay before response headers on any connection within QuietSeconds of the previous one.</summary>
        public int LaterHeaderDelayMs;

        /// <summary>How long without connections before a connection counts as "first" again.</summary>
        public int QuietSeconds = 30;

        /// <summary>Most concurrent audio connections allowed; more get a 403. 0 = no limit.</summary>
        public int MaxClients;

        /// <summary>How long a closed connection keeps its slot, as a server that is slow to notice a disconnect.</summary>
        public int SlotLingerMs;

        /// <summary>Fail every Nth audio connection with a 503 (1 = every connection). 0 = never.</summary>
        public int FailEvery;

        /// <summary>Accept the connection and never answer it.</summary>
        public bool Hang;

        public StreamBehavior Behavior = StreamBehavior.Normal;
        public int BehaviorAfterSeconds;

        // Runtime state, shared by all connections to this scenario.
        internal readonly object Gate = new object();
        internal int ActiveClients;
        internal int AudioConnections;
        internal DateTime LastActivityUtc = DateTime.MinValue;
    }

    public sealed class ChallengingStationServer
    {
        private const int IcyMetaInterval = 16000;
        private const int ChunkIntervalMs = 100;
        private const int BurstSeconds = 2;

        private readonly int _port;
        private readonly Dictionary<string, byte[]> _audio = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, double> _audioBytesPerSecond = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Scenario> _scenarios = new Dictionary<string, Scenario>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Scenario> _ordered = new List<Scenario>();
        private readonly object _logGate = new object();
        private readonly string _logPath;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private TcpListener _listener;
        private int _nextConnectionId;

        public ChallengingStationServer(int port, string mp3Path, string aacPath, double audioSeconds, string logPath)
        {
            _port = port;
            _logPath = logPath;
            LoadAudio("mp3", mp3Path, audioSeconds);
            LoadAudio("aac", aacPath, audioSeconds);
            DefineScenarios();
        }

        public int Port { get { return _port; } }

        public IList<Scenario> Scenarios { get { return _ordered; } }

        public string BaseUrl { get { return "http://127.0.0.1:" + _port.ToString(CultureInfo.InvariantCulture); } }

        private void LoadAudio(string format, string path, double seconds)
        {
            byte[] bytes = File.ReadAllBytes(path);
            _audio[format] = bytes;
            _audioBytesPerSecond[format] = bytes.Length / seconds;
        }

        private void Add(Scenario scenario)
        {
            _scenarios[scenario.Path] = scenario;
            _ordered.Add(scenario);
        }

        private void DefineScenarios()
        {
            Add(new Scenario
            {
                Path = "/ok",
                Title = "Test - OK (MP3)",
                Format = "mp3",
                Description = "Baseline. Healthy 128k MP3 stream."
            });
            Add(new Scenario
            {
                Path = "/ok-aac",
                Title = "Test - OK (AAC 320k)",
                Description = "Baseline. Healthy 320k AAC stream, the same format as the station in issue #174."
            });
            Add(new Scenario
            {
                Path = "/slow-reconnect",
                Title = "Test - Slow reconnect",
                LaterHeaderDelayMs = 5500,
                Description = "First connection after 30s of quiet answers at once; any connection within 30s of the last audio connection waits 5.5s for headers. The pause-then-play repro from the issue."
            });
            Add(new Scenario
            {
                Path = "/slow-start",
                Title = "Test - Slow start",
                FirstHeaderDelayMs = 7000,
                LaterHeaderDelayMs = 7000,
                Description = "Every connection waits 7s for headers. Tests the confirmation deadline against LibVLC's network cache."
            });
            Add(new Scenario
            {
                Path = "/too-many-clients",
                Title = "Test - Too many clients",
                MaxClients = 2,
                SlotLingerMs = 8000,
                Description = "403 'Too many clients connected' beyond 2 concurrent connections, and a closed connection keeps its slot for 8s. Pause then play within 8s to hit it."
            });
            Add(new Scenario
            {
                Path = "/one-client",
                Title = "Test - One client",
                MaxClients = 1,
                SlotLingerMs = 8000,
                Description = "As above but only 1 connection: the metadata poller and the player compete for it."
            });
            Add(new Scenario
            {
                Path = "/stall-after-20",
                Title = "Test - Stall after 20s",
                Behavior = StreamBehavior.StallAfter,
                BehaviorAfterSeconds = 20,
                Description = "Plays 20s, then stops sending but keeps the socket open. No error, no close: only a drained buffer or the silence monitor can notice."
            });
            Add(new Scenario
            {
                Path = "/drop-after-20",
                Title = "Test - Drop after 20s",
                Behavior = StreamBehavior.DropAfter,
                BehaviorAfterSeconds = 20,
                Description = "Plays 20s, then resets the connection. Every reconnect drops again after 20s."
            });
            Add(new Scenario
            {
                Path = "/flaky",
                Title = "Test - Flaky",
                FailEvery = 2,
                Description = "Every second audio connection fails with 503. Recovery should get through without bouncing between engines."
            });
            Add(new Scenario
            {
                Path = "/dead",
                Title = "Test - Dead",
                FailEvery = 1,
                Description = "Every connection fails with 503. Expect one clear error, static stops, no endless retries."
            });
            Add(new Scenario
            {
                Path = "/hang",
                Title = "Test - Hang",
                Hang = true,
                Description = "Accepts the connection and never answers. Expect a timeout on each engine, then one clear error."
            });
        }

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start(64);
            Log("Listening on " + BaseUrl + " (loopback only)");
            Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            _cts.Cancel();
            try
            {
                _listener?.Stop();
            }
            catch (SocketException)
            {
            }

            Log("Stopped");
        }

        public string BuildM3u()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("#EXTM3U\r\n");
            foreach (Scenario s in _ordered)
            {
                sb.Append("#EXTINF:-1,").Append(s.Title).Append("\r\n");
                sb.Append(BaseUrl).Append(s.Path).Append("\r\n");
            }

            return sb.ToString();
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    Log("Accept failed: " + ex.Message);
                    continue;
                }

                int id = Interlocked.Increment(ref _nextConnectionId);
                _ = Task.Run(() => HandleConnectionAsync(client, id, ct));
            }
        }

        private async Task HandleConnectionAsync(TcpClient client, int id, CancellationToken ct)
        {
            DateTime openedUtc = DateTime.UtcNow;
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            Scenario scenario = null;
            bool holdsSlot = false;
            bool countsAsActivity = false;
            string outcome = "closed";
            long sent = 0;

            try
            {
                Request request = await ReadRequestAsync(stream, ct);
                if (request == null)
                {
                    Log(Tag(id) + " no request received; closing");
                    return;
                }

                string path = request.Path;
                string query = "";
                int q = path.IndexOf('?');
                if (q >= 0)
                {
                    query = path.Substring(q + 1);
                    path = path.Substring(0, q);
                }

                if (path == "/" || path.Equals("/index.txt", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteTextAsync(stream, 200, "OK", "text/plain; charset=utf-8", BuildIndex(), request.IsHead, ct);
                    outcome = "served index";
                    return;
                }

                if (path.Equals("/stations.m3u", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteTextAsync(stream, 200, "OK", "audio/x-mpegurl", BuildM3u(), request.IsHead, ct);
                    outcome = "served playlist";
                    return;
                }

                if (!_scenarios.TryGetValue(path, out scenario))
                {
                    await WriteTextAsync(stream, 404, "Not Found", "text/plain", "No such scenario. See " + BaseUrl + "/\n", request.IsHead, ct);
                    Log(Tag(id) + " " + request.Method + " " + request.Path + " -> 404");
                    outcome = "404";
                    return;
                }

                string format = QueryValue(query, "fmt") ?? scenario.Format;
                if (!_audio.ContainsKey(format))
                {
                    format = scenario.Format;
                }

                // Connections within the quiet window of the previous audio connection count as
                // reconnects. A HEAD probe doesn't start the window, so the native engine's probe
                // before its first GET doesn't make that GET look like a reconnect.
                bool isReconnect;
                int connectionNumber = 0;
                lock (scenario.Gate)
                {
                    isReconnect = scenario.ActiveClients > 0 ||
                                  (DateTime.UtcNow - scenario.LastActivityUtc).TotalSeconds < scenario.QuietSeconds;
                    if (!request.IsHead)
                    {
                        scenario.LastActivityUtc = DateTime.UtcNow;
                        connectionNumber = ++scenario.AudioConnections;
                        countsAsActivity = true;
                    }
                }

                Log(Tag(id) + " " + request.Method + " " + request.Path +
                    " ua=\"" + Shorten(request.UserAgent, 40) + "\" icy=" + (request.WantsIcy ? "1" : "0") +
                    (request.IsHead ? "" : " audio#" + connectionNumber) +
                    " active=" + scenario.ActiveClients + (isReconnect ? " (reconnect)" : " (first)"));

                if (scenario.Hang)
                {
                    Log(Tag(id) + " hanging: never answering");
                    outcome = "hung";
                    await HoldUntilClientGoesAsync(stream, TimeSpan.FromMinutes(5), ct);
                    return;
                }

                int headerDelay = isReconnect ? scenario.LaterHeaderDelayMs : scenario.FirstHeaderDelayMs;
                if (headerDelay > 0)
                {
                    Log(Tag(id) + " delaying headers " + headerDelay + "ms");
                    await Task.Delay(headerDelay, ct);
                }

                // A station that is down fails its HEAD probe too; a flaky one is only flaky on audio.
                bool fail = scenario.FailEvery > 0 &&
                            (request.IsHead ? scenario.FailEvery == 1 : connectionNumber % scenario.FailEvery == 0);
                if (fail)
                {
                    await WriteTextAsync(stream, 503, "Service Unavailable", "text/plain", "Station temporarily unavailable\n", false, ct);
                    Log(Tag(id) + " -> 503 (fails every " + scenario.FailEvery + ")");
                    outcome = "503";
                    return;
                }

                if (!request.IsHead && scenario.MaxClients > 0)
                {
                    lock (scenario.Gate)
                    {
                        if (scenario.ActiveClients < scenario.MaxClients)
                        {
                            scenario.ActiveClients++;
                            holdsSlot = true;
                        }
                    }

                    if (!holdsSlot)
                    {
                        // The body and server name match what the station in issue #174 returned.
                        await WriteTextAsync(stream, 403, "Forbidden", "text/html",
                            "<html><head><title>403 Forbidden</title></head><body><center><h1>403 Forbidden</h1></center>" +
                            "<hr><center>Too many clients connected</center></body></html>\n", false, ct, "openresty");
                        Log(Tag(id) + " -> 403 Too many clients connected (active=" + scenario.ActiveClients + "/" + scenario.MaxClients + ")");
                        outcome = "403";
                        return;
                    }
                }
                else if (!request.IsHead)
                {
                    lock (scenario.Gate)
                    {
                        scenario.ActiveClients++;
                        holdsSlot = true;
                    }
                }

                string contentType = format == "mp3" ? "audio/mpeg" : "audio/aac";
                double bytesPerSecond = _audioBytesPerSecond[format];
                StringBuilder headers = new StringBuilder();
                headers.Append("HTTP/1.1 200 OK\r\n");
                headers.Append("Content-Type: ").Append(contentType).Append("\r\n");
                headers.Append("Cache-Control: no-cache, no-store\r\n");
                headers.Append("Connection: close\r\n");
                headers.Append("icy-name: ").Append(scenario.Title).Append("\r\n");
                headers.Append("icy-br: ").Append(((int)Math.Round(bytesPerSecond * 8 / 1000)).ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                if (request.WantsIcy && !request.IsHead)
                {
                    headers.Append("icy-metaint: ").Append(IcyMetaInterval.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                }

                headers.Append("Server: ChallengingStations\r\n\r\n");
                byte[] headerBytes = Encoding.ASCII.GetBytes(headers.ToString());
                await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);

                if (request.IsHead)
                {
                    outcome = "HEAD answered";
                    return;
                }

                outcome = await StreamAudioAsync(stream, id, scenario, format, request.WantsIcy, ct, n => sent = n);
            }
            catch (OperationCanceledException)
            {
                outcome = "server stopping";
            }
            catch (IOException)
            {
                outcome = "client closed";
            }
            catch (SocketException)
            {
                outcome = "client closed";
            }
            catch (Exception ex)
            {
                outcome = "error: " + ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                try
                {
                    if (outcome == "reset")
                    {
                        // Close the socket itself with a zero linger, which sends an RST. Closing
                        // the TcpClient would dispose its stream first, and that shuts the socket
                        // down gracefully (a FIN), which reads as a normal end of stream.
                        client.Client.LingerState = new LingerOption(true, 0);
                        client.Client.Close(0);
                    }
                    else
                    {
                        client.Close();
                    }
                }
                catch (Exception)
                {
                    // Already gone.
                }

                if (scenario != null && holdsSlot)
                {
                    ReleaseSlot(scenario, id);
                }

                if (scenario != null && countsAsActivity)
                {
                    lock (scenario.Gate)
                    {
                        scenario.LastActivityUtc = DateTime.UtcNow;
                    }
                }

                double seconds = (DateTime.UtcNow - openedUtc).TotalSeconds;
                if (sent > 0 || outcome != "closed")
                {
                    Log(Tag(id) + " " + outcome + " after " + seconds.ToString("F1", CultureInfo.InvariantCulture) + "s, " +
                        (sent / 1024).ToString(CultureInfo.InvariantCulture) + " KB sent");
                }
            }
        }

        private void ReleaseSlot(Scenario scenario, int id)
        {
            if (scenario.SlotLingerMs <= 0)
            {
                lock (scenario.Gate)
                {
                    scenario.ActiveClients--;
                }

                return;
            }

            Log(Tag(id) + " slot held " + scenario.SlotLingerMs + "ms after close (server slow to notice)");
            Task.Delay(scenario.SlotLingerMs).ContinueWith(_ =>
            {
                int remaining;
                lock (scenario.Gate)
                {
                    scenario.ActiveClients--;
                    remaining = scenario.ActiveClients;
                }

                Log(Tag(id) + " slot released (active=" + remaining + ")");
            });
        }

        private async Task<string> StreamAudioAsync(
            NetworkStream stream,
            int id,
            Scenario scenario,
            string format,
            bool icy,
            CancellationToken ct,
            Action<long> reportSent)
        {
            byte[] audio = _audio[format];
            double bytesPerSecond = _audioBytesPerSecond[format];
            int position = 0;
            long audioSent = 0;
            long totalSent = 0;
            int untilMeta = IcyMetaInterval;
            bool titleSent = false;
            DateTime start = DateTime.UtcNow;
            double burst = bytesPerSecond * BurstSeconds;
            byte[] buffer = new byte[64 * 1024];

            while (!ct.IsCancellationRequested)
            {
                double elapsed = (DateTime.UtcNow - start).TotalSeconds;

                if (scenario.Behavior != StreamBehavior.Normal && elapsed >= scenario.BehaviorAfterSeconds)
                {
                    if (scenario.Behavior == StreamBehavior.DropAfter)
                    {
                        Log(Tag(id) + " dropping the connection (reset) after " + scenario.BehaviorAfterSeconds + "s");
                        reportSent(totalSent);
                        return "reset";
                    }

                    Log(Tag(id) + " stalling: socket stays open, no more audio");
                    reportSent(totalSent);
                    await HoldUntilClientGoesAsync(stream, TimeSpan.FromMinutes(5), ct);
                    return "stalled, then client closed";
                }

                long target = (long)(burst + bytesPerSecond * elapsed);
                int due = (int)Math.Min(target - audioSent, buffer.Length);
                if (due > 0)
                {
                    // Copy audio, looping the file, and splice in ICY metadata blocks.
                    int filled = 0;
                    int audioInChunk = 0;
                    while (audioInChunk < due)
                    {
                        if (icy && untilMeta == 0)
                        {
                            byte[] meta = BuildMetaBlock(titleSent ? null : scenario.Title);
                            titleSent = true;
                            if (filled + meta.Length > buffer.Length)
                            {
                                break;
                            }

                            Buffer.BlockCopy(meta, 0, buffer, filled, meta.Length);
                            filled += meta.Length;
                            untilMeta = IcyMetaInterval;
                            continue;
                        }

                        int take = Math.Min(due - audioInChunk, audio.Length - position);
                        if (icy)
                        {
                            take = Math.Min(take, untilMeta);
                        }

                        take = Math.Min(take, buffer.Length - filled);
                        if (take <= 0)
                        {
                            break;
                        }

                        Buffer.BlockCopy(audio, position, buffer, filled, take);
                        filled += take;
                        audioInChunk += take;
                        position = (position + take) % audio.Length;
                        if (icy)
                        {
                            untilMeta -= take;
                        }
                    }

                    await stream.WriteAsync(buffer, 0, filled, ct);
                    audioSent += audioInChunk;
                    totalSent += filled;
                    reportSent(totalSent);
                }

                await Task.Delay(ChunkIntervalMs, ct);
            }

            return "server stopping";
        }

        private static byte[] BuildMetaBlock(string title)
        {
            if (title == null)
            {
                return new byte[] { 0 };
            }

            byte[] text = Encoding.UTF8.GetBytes("StreamTitle='" + title.Replace("'", "") + "';");
            int blocks = (text.Length + 15) / 16;
            byte[] meta = new byte[1 + blocks * 16];
            meta[0] = (byte)blocks;
            Buffer.BlockCopy(text, 0, meta, 1, text.Length);
            return meta;
        }

        private static async Task HoldUntilClientGoesAsync(NetworkStream stream, TimeSpan max, CancellationToken ct)
        {
            // Reading returns 0 (or throws) when the client closes; nothing is ever written.
            byte[] sink = new byte[1024];
            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(max);
                try
                {
                    while (await stream.ReadAsync(sink, 0, sink.Length, timeout.Token) > 0)
                    {
                    }
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }
        }

        private static async Task WriteTextAsync(
            NetworkStream stream,
            int status,
            string reason,
            string contentType,
            string body,
            bool isHead,
            CancellationToken ct,
            string server = "ChallengingStations")
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string headers =
                "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n" +
                "Content-Type: " + contentType + "\r\n" +
                "Content-Length: " + bodyBytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "Connection: close\r\n" +
                "Server: " + server + "\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
            if (!isHead)
            {
                await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct);
            }
        }

        private sealed class Request
        {
            public string Method = "";
            public string Path = "";
            public string UserAgent = "";
            public bool WantsIcy;

            public bool IsHead { get { return Method == "HEAD"; } }
        }

        private static async Task<Request> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            int length = 0;
            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                while (length < buffer.Length)
                {
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(buffer, length, buffer.Length - length, timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            throw;
                        }

                        return null;
                    }

                    if (read == 0)
                    {
                        return null;
                    }

                    length += read;
                    string text = Encoding.ASCII.GetString(buffer, 0, length);
                    int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        return ParseRequest(text.Substring(0, end));
                    }
                }
            }

            return null;
        }

        private static Request ParseRequest(string head)
        {
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            Request request = new Request
            {
                Method = first.Length > 0 ? first[0].ToUpperInvariant() : "",
                Path = first.Length > 1 ? first[1] : "/"
            };

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string name = lines[i].Substring(0, colon).Trim();
                string value = lines[i].Substring(colon + 1).Trim();
                if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    request.UserAgent = value;
                }
                else if (name.Equals("Icy-MetaData", StringComparison.OrdinalIgnoreCase))
                {
                    request.WantsIcy = value == "1";
                }
            }

            return request;
        }

        private static string QueryValue(string query, string key)
        {
            foreach (string pair in query.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0 && pair.Substring(0, eq).Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(pair.Substring(eq + 1));
                }
            }

            return null;
        }

        private string BuildIndex()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Challenging stations - local test server for Traydio\n\n");
            foreach (Scenario s in _ordered)
            {
                sb.Append(BaseUrl).Append(s.Path).Append("\n    ").Append(s.Description).Append("\n");
            }

            sb.Append("\nAdd ?fmt=mp3 or ?fmt=aac to change the audio format, and any other query (?run=2) for a URL the app has no engine memory for.\n");
            sb.Append("Playlist: ").Append(BaseUrl).Append("/stations.m3u\n");
            return sb.ToString();
        }

        private static string Tag(int id)
        {
            return "#" + id.ToString(CultureInfo.InvariantCulture);
        }

        private static string Shorten(string value, int max)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }

            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }

        public void Log(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + message;
            lock (_logGate)
            {
                Console.WriteLine(line);
                if (!string.IsNullOrEmpty(_logPath))
                {
                    try
                    {
                        File.AppendAllText(_logPath, line + Environment.NewLine);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }
    }
}
