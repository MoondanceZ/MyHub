using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace DeskHub.Mobile;

/// <summary>
/// Transport abstraction separating remote desktop streaming/control logic from the underlying network layer.
/// V1 uses LAN WebSocket (/ws/desktop); V2 WAN Relay (outbound WSS) or WebRTC DataChannel plugs in here
/// without touching capture, encoding, or input injection.
/// </summary>
internal interface IRemoteDesktopTransport : IAsyncDisposable
{
    string TransportId { get; }
    string TransportKind { get; } // "lan_ws" | "wan_direct" | "wan_relay"
    string DeviceId { get; }
    string DeviceName { get; }
    string RemoteAddress { get; }
    int? MaxBitrateKbps => null;
    int PendingVideoCount => 0;
    int LastVideoSendMs => 0;
    int ConsumeVideoNackCount() => 0;
    void ClearPendingVideo() { }
    bool IsOpen { get; }

    /// <summary>
    /// Enqueues an encoded video frame packet in FIFO order without blocking capture.
    /// Returns false if the bounded video queue is full and this non-key frame was rejected
    /// (signaling IDR recovery instead of overwriting an older P-frame mid-GOP).
    /// </summary>
    bool TryEnqueueVideo(byte[] packet, bool isKeyFrame);

    /// <summary>
    /// Enqueues an encoded audio frame packet into a small bounded FIFO queue (independent of video).
    /// </summary>
    bool TryEnqueueAudio(byte[] packet);

    /// <summary>
    /// Enqueues a prioritized JSON control message (hello, stream_state, pong, error).
    /// </summary>
    bool TryEnqueueControl(string json);

    /// <summary>
    /// Receives the next client control JSON message, or null when the transport closes cleanly.
    /// </summary>
    Task<string?> ReceiveControlAsync(CancellationToken ct);

    void StartSendLoop(CancellationToken ct);
}

internal sealed class WebSocketDesktopTransport : IRemoteDesktopTransport
{
    readonly WebSocket socket;
    readonly Action? onDispose;
    readonly Channel<string> controlOutbox = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    readonly Channel<byte[]> audioOutbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    const int MaxVideoQueueDepth = 4;
    readonly object videoGate = new();
    readonly Queue<(byte[] Packet, bool IsKeyFrame)> videoQueue = new(MaxVideoQueueDepth);
    readonly SemaphoreSlim sendSignal = new(0, int.MaxValue);
    readonly byte[] recvBuf = new byte[32 * 1024];
    readonly MemoryStream recvStream = new();
    int lastVideoSendMs;
    Task sendTask = Task.CompletedTask;
    int disposed;

    internal WebSocketDesktopTransport(
        string transportId,
        string transportKind,
        string deviceId,
        string deviceName,
        string remoteAddress,
        WebSocket socket,
        Action? onDispose = null)
    {
        TransportId = transportId;
        TransportKind = transportKind;
        DeviceId = deviceId;
        DeviceName = deviceName;
        RemoteAddress = remoteAddress;
        this.socket = socket;
        this.onDispose = onDispose;
    }

    public string TransportId { get; }
    public string TransportKind { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string RemoteAddress { get; }
    public int PendingVideoCount { get { lock (videoGate) return videoQueue.Count; } }
    public int LastVideoSendMs => Volatile.Read(ref lastVideoSendMs);
    public void ClearPendingVideo() { lock (videoGate) videoQueue.Clear(); }
    public bool IsOpen => Volatile.Read(ref disposed) == 0 && socket.State == WebSocketState.Open;

    public bool TryEnqueueControl(string json)
    {
        if (!IsOpen) return false;
        bool ok = controlOutbox.Writer.TryWrite(json);
        if (ok) sendSignal.Release();
        return ok;
    }

    public bool TryEnqueueAudio(byte[] packet)
    {
        if (!IsOpen) return false;
        bool ok = audioOutbox.Writer.TryWrite(packet);
        if (ok) sendSignal.Release();
        return ok;
    }

    public bool TryEnqueueVideo(byte[] packet, bool isKeyFrame)
    {
        if (!IsOpen) return false;
        lock (videoGate)
        {
            if (isKeyFrame)
            {
                // A fresh IDR starts a clean reference chain; supersede older queued frames for lowest latency.
                videoQueue.Clear();
                videoQueue.Enqueue((packet, true));
            }
            else
            {
                if (videoQueue.Count >= MaxVideoQueueDepth)
                {
                    // Never drop an older queued P-frame while sending a newer P-frame that depends on it.
                    return false;
                }
                videoQueue.Enqueue((packet, false));
            }
        }
        sendSignal.Release();
        return true;
    }

    public void StartSendLoop(CancellationToken ct)
    {
        sendTask = Task.Run(() => SendLoopAsync(ct), ct);
    }

    async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await sendSignal.WaitAsync(ct);

                // Drain all pending control messages first so RTT pong & state updates never wait behind video.
                while (controlOutbox.Reader.TryRead(out var json))
                {
                    if (socket.State != WebSocketState.Open) return;
                    var utf8 = Encoding.UTF8.GetBytes(json);
                    await socket.SendAsync(utf8, WebSocketMessageType.Text, true, ct);
                }

                // Drain low-latency audio frames ahead of large video keyframes.
                while (audioOutbox.Reader.TryRead(out var audio))
                {
                    if (socket.State != WebSocketState.Open) return;
                    await socket.SendAsync(audio, WebSocketMessageType.Binary, true, ct);
                }

                byte[]? video = null;
                lock (videoGate)
                {
                    if (videoQueue.Count > 0)
                        video = videoQueue.Dequeue().Packet;
                }
                if (video != null && socket.State == WebSocketState.Open)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await socket.SendAsync(video, WebSocketMessageType.Binary, true, ct);
                    int elapsedMs = (int)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Volatile.Write(ref lastVideoSendMs, elapsedMs);
                }
            }
        }
        catch { }
    }

    public async Task<string?> ReceiveControlAsync(CancellationToken ct)
    {
        recvStream.SetLength(0);
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var res = await socket.ReceiveAsync(recvBuf, ct);
                if (res.MessageType == WebSocketMessageType.Close) return null;
                if (res.MessageType != WebSocketMessageType.Text) continue;
                recvStream.Write(recvBuf, 0, res.Count);
                if (recvStream.Length > 6 * 1024 * 1024)
                {
                    recvStream.SetLength(0);
                    continue;
                }
                if (!res.EndOfMessage) continue;
                string json = Encoding.UTF8.GetString(recvStream.GetBuffer(), 0, (int)recvStream.Length);
                recvStream.SetLength(0);
                return json;
            }
        }
        catch { }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        controlOutbox.Writer.TryComplete();
        audioOutbox.Writer.TryComplete();
        try { sendSignal.Release(); } catch { }
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(400);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "session_end", closeCts.Token);
            }
        }
        catch { }
        try { await sendTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        try { socket.Dispose(); } catch { }
        try { sendSignal.Dispose(); } catch { }
        recvStream.Dispose();
        try { onDispose?.Invoke(); } catch { }
    }
}
