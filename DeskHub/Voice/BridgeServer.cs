using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using DeskHub.Sessions;
using DeskHub.Monitoring;

namespace DeskHub;

// One listener lifetime owns one audio queue and a single push-to-talk key.
// All peers may stay connected, but only the first start owns audio until drain finishes.
internal sealed partial class BridgeServer : IDisposable
{
    static readonly byte[] Greeting = "\u0001\0\0\0\u001b{\"type\":\"session-accepted\"}"u8.ToArray();
    readonly object gate = new();
    readonly CancellationTokenSource stopped = new();
    readonly TcpListener? listener;
    readonly int boundPort;
    readonly Dictionary<TcpClient, string> clients = [];
    readonly Dictionary<object, string> wsPeers = [];
    readonly Dictionary<TcpClient, (Channel<byte[]> Queue, bool Legacy, bool Monitor, bool ShowQuota, bool Details, bool Notices, bool Prompts)> displays = [];
    byte[] details = ScreenSessions.Empty;
    Dictionary<ushort,string> titles = [];
    volatile bool sendTitles;

    byte[] DirectoryFrame()
    {
        if (!sendTitles) return details;
        var packet = (byte[])details.Clone();
        packet[5] |= 128;
        return packet;
    }

    internal void SetSessionTitles(bool enabled)
    {
        lock (gate)
        {
            if (sendTitles == enabled || disposed) return;
            sendTitles = enabled;
            var packet = DirectoryFrame();
            foreach (var (peer, display) in displays)
                if (display.Details && !display.Queue.Writer.TryWrite(packet)) peer.Dispose();
        }
    }

    void SendTitle(TcpClient peer, ushort id)
    {
        string? title;
        lock (gate)
        {
            if (!sendTitles || !displays.TryGetValue(peer, out var display) || !display.Details ||
                !titles.TryGetValue(id, out title)) return;
        }
        // Layout runs on this peer's read task, outside the shared bridge lock.
        var packet = ScreenTitle.Render(id, title);
        lock (gate)
        {
            if (sendTitles && titles.GetValueOrDefault(id) == title && displays.TryGetValue(peer, out var display)
                && !display.Queue.Writer.TryWrite(packet)) peer.Dispose();
        }
    }
    byte[]? metrics;
    long lastSample;
    internal int MonitorCount { get { lock (gate) return displays.Values.Count(d => d.Monitor); } }
    const string QuotaSubscription = "deskhub-monitor-v2";
    Quota quota;
    byte[] snapshot = ScreenSummary.Empty();
    internal int DisplayCount { get { lock (gate) return displays.Count; } }
    readonly WeTypeBridgeSession session;
    readonly Action<string?> notify;
    readonly int timeout;
    readonly float[] levels = new float[64];
    object? owner;
    int volume = 100;
    bool disposed;
    internal int Volume { get => Volatile.Read(ref volume); set => Volatile.Write(ref volume, Math.Clamp(value, 0, 100)); }
    internal bool Closed { get { lock (gate) return disposed; } }
    internal int Port => listener != null ? ((IPEndPoint)listener.LocalEndpoint).Port : boundPort;
    internal sealed record VoiceSourceInfo(string Label, string Detail, bool Active, bool IsWebSocket);
    internal VoiceSourceInfo[] VoiceSources
    {
        get
        {
            lock (gate)
            {
                List<VoiceSourceInfo> list = [];
                foreach (var (tc, ip) in clients)
                {
                    bool isDisplay = displays.ContainsKey(tc);
                    bool active = ReferenceEquals(owner, tc);
                    string label = isDisplay ? "ESP32-S3 桌面屏" : ip;
                    string detail = isDisplay ? $"{ip} · 硬件语音流" : "TCP 二进制流";
                    list.Add(new VoiceSourceInfo(label, detail, active, false));
                }
                foreach (var (peer, label) in wsPeers)
                {
                    bool active = ReferenceEquals(owner, peer);
                    list.Add(new VoiceSourceInfo(label, "/ws/voice · 鉴权通道", active, true));
                }
                return [.. list];
            }
        }
    }
    internal (int Count, string? Active, string? Peer) State
    {
        get
        {
            lock (gate)
            {
                int count = clients.Count + wsPeers.Count;
                string? peer = clients.Values.FirstOrDefault() ?? wsPeers.Values.FirstOrDefault();
                return (count, Address(owner), peer);
            }
        }
    }
    string? Address(object? peer)
    {
        if (peer == null) return null;
        if (peer is TcpClient tc) return clients.GetValueOrDefault(tc);
        return wsPeers.GetValueOrDefault(peer);
    }
    internal void CopyLevels(Span<float> destination) { lock (gate) levels.CopyTo(destination); }

    /// <summary>
    /// Standalone TCP listener constructor (used by unit tests and Checks).
    /// </summary>
    internal BridgeServer(IPAddress address, int port, IWeTypeAudioOutput output, IWeTypeHotkeyController hotkey,
        Action<string?> notify, int timeout = 5000)
    {
        session = new WeTypeBridgeSession(output, hotkey);
        this.notify = notify;
        this.timeout = timeout;
        listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        try { listener.Start(8); }
        catch { listener.Stop(); stopped.Dispose(); throw; }
        boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var token = stopped.Token;
        _ = Task.Run(() => Accept(token));
    }

    /// <summary>
    /// Gateway-backed constructor: shares single UnifiedPortGateway (:8765) without binding a second socket.
    /// </summary>
    internal BridgeServer(int sharedPort, IWeTypeAudioOutput output, IWeTypeHotkeyController hotkey,
        Action<string?> notify, int timeout = 5000)
    {
        session = new WeTypeBridgeSession(output, hotkey);
        this.notify = notify;
        this.timeout = timeout;
        boundPort = sharedPort;
    }

    internal Task AcceptGatewayBinaryClientAsync(TcpClient c, NetworkStream stream, byte[] prefetched, CancellationToken ct)
    {
        lock (gate)
        {
            if (disposed || clients.Count >= 8)
            {
                c.Dispose();
                return Task.CompletedTask;
            }
            var endpoint = (IPEndPoint)c.Client.RemoteEndPoint!;
            clients.Add(c, endpoint.Address.ToString());
            senders.Add(c, new(c, endpoint.ToString()));
        }
        return Serve(c, stream, prefetched, stopped.Token);
    }

    internal sealed class VoiceWsSession : IAsyncDisposable
    {
        readonly BridgeServer parent;
        readonly string label;
        int disposed;

        internal VoiceWsSession(BridgeServer parent, string label)
        {
            this.parent = parent;
            this.label = label;
        }

        internal void Start(bool appCapture) => parent.StartWsVoice(this, appCapture);
        internal void PushPcm(byte[] pcm) => parent.Audio(this, pcm);
        internal Task StopAsync(CancellationToken ct) => parent.Finish(this, ct);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            await parent.CloseWsVoiceAsync(this);
        }

        public override string ToString() => label;
    }

    internal VoiceWsSession? OpenWebSocketVoiceSession(string label)
    {
        lock (gate)
        {
            if (disposed) return null;
            var s = new VoiceWsSession(this, label);
            wsPeers[s] = label;
            notify(null);
            return s;
        }
    }

    void StartWsVoice(VoiceWsSession peer, bool appCapture)
    {
        lock (gate)
        {
            if (disposed || !wsPeers.ContainsKey(peer)) return;
            if (owner != null && !ReferenceEquals(owner, peer)) return;
            if (ReferenceEquals(owner, peer)) return;
            EndMic();
            session.StartAsync(appCapture: appCapture).GetAwaiter().GetResult();
            appOwner = appCapture;
            owner = peer;
            Array.Clear(levels);
        }
        notify(null);
    }

    async Task CloseWsVoiceAsync(VoiceWsSession peer)
    {
        try { await Finish(peer, CancellationToken.None); }
        catch { }
        lock (gate)
        {
            wsPeers.Remove(peer);
        }
        notify(null);
    }

    async Task Accept(CancellationToken token)
    {
        if (listener == null) return;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var c = await listener.AcceptTcpClientAsync(token);
                lock (gate)
                {
                    if (disposed || clients.Count >= 8) { c.Dispose(); continue; }
                    var endpoint = (IPEndPoint)c.Client.RemoteEndPoint!;
                    clients.Add(c, endpoint.Address.ToString());
                    senders.Add(c, new(c, endpoint.ToString()));
                }
                _ = Serve(c, c.GetStream(), [], token);
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested) { Dispose(); notify("监听异常，正在重试"); }
        }
    }

    // A dedicated, bounded writer per subscribed panel keeps slow Wi-Fi
    // off both the UI thread and the PCM receive path.
    internal void Publish(ScreenSummary data, bool initial = false)
    {
        lock (gate)
        {
            if (disposed) return;
            var update = initial ? data.Snapshot : data.Update;
            bool aiChanged = (!initial && data.HasPrompts) || !snapshot.AsSpan().SequenceEqual(update);
            bool detailsChanged = !details.AsSpan().SequenceEqual(data.Details) ||
                (sendTitles && data.Titles.Any(t => titles.GetValueOrDefault(t.Key) != t.Value));
            titles = data.Titles;
            bool limitsChanged = quota != data.Quota;
            if (!aiChanged && !limitsChanged && !detailsChanged) return;
            details = data.Details;
            quota = data.Quota;
            snapshot = data.Snapshot;
            foreach (var (peer, display) in displays)
            {
                if (detailsChanged && display.Details && !display.Queue.Writer.TryWrite(DirectoryFrame())) peer.Dispose();
                if (!aiChanged && !(limitsChanged && display.ShowQuota)) continue;
                var frame = display.Prompts && data.HasPrompts && !initial ? data.NoticeFrame(sendTitles) :
                    display.Notices && !data.HasPrompts && sendTitles && !initial && data.NoticeId != 0 ? data.NoticeFrame() :
                    display.ShowQuota ? ScreenSummary.WithQuota(update, quota) :
                    display.Legacy ? ScreenSummary.Legacy(update) : update;
                if (!display.Queue.Writer.TryWrite(frame)) peer.Dispose();
            }
        }
    }

    // Identical samples are heartbeats too. A panel expires its values after 5 s.
    internal void Publish(Reading sample)
    {
        var frame = MonitorFrame.Encode(sample);
        lock (gate)
        {
            if (disposed) return;
            metrics = frame;
            lastSample = Environment.TickCount64;
            foreach (var (peer, display) in displays)
                if (display.Monitor && !display.Queue.Writer.TryWrite(frame)) peer.Dispose();
        }
    }

    void Subscribe(TcpClient client, NetworkStream stream, CancellationToken token, string request)
    {
        Channel<byte[]> queue;
        lock (gate)
        {
            if (disposed || displays.ContainsKey(client)) return;
            if (phone?.Source.Client == client) phone.Dispose();
            queue = Channel.CreateBounded<byte[]>(8);
            bool legacy = request == "deskhub-ai-v1";
            bool prompts = request == ScreenSessions.PromptSubscription;
            bool notices = prompts || request == ScreenSessions.NoticeSubscription;
            bool sessions = notices || request == ScreenSessions.Subscription;
            bool showQuota = sessions || request == QuotaSubscription;
            bool monitor = showQuota || request == MonitorFrame.Subscription;
            displays.Add(client, (queue, legacy, monitor, showQuota, sessions, notices, prompts));
            queue.Writer.TryWrite(showQuota ? ScreenSummary.WithQuota(snapshot, quota) : legacy ? ScreenSummary.Legacy(snapshot) : snapshot);
            if (sessions) queue.Writer.TryWrite(DirectoryFrame());
            if (monitor && metrics != null && Environment.TickCount64 - lastSample < 2000)
                queue.Writer.TryWrite(metrics);
        }
        _ = SendDisplay(client, stream, queue.Reader, token);
        notify(null);
    }

    async Task SendDisplay(TcpClient peer, NetworkStream stream, ChannelReader<byte[]> reader, CancellationToken token)
    {
        try
        {
            await foreach (var packet in reader.ReadAllAsync(token))
                if (packet[0] != 6 || sendTitles) await stream.WriteAsync(packet, token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            peer.Dispose();
        }
    }

    async Task Serve(TcpClient client, NetworkStream stream, byte[] prefetched, CancellationToken token)
    {
        try
        {
            client.NoDelay = true;
            var socket = client.Client;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            await stream.WriteAsync(Greeting, token);
            notify(null);
            int prefOffset = 0;
            async ValueTask<int> ReadPrefixAwareAsync(byte[] dst, CancellationToken ct)
            {
                int filled = 0;
                while (filled < dst.Length)
                {
                    if (prefOffset < prefetched.Length)
                    {
                        int copy = Math.Min(dst.Length - filled, prefetched.Length - prefOffset);
                        Buffer.BlockCopy(prefetched, prefOffset, dst, filled, copy);
                        prefOffset += copy;
                        filled += copy;
                        continue;
                    }
                    int n = await stream.ReadAsync(dst.AsMemory(filled, dst.Length - filled), ct);
                    if (n <= 0) return filled;
                    filled += n;
                }
                return filled;
            }
            var header = new byte[5];
            bool receivedValidFrame = false;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            while (!token.IsCancellationRequested)
            {
                if (await ReadPrefixAwareAsync(header, read.Token) != header.Length) break;
                int size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
                if (size < 0 || size > 1024 * 1024 || (header[0] == 2 && (size & 1) != 0))
                {
                    if (!receivedValidFrame) break;
                    throw new InvalidDataException("无效的语音数据长度");
                }
                byte[] data = new byte[size];
                if (size > 0 && await ReadPrefixAwareAsync(data, read.Token) != size) break;
                receivedValidFrame = true;
                if (header[0] == 2)
                {
                    if (data.Length > 0 && Audio(client, data)) read.CancelAfter(timeout);
                    continue;
                }
                if (header[0] == 11) { ReceiveBattery(client, data); continue; }
                if (header[0] == 8 && size is 1 or 33 or 65) { PairReply(client, data); continue; }
                if (header[0] == 7) { ReceivePanel(client, data); continue; }
                if (header[0] != 1) continue;
                using var doc = JsonDocument.Parse(data);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) continue;
                switch (type.GetString())
                {
                    case "deskhub-title-v1":
                        if (doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                            id.TryGetUInt16(out ushort number)) SendTitle(client, number);
                        break;
                    case ScreenSessions.PromptSubscription:
                    case ScreenSessions.NoticeSubscription:
                    case ScreenSessions.Subscription:
                    case QuotaSubscription:
                    case MonitorFrame.Subscription:
                    case "deskhub-ai-v1":
                    case "deskhub-ai-v2":
                        Subscribe(client, stream, token, type.GetString()!);
                        break;
                    case "deskhub-theme-v1":
                        ReceiveTheme(client, doc.RootElement);
                        break;
                    case "deskhub-weather-v1":
                        ReceiveWeatherCapability(client, doc.RootElement);
                        break;
                    case "deskhub-profile-v1":
                        {
                            ReceiveProfile(client, doc.RootElement);
                            break;
                        }
                    // Retired device AI messages must never trigger dictation.
                    case "assistant-start":
                    case "assistant-stop":
                    case "deskhub-voice-v1":
                        break;
                    case "deskhub-mobile-mic-start":
                        lock (gate)
                        {
                            if (disposed || owner != null) break;
                            session.StartAsync(appCapture: true).GetAwaiter().GetResult();
                            appOwner = true;
                            owner = client;
                            Array.Clear(levels);
                            read.CancelAfter(timeout);
                        }
                        notify(null);
                        break;
                    case "deskhub-mic-start":
                        lock (gate)
                        {
                            if (disposed || requestedMic != client || owner != null ||
                                !doc.RootElement.TryGetProperty("id", out var request) || request.ValueKind != JsonValueKind.Number ||
                                !request.TryGetUInt32(out var seq) || seq != startId) break;
                            session.StartAsync(appCapture: true).GetAwaiter().GetResult();
                            appOwner = true;
                            owner = client;
                            Array.Clear(levels);
                            read.CancelAfter(timeout);
                        }
                        notify(null);
                        break;
                    case "asr-start":
                    case "vocotype-start":
                        lock (gate)
                        {
                            if (disposed) break;
                            if (owner != null) break;
                            EndMic();
                            phoneOwner = phone?.Source.Client == client ? phone : null;
                            if (phoneOwner != null) phoneOwner.Press();
                            else session.StartAsync().GetAwaiter().GetResult();
                            owner = client;
                            Array.Clear(levels);
                            read.CancelAfter(timeout);
                        }
                        notify(null);
                        break;
                    case "asr-stop":
                    case "vocotype-stop":
                        read.CancelAfter(Timeout.Infinite);
                        await Finish(client, token);
                        break;
                }
            }
        }
        catch (CableFault e) { Dispose(); notify(e.Message); }
        catch (OperationCanceledException) { if (!token.IsCancellationRequested) notify("语音超时，已结束按键"); }
        catch (Exception ex) when (token.IsCancellationRequested || ex is EndOfStreamException or SocketException || ex.InnerException is SocketException) { }
        catch (Exception ex) { notify(ex is JsonException ? "收到无效的控制消息" : ex.Message); }
        finally
        {
            lock (gate) if (phone?.Source.Client == client) phone.Dispose();
            try { await Finish(client, token); }
            catch (CableFault e) { Dispose(); notify(e.Message); }
            catch (Exception ex) { if (!token.IsCancellationRequested) notify(ex.Message); }
            lock (gate)
            {
                if (requestedMic == client) EndMic();
                if (displays.Remove(client, out var display)) display.Queue.Writer.TryComplete();
                ClearPair(client);
                panels.Remove(client);
                clients.Remove(client);
                senders.Remove(client);
            }
            client.Dispose();
            notify(null);
        }
    }

    bool Audio(object c, byte[] pcm)
    {
        lock (gate)
        {
            // Drop in-flight audio immediately when the application releases
            // the endpoint, even before the device acknowledges the stop.
            if (disposed || !ReferenceEquals(owner, c) || (appOwner && requestedMic != null && !ReferenceEquals(requestedMic, c))) return false;
            int gain = phoneOwner == null ? Volume : 100, peak = 0;
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                int sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i));
                peak = Math.Max(peak, Math.Abs(sample));
                if (gain != 100) BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i), (short)(sample * gain / 100));
            }
            Array.Copy(levels, 1, levels, 0, levels.Length - 1);
            levels[^1] = MathF.Sqrt(peak / 32768f);
            if (phoneOwner != null) phoneOwner.Audio(pcm);
            else session.AddAudio(pcm);
            return true;
        }
    }
    async Task Finish(object c, CancellationToken token)
    {
        bool routed;
        lock (gate)
        {
            if (disposed || !ReferenceEquals(owner, c)) return;
            if (ReferenceEquals(requestedMic, c)) EndMic();
            routed = phoneOwner != null;
            if (routed)
            {
                phoneOwner!.Release();
                phoneOwner = null;
                owner = null;
                Array.Clear(levels);
            }
        }
        if (routed) { notify(null); return; }
        try { await session.StopAsync(token); }
        finally
        {
            lock (gate) { owner = null; appOwner = false; Array.Clear(levels); }
            notify(null);
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            watcher?.Stop();
            watcher = null;
            EndMic();
            disposed = true;
            // Cancel pending reads and drains before releasing this listener's key.
            stopped.Cancel();
            listener?.Stop();
            foreach (var c in clients.Keys) c.Dispose();
            clients.Clear();
            wsPeers.Clear();
            senders.Clear();
            phone?.Dispose();
            phoneOwner = null;
            owner = null;
            try { session.Abort(); } finally { stopped.Dispose(); }
        }
    }
}
