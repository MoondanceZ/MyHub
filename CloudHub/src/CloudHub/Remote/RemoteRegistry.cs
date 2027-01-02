using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace CloudHub.Remote;

public sealed class RegisteredRemoteHost
{
    public required string HostId { get; init; }
    public string HostName { get; set; } = "";
    public bool AllowRemoteControl { get; set; } = true;
    public string MonitorsJson { get; set; } = "[]";
    public string[] LanIps { get; set; } = [];
    public required WebSocket Socket { get; init; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;

    public async Task<bool> SendJsonAsync(string json, CancellationToken ct)
    {
        if (Socket.State != WebSocketState.Open) return false;
        var bytes = Encoding.UTF8.GetBytes(json);
        await SendLock.WaitAsync(ct);
        try
        {
            if (Socket.State != WebSocketState.Open) return false;
            await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SendLock.Release();
        }
    }
}

public sealed class RemoteSessionRoom
{
    public required string SessionId { get; init; }
    public required string HostId { get; init; }
    public required string HostName { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public string Kind { get; init; } = "desktop"; // "desktop" | "control"
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    public readonly object Gate = new();
    public WebSocket? HostSocket;
    public WebSocket? ClientSocket;
    public readonly SemaphoreSlim HostSendLock = new(1, 1);
    public readonly SemaphoreSlim ClientSendLock = new(1, 1);
    public readonly Queue<string> PendingForHost = new();
    public readonly Queue<string> PendingForClient = new();
    public bool RelayActive;
    public bool P2pEstablished;
    public long RelayBytesHostToClient;
    public long RelayBytesClientToHost;
    public DateTimeOffset? EndedAt;

    // Continuous token bucket for host->client video frames in relay mode (never throttles control/audio or client->host)
    public long BucketTickMs;
    public double BucketTokensBytes = double.NaN;

    // Lightweight 1-second throughput stats for admin overview readout only (never used for pacing)
    public long WindowTickMs;
    public long WindowBytes;
    public long LastRateTickMs;
    public long LastRateBytes;

    // Per-direction decoupled send pipelines (priority control/audio ahead of video)
    internal RelaySendPipeline? HostToClientPipe;
    internal RelaySendPipeline? ClientToHostPipe;

    public string EffectiveMode =>
        Kind == "control"
            ? "control"
            : P2pEstablished
                ? "p2p"
                : Volatile.Read(ref RelayActive)
                    ? "relay"
                    : "handshake";
}

internal readonly record struct RelayQueuedFrame(
    WebSocketMessageType MessageType,
    byte[] Buffer,
    int Length,
    bool IsVideo);

internal sealed class RelaySendPipeline : IAsyncDisposable
{
    private readonly RemoteSessionRoom _room;
    private readonly bool _fromHost;
    private readonly WebSocket _target;
    private readonly SemaphoreSlim _targetLock;
    private readonly Func<RemoteSessionRoom, int, int> _computeVideoPaceDelayMs;
    private readonly Channel<RelayQueuedFrame> _priorityCh = Channel.CreateBounded<RelayQueuedFrame>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<RelayQueuedFrame> _videoCh = Channel.CreateBounded<RelayQueuedFrame>(
        new BoundedChannelOptions(24) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private int _disposed;

    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
    private int _faulted;

    public RelaySendPipeline(
        RemoteSessionRoom room,
        bool fromHost,
        WebSocket target,
        SemaphoreSlim targetLock,
        Func<RemoteSessionRoom, int, int> computeVideoPaceDelayMs)
    {
        _room = room;
        _fromHost = fromHost;
        _target = target;
        _targetLock = targetLock;
        _computeVideoPaceDelayMs = computeVideoPaceDelayMs;
        _pumpTask = Task.Run(PumpAsync);
    }

    public async ValueTask<bool> EnqueueAsync(WebSocketMessageType type, ReadOnlyMemory<byte> payload, bool isVideo, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _faulted) != 0 || _target.State != WebSocketState.Open)
            return false;

        int len = payload.Length;
        byte[] rented = len > 0 ? ArrayPool<byte>.Shared.Rent(len) : Array.Empty<byte>();
        if (len > 0) payload.Span.CopyTo(rented);

        var frame = new RelayQueuedFrame(type, rented, len, isVideo);
        var ch = isVideo ? _videoCh : _priorityCh;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            await ch.Writer.WriteAsync(frame, linked.Token);
            _signal.Release();
            return true;
        }
        catch
        {
            if (rented.Length > 0) ArrayPool<byte>.Shared.Return(rented);
            return false;
        }
    }

    private async Task PumpAsync()
    {
        var token = _cts.Token;
        long nextVideoSendAt = 0;
        try
        {
            while (!token.IsCancellationRequested && _target.State == WebSocketState.Open)
            {
                // 1. Always drain ALL high-priority frames (control / audio / text) before any video frame.
                if (_priorityCh.Reader.TryRead(out var pri))
                {
                    await SendAndReturnAsync(pri, token);
                    continue;
                }

                // 2. If a video frame is ready, check smooth token-bucket pacing without blocking priority traffic.
                if (_videoCh.Reader.TryPeek(out _))
                {
                    long now = Environment.TickCount64;
                    if (nextVideoSendAt > now)
                    {
                        int waitMs = (int)Math.Min(nextVideoSendAt - now, 25);
                        try { await _signal.WaitAsync(waitMs, token); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    if (_videoCh.Reader.TryRead(out var vid))
                    {
                        int delayMs = _fromHost ? _computeVideoPaceDelayMs(_room, vid.Length) : 0;
                        if (delayMs > 0)
                            nextVideoSendAt = Environment.TickCount64 + delayMs;
                        await SendAndReturnAsync(vid, token);
                        continue;
                    }
                }

                await _signal.WaitAsync(token);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            Volatile.Write(ref _faulted, 1);
        }
        finally
        {
            DrainAndReturn(_priorityCh);
            DrainAndReturn(_videoCh);
        }
    }

    private async Task SendAndReturnAsync(RelayQueuedFrame frame, CancellationToken ct)
    {
        try
        {
            bool ok = await RemoteRegistry.SendSocketAsync(
                _target, _targetLock, frame.MessageType, new ReadOnlyMemory<byte>(frame.Buffer, 0, frame.Length), ct);
            if (!ok) Volatile.Write(ref _faulted, 1);
        }
        finally
        {
            if (frame.Buffer.Length > 0) ArrayPool<byte>.Shared.Return(frame.Buffer);
        }
    }

    private static void DrainAndReturn(Channel<RelayQueuedFrame> ch)
    {
        while (ch.Reader.TryRead(out var f))
        {
            if (f.Buffer.Length > 0) ArrayPool<byte>.Shared.Return(f.Buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _priorityCh.Writer.TryComplete();
        _videoCh.Writer.TryComplete();
        _cts.Cancel();
        try { await _pumpTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        _cts.Dispose();
        _signal.Dispose();
    }
}

public sealed record RecentRemoteSession(
    string SessionId,
    string HostId,
    string HostName,
    string DeviceName,
    string Kind,
    string Mode,
    long RelayBytes,
    string StartedAt,
    string? EndedAt,
    bool Active);

public sealed class RemoteRegistry
{
    private readonly ConcurrentDictionary<string, RegisteredRemoteHost> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RemoteSessionRoom> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pendingPairRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _historyLock = new();
    private readonly LinkedList<RecentRemoteSession> _recentEnded = new();
    private const int MaxRecentHistory = 20;

    public int MaxRelayKbps { get; }
    public string[] ExtraStunServers { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    public RemoteRegistry(IConfiguration config)
    {
        var rawKbps = Environment.GetEnvironmentVariable("CLOUDHUB_RELAY_MAX_KBPS")
            ?? config["CloudHub:RelayMaxKbps"];
        MaxRelayKbps = int.TryParse(rawKbps, out var kbps) ? Math.Clamp(kbps, 500, 50000) : 4500;

        var rawStun = Environment.GetEnvironmentVariable("CLOUDHUB_STUN_SERVERS")
            ?? config["CloudHub:StunServers"];
        ExtraStunServers = string.IsNullOrWhiteSpace(rawStun)
            ? ["stun.miwifi.com:3478", "stun.cloudflare.com:3478"]
            : rawStun.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public void RegisterHost(RegisteredRemoteHost host)
    {
        _hosts.AddOrUpdate(host.HostId, host, (key, old) =>
        {
            if (!ReferenceEquals(old.Socket, host.Socket))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (old.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        {
                            using var cts = new CancellationTokenSource(500);
                            await old.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced", cts.Token);
                        }
                    }
                    catch { }
                });
            }
            return host;
        });
    }

    public void UnregisterHost(string hostId, WebSocket socket)
    {
        if (_hosts.TryGetValue(hostId, out var current) && ReferenceEquals(current.Socket, socket))
        {
            _hosts.TryRemove(new KeyValuePair<string, RegisteredRemoteHost>(hostId, current));
        }
    }

    public RegisteredRemoteHost? GetHost(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return null;
        if (_hosts.TryGetValue(hostId.Trim(), out var host) && host.Socket.State == WebSocketState.Open)
        {
            return host;
        }
        return null;
    }

    public int OnlineHostCount => _hosts.Values.Count(h => h.Socket.State == WebSocketState.Open);

    public int ActiveDesktopSessionCount =>
        _sessions.Values.Count(s => s.Kind != "control");

    public int ActiveControlSessionCount =>
        _sessions.Values.Count(s => s.Kind == "control");

    public double GetLiveRelayKbps()
    {
        long now = Environment.TickCount64;
        long totalBytesPerSec = 0;
        foreach (var room in _sessions.Values)
        {
            lock (room.Gate)
            {
                if (now - room.WindowTickMs <= 1500)
                {
                    totalBytesPerSec += room.WindowBytes;
                }
                else if (now - room.LastRateTickMs <= 2000)
                {
                    totalBytesPerSec += room.LastRateBytes;
                }
            }
        }
        return Math.Round(totalBytesPerSec * 8.0 / 1000.0, 1);
    }

    public object[] ListHostSummaries()
    {
        PruneExpiredSessions();
        return _hosts.Values
            .Where(h => h.Socket.State == WebSocketState.Open)
            .OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
            .Select(h =>
            {
                JsonNode? monitorsNode = null;
                try { monitorsNode = JsonNode.Parse(h.MonitorsJson); } catch { }
                var hostSessions = _sessions.Values.Where(s => s.HostId.Equals(h.HostId, StringComparison.OrdinalIgnoreCase)).ToArray();
                return (object)new
                {
                    hostId = h.HostId,
                    name = h.HostName,
                    allowRemoteControl = h.AllowRemoteControl,
                    lanIps = h.LanIps,
                    monitors = monitorsNode ?? new JsonArray(),
                    connectedAt = h.ConnectedAt.ToString("O"),
                    lastSeenAt = h.LastSeenAt.ToString("O"),
                    activeSessions = hostSessions.Length,
                    activeDesktopSessions = hostSessions.Count(s => s.Kind != "control"),
                    activeControlSessions = hostSessions.Count(s => s.Kind == "control")
                };
            })
            .ToArray();
    }

    public RecentRemoteSession[] ListRecentSessions()
    {
        PruneExpiredSessions();
        var active = _sessions.Values
            .OrderByDescending(s => s.CreatedAt)
            .Select(s =>
            {
                lock (s.Gate)
                {
                    return new RecentRemoteSession(
                        s.SessionId,
                        s.HostId,
                        s.HostName,
                        s.DeviceName,
                        s.Kind,
                        s.EffectiveMode,
                        s.RelayBytesHostToClient + s.RelayBytesClientToHost,
                        s.CreatedAt.ToString("O"),
                        null,
                        true);
                }
            })
            .ToList();

        lock (_historyLock)
        {
            foreach (var item in _recentEnded)
            {
                if (active.Count >= MaxRecentHistory) break;
                active.Add(item);
            }
        }

        return active.ToArray();
    }

    public async Task<JsonObject?> RequestCloudPairAsync(
        RegisteredRemoteHost host,
        string pin,
        string deviceId,
        string deviceName,
        CancellationToken ct)
    {
        var reqId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPairRequests[reqId] = tcs;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "cloud_pair_request",
                reqId,
                pin,
                deviceId,
                deviceName
            });
            if (!await host.SendJsonAsync(payload, ct))
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pendingPairRequests.TryRemove(reqId, out _);
        }
    }

    public void CompleteCloudPairResponse(string reqId, JsonObject response)
    {
        if (string.IsNullOrWhiteSpace(reqId)) return;
        if (_pendingPairRequests.TryRemove(reqId.Trim(), out var tcs))
        {
            tcs.TrySetResult(response);
        }
    }

    public RemoteSessionRoom CreateSession(string hostId, string hostName, string deviceId, string deviceName, string? kind = "desktop")
    {
        PruneExpiredSessions();
        var normalizedKind = string.Equals(kind?.Trim(), "control", StringComparison.OrdinalIgnoreCase)
            ? "control"
            : "desktop";
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var room = new RemoteSessionRoom
        {
            SessionId = sessionId,
            HostId = hostId,
            HostName = string.IsNullOrWhiteSpace(hostName) ? "DeskHub" : hostName,
            DeviceId = deviceId,
            DeviceName = deviceName,
            Kind = normalizedKind
        };
        _sessions[sessionId] = room;
        return room;
    }

    public RemoteSessionRoom? GetSession(string sessionId) =>
        string.IsNullOrWhiteSpace(sessionId) ? null : (_sessions.TryGetValue(sessionId.Trim(), out var r) ? r : null);

    public async Task<(bool Ok, List<string> Buffered, bool PeerPresent)> AttachPeerAsync(
        RemoteSessionRoom room,
        bool isHost,
        WebSocket socket,
        CancellationToken ct)
    {
        List<string> buffered = [];
        WebSocket? peer;
        SemaphoreSlim peerLock;
        bool peerPresent;

        lock (room.Gate)
        {
            if (isHost)
            {
                if (room.HostSocket != null && room.HostSocket.State == WebSocketState.Open)
                    return (false, buffered, false);
                room.HostSocket = socket;
                while (room.PendingForHost.Count > 0) buffered.Add(room.PendingForHost.Dequeue());
                peer = room.ClientSocket;
                peerLock = room.ClientSendLock;
            }
            else
            {
                if (room.ClientSocket != null && room.ClientSocket.State == WebSocketState.Open)
                    return (false, buffered, false);
                room.ClientSocket = socket;
                while (room.PendingForClient.Count > 0) buffered.Add(room.PendingForClient.Dequeue());
                peer = room.HostSocket;
                peerLock = room.HostSendLock;
            }
            peerPresent = peer != null && peer.State == WebSocketState.Open;
        }

        if (peerPresent && peer != null)
        {
            var joinedMsg = JsonSerializer.Serialize(new { type = "peer_joined", role = isHost ? "host" : "client" });
            await SendSocketAsync(peer, peerLock, WebSocketMessageType.Text, Encoding.UTF8.GetBytes(joinedMsg), ct);
        }

        return (true, buffered, peerPresent);
    }

    public async Task ForwardSignalingAsync(RemoteSessionRoom room, bool fromHost, string text, CancellationToken ct)
    {
        WebSocket? target;
        SemaphoreSlim targetLock;
        lock (room.Gate)
        {
            target = fromHost ? room.ClientSocket : room.HostSocket;
            targetLock = fromHost ? room.ClientSendLock : room.HostSendLock;
            if (target == null || target.State != WebSocketState.Open)
            {
                var q = fromHost ? room.PendingForClient : room.PendingForHost;
                if (q.Count < 32) q.Enqueue(text);
                return;
            }
        }
        await SendSocketAsync(target, targetLock, WebSocketMessageType.Text, Encoding.UTF8.GetBytes(text), ct);
    }

    public void MarkP2pEstablished(RemoteSessionRoom room)
    {
        lock (room.Gate)
        {
            room.P2pEstablished = true;
        }
    }

    public async Task ActivateRelayAsync(RemoteSessionRoom room, CancellationToken ct)
    {
        WebSocket? hostWs;
        WebSocket? clientWs;
        lock (room.Gate)
        {
            if (Volatile.Read(ref room.RelayActive)) return;
            Volatile.Write(ref room.RelayActive, true);
            hostWs = room.HostSocket;
            clientWs = room.ClientSocket;
        }

        var msg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "relay_active",
            maxBitrateKbps = MaxRelayKbps,
            kind = room.Kind
        }));

        if (hostWs is { State: WebSocketState.Open })
            await SendSocketAsync(hostWs, room.HostSendLock, WebSocketMessageType.Text, msg, ct);
        if (clientWs is { State: WebSocketState.Open })
            await SendSocketAsync(clientWs, room.ClientSendLock, WebSocketMessageType.Text, msg, ct);
    }

    private static bool IsRelayVideoEnvelope(ReadOnlySpan<byte> payload, string roomKind, WebSocketMessageType messageType)
    {
        if (messageType != WebSocketMessageType.Binary || roomKind == "control")
            return false;
        // Relay E2EE envelope layout (WanProtocol.EncodeRelayEnvelope):
        // [0..3]=sessionTag (random uint32), [4]=channel (1=Control, 2=Video, 3=Voice, 4=Audio, 5=File),
        // [5..12]=seqNonce, [13..]=ciphertext + 16B Poly1305 tag (min total 29 bytes).
        if (payload.Length >= 29 && payload[4] is 1 or 4)
            return false;
        return true;
    }

    private int ComputeVideoTokenBucketDelayMs(RemoteSessionRoom room, int payloadLen)
    {
        if (payloadLen <= 0 || MaxRelayKbps <= 0) return 0;
        double bytesPerSec = MaxRelayKbps * 1000.0 / 8.0 * 1.5;
        double burstCap = Math.Max(320.0 * 1024.0, bytesPerSec * 0.45);
        double maxDebt = bytesPerSec * 0.15;

        lock (room.Gate)
        {
            long now = Environment.TickCount64;
            if (double.IsNaN(room.BucketTokensBytes) || room.BucketTickMs == 0)
            {
                room.BucketTickMs = now;
                room.BucketTokensBytes = burstCap;
            }
            else
            {
                long elapsedMs = Math.Max(0L, now - room.BucketTickMs);
                room.BucketTickMs = now;
                room.BucketTokensBytes = Math.Min(burstCap, room.BucketTokensBytes + elapsedMs * bytesPerSec / 1000.0);
            }

            room.BucketTokensBytes -= payloadLen;
            if (room.BucketTokensBytes >= 0) return 0;

            double deficit = -room.BucketTokensBytes;
            if (deficit > maxDebt)
                room.BucketTokensBytes = -maxDebt;
            return (int)Math.Clamp(Math.Ceiling(deficit * 1000.0 / bytesPerSec), 1, 60);
        }
    }

    public async Task ForwardRelayFrameAsync(
        RemoteSessionRoom room,
        bool fromHost,
        WebSocketMessageType messageType,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        bool isVideo = fromHost && IsRelayVideoEnvelope(payload.Span, room.Kind, messageType);
        RelaySendPipeline? pipe;
        WebSocket? target;
        SemaphoreSlim targetLock;
        lock (room.Gate)
        {
            target = fromHost ? room.ClientSocket : room.HostSocket;
            targetLock = fromHost ? room.ClientSendLock : room.HostSendLock;

            long now = Environment.TickCount64;
            if (room.WindowTickMs == 0 || now - room.WindowTickMs >= 1000)
            {
                room.LastRateTickMs = room.WindowTickMs;
                room.LastRateBytes = room.WindowBytes;
                room.WindowTickMs = now;
                room.WindowBytes = 0;
            }
            room.WindowBytes += payload.Length;

            if (fromHost)
                room.RelayBytesHostToClient += payload.Length;
            else
                room.RelayBytesClientToHost += payload.Length;

            if (target == null || target.State != WebSocketState.Open) return;

            pipe = fromHost ? room.HostToClientPipe : room.ClientToHostPipe;
            if (pipe == null || pipe.IsFaulted)
            {
                pipe = new RelaySendPipeline(room, fromHost, target, targetLock, ComputeVideoTokenBucketDelayMs);
                if (fromHost) room.HostToClientPipe = pipe;
                else room.ClientToHostPipe = pipe;
            }
        }

        await pipe.EnqueueAsync(messageType, payload, isVideo, ct);
    }

    public async Task DetachPeerAsync(RemoteSessionRoom room, bool isHost, WebSocket socket)
    {
        WebSocket? peer = null;
        SemaphoreSlim? peerLock = null;
        RelaySendPipeline? oldPipe1 = null;
        RelaySendPipeline? oldPipe2 = null;
        bool removeRoom = false;

        lock (room.Gate)
        {
            if (isHost && ReferenceEquals(room.HostSocket, socket))
            {
                room.HostSocket = null;
                peer = room.ClientSocket;
                peerLock = room.ClientSendLock;
                oldPipe1 = room.ClientToHostPipe;
                room.ClientToHostPipe = null;
            }
            else if (!isHost && ReferenceEquals(room.ClientSocket, socket))
            {
                room.ClientSocket = null;
                peer = room.HostSocket;
                peerLock = room.HostSendLock;
                oldPipe1 = room.HostToClientPipe;
                room.HostToClientPipe = null;
            }

            if (room.HostSocket == null && room.ClientSocket == null)
            {
                removeRoom = true;
                room.EndedAt ??= DateTimeOffset.UtcNow;
                oldPipe2 = room.HostToClientPipe ?? room.ClientToHostPipe;
                room.HostToClientPipe = null;
                room.ClientToHostPipe = null;
            }
        }

        if (oldPipe1 != null) await oldPipe1.DisposeAsync();
        if (oldPipe2 != null && !ReferenceEquals(oldPipe2, oldPipe1)) await oldPipe2.DisposeAsync();

        if (peer is { State: WebSocketState.Open } && peerLock != null)
        {
            try
            {
                using var cts = new CancellationTokenSource(500);
                var bye = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "peer_left", role = isHost ? "host" : "client" }));
                await SendSocketAsync(peer, peerLock, WebSocketMessageType.Text, bye, cts.Token);
            }
            catch { }
        }

        if (removeRoom && _sessions.TryRemove(room.SessionId, out var removed))
        {
            RecordEndedSession(removed);
        }
    }

    private void RecordEndedSession(RemoteSessionRoom room)
    {
        RecentRemoteSession summary;
        lock (room.Gate)
        {
            summary = new RecentRemoteSession(
                room.SessionId,
                room.HostId,
                room.HostName,
                room.DeviceName,
                room.Kind,
                room.EffectiveMode,
                room.RelayBytesHostToClient + room.RelayBytesClientToHost,
                room.CreatedAt.ToString("O"),
                (room.EndedAt ?? DateTimeOffset.UtcNow).ToString("O"),
                false);
        }

        lock (_historyLock)
        {
            _recentEnded.AddFirst(summary);
            while (_recentEnded.Count > MaxRecentHistory)
                _recentEnded.RemoveLast();
        }
    }

    private void PruneExpiredSessions()
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-45);
        foreach (var kv in _sessions)
        {
            var r = kv.Value;
            bool shouldRemove;
            lock (r.Gate)
            {
                bool idle = r.HostSocket == null && r.ClientSocket == null && r.CreatedAt < cutoff;
                bool incomplete = (r.HostSocket == null || r.ClientSocket == null) && r.CreatedAt < cutoff;
                shouldRemove = idle || incomplete;
                if (shouldRemove) r.EndedAt ??= DateTimeOffset.UtcNow;
            }
            if (shouldRemove && _sessions.TryRemove(kv.Key, out var removed))
            {
                RecordEndedSession(removed);
            }
        }
    }

    public static async Task<bool> SendSocketAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        WebSocketMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return false;
        await sendLock.WaitAsync(ct);
        try
        {
            if (socket.State != WebSocketState.Open) return false;
            await socket.SendAsync(payload, type, true, ct);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            sendLock.Release();
        }
    }
}
