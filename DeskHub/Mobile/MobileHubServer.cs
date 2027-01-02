using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DeskHub.Assistant;
using DeskHub.Monitoring;
using DeskHub.Net;
using DeskHub.Sessions;

namespace DeskHub.Mobile;

internal sealed class MobileHubServer : IDisposable
{
    internal const int DiscoveryPort = 48766;
    const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    static readonly string AppVersion = typeof(MobileHubServer).Assembly.GetName().Version?.ToString(3) ?? "0.29.0";

    readonly MobileHubConfig config;
    readonly BridgeHost voice;
    readonly Telemetry telemetry;
    readonly SessionMonitor sessions;
    readonly UnifiedPortGateway? gateway;
    readonly Clipboard.ClipboardService? clipboard;
    readonly RemoteDesktopService remoteDesktop;
    readonly WanRelayClient wanRelay;
    readonly Action<Action> post;
    readonly bool testing;
    readonly CancellationTokenSource cts = new();
    readonly object gate = new();
    readonly Dictionary<string, Func<TcpClient, NetworkStream, TrustedMobileDevice, CancellationToken, Task>> wsRoutes =
        new(StringComparer.OrdinalIgnoreCase);

    readonly ConcurrentDictionary<string, WsClient> clients = new();
    readonly List<MobileTransferItem> transfers = [];
    readonly Dictionary<string, MobileTransferItem> transferIndex = new(StringComparer.OrdinalIgnoreCase);
    readonly List<ActiveTransfer> activeTransfers = [];
    readonly Dictionary<string, BatchTracker> batches = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, CancellationTokenSource> transferCts = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> canceledTransferIds = new(StringComparer.OrdinalIgnoreCase);
    readonly List<ClipboardRecord> clipboardHistory = [];
    long lastTransferUiNotify;

    internal sealed record ClipboardRecord(string Source, string Text, long Timestamp, string DeviceName = "");
    internal sealed record MobileDeviceInfo(string Id, string Name, string Ip, bool Online, bool IsCloud = false);

    internal sealed class ActiveTransfer
    {
        public string Id { get; init; } = "";
        public string Direction { get; init; } = "phone_to_pc";
        public string Name { get; init; } = "";
        public string Source { get; init; } = "file";
        public string LocalPath { get; set; } = "";
        public string DeviceId { get; init; } = "";
        public string DeviceName { get; init; } = "";
        public long Size { get; init; }
        public long Transferred { get; set; }
        public double BytesPerSec { get; set; }
        public string Status { get; set; } = "transferring";
        public long UpdatedAt { get; set; }
        public double Fraction => Size <= 0 ? (Status == "done" ? 1 : 0) : Math.Clamp(Transferred / (double)Size, 0, 1);
    }

    sealed class BatchTracker
    {
        public int Total;
        public int Completed;
        public long TotalBytes;
        public string FirstName = "";
        public bool StartNotified;
        public bool EndNotified;
    }

    TcpListener? httpListener;
    UdpClient? udpListener;
    string currentPairToken = MobileHubStore.NewToken(12);
    string currentPairPin = MobileHubStore.NewPin();
    long pairGeneratedAt = Environment.TickCount64;

    uint lastClipSeq;
    string lastClipText = "";
    string lastClipSource = "pc";
    string lastClipImageSig = "";
    long lastTelemetryPush;
    bool mobileAutoMicEnabled = true;
    int lastBroadcastVolume = -1;
    bool lastBroadcastMuted;
    bool lastMediaPlaying;
    bool mediaStateInitialized;
    string lastDisplayMode = "";
    long lastDisplayCheckMs;

    // In-memory multi-turn AI voice dialogue for MobileHub
    readonly SemaphoreSlim assistantLock = new(1, 1);
    readonly SemaphoreSlim mediaLoopSignal = new(0, 1);
    AssistantProbe.TextDialogue? assistantDialogue;
    string assistantSignature = "";

    internal event Action? Changed;
    internal event Action<string, string, bool>? TransferNotified;

    internal int Port => gateway?.Port ?? voice.Port;
    internal string HostId => config.HostId;
    internal string MachineName => Environment.MachineName;
    internal string PairPin => currentPairPin;
    internal string PairToken => currentPairToken;
    internal string DownloadDir => config.DownloadDir;
    internal bool AllowRemoteControl => config.AllowRemoteControl;
    internal bool LanDiscoveryEnabled { get { lock (gate) return config.LanDiscoveryEnabled; } }
    internal bool RelayEnabled { get { lock (gate) return config.RelayEnabled; } }
    internal string RelayUrl { get { lock (gate) return config.RelayUrl; } }
    internal string RelayToken { get { lock (gate) return config.RelayToken; } }
    internal int RelayUdpPort { get { lock (gate) return config.RelayUdpPort > 0 ? config.RelayUdpPort : 8096; } }
    internal bool RelayConnected => wanRelay.Connected;
    internal string RelayStatus => wanRelay.StatusText;
    internal int ConnectedCount => OnlineDevices.Length;
    internal int OnlineCloudCount => OnlineDevices.Count(d => d.IsCloud);
    internal MobileDeviceInfo[] OnlineDevices
    {
        get
        {
            Dictionary<string, MobileDeviceInfo> map = new(StringComparer.OrdinalIgnoreCase);
            foreach (var c in clients.Values)
            {
                var info = new MobileDeviceInfo(c.DeviceId, string.IsNullOrWhiteSpace(c.DeviceName) ? "手机设备" : c.DeviceName, c.RemoteIp, true, c.IsCloud);
                if (!map.TryGetValue(c.DeviceId, out var existing) || (existing.IsCloud && !c.IsCloud))
                    map[c.DeviceId] = info;
            }
            return [.. map.Values];
        }
    }
    internal MobileDeviceInfo[] KnownDevices
    {
        get
        {
            var onlineMap = OnlineDevices.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
            List<MobileDeviceInfo> list = [.. onlineMap.Values];
            lock (gate)
            {
                foreach (var td in config.TrustedDevices)
                {
                    if (!onlineMap.ContainsKey(td.Id))
                        list.Add(new MobileDeviceInfo(td.Id, string.IsNullOrWhiteSpace(td.Name) ? "已配对手机" : td.Name, "", false));
                }
            }
            return [.. list];
        }
    }
    internal int TrustedCount { get { lock (gate) return config.TrustedDevices.Count; } }
    internal bool Listening { get; private set; }
    internal string? Error { get; private set; }
    internal MobileTransferItem[] RecentTransfers { get { lock (gate) return [.. transfers]; } }
    internal ClipboardRecord[] ClipboardHistory
    {
        get
        {
            if (clipboard != null)
            {
                return [.. clipboard.Entries
                    .OrderByDescending(e => e.LastSeenAt)
                    .Take(5)
                    .Select(e => new ClipboardRecord(e.Source, e.IsImage ? $"[图片] {e.Preview}" : e.Text, e.LastSeenAt, e.DeviceName))];
            }
            lock (gate) return [.. clipboardHistory];
        }
    }
    internal ClipboardRecord? LatestClipboard
    {
        get
        {
            var list = ClipboardHistory;
            return list.Length > 0 ? list[0] : null;
        }
    }
    internal ActiveTransfer[] ActiveTransfers
    {
        get
        {
            long now = Environment.TickCount64;
            lock (gate)
            {
                activeTransfers.RemoveAll(a =>
                    (a.Status is "done" or "failed" && now - a.UpdatedAt > 15_000) ||
                    (a.Status == "canceled" && now - a.UpdatedAt > 6_000));
                return [.. activeTransfers];
            }
        }
    }

    sealed class CloudDownloadSession(string txId, string fileId, CancellationTokenSource cts)
    {
        public readonly string TxId = txId;
        public readonly string FileId = fileId;
        public readonly CancellationTokenSource Cts = cts;
        public readonly SemaphoreSlim WindowSignal = new(0, int.MaxValue);
        public long AckedSeq;
    }

    sealed class CloudUploadSession(
        string txId,
        ActiveTransfer active,
        BatchTracker tracker,
        string batchId,
        string destPath,
        string mime,
        string source,
        long size,
        FileStream stream,
        CancellationTokenSource cts)
    {
        public readonly string TxId = txId;
        public readonly ActiveTransfer Active = active;
        public readonly BatchTracker Tracker = tracker;
        public readonly string BatchId = batchId;
        public readonly string DestPath = destPath;
        public readonly string Mime = mime;
        public readonly string Source = source;
        public readonly long Size = size;
        public readonly FileStream Stream = stream;
        public readonly CancellationTokenSource Cts = cts;
        public readonly System.Diagnostics.Stopwatch Sw = System.Diagnostics.Stopwatch.StartNew();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly TaskCompletionSource AllReceivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public uint ExpectedSeq = 1;
        public long Received;
        public int ChunksSinceAck;
        public bool Finalized;
    }

    const int CloudFileChunkSize = 64 * 1024;
    const int CloudFileWindowChunks = 8;

    sealed class WsClient(
        string id,
        string deviceId,
        string deviceName,
        string remoteIp,
        WebSocket? socket,
        Func<string, CancellationToken, Task>? customSend = null,
        bool isCloud = false,
        Func<byte[], CancellationToken, Task>? customSendFile = null)
    {
        internal readonly string Id = id;
        internal readonly string DeviceId = deviceId;
        internal readonly string DeviceName = deviceName;
        internal readonly string RemoteIp = remoteIp;
        internal readonly WebSocket? Socket = socket;
        internal readonly Func<string, CancellationToken, Task>? CustomSend = customSend;
        internal readonly Func<byte[], CancellationToken, Task>? CustomSendFile = customSendFile;
        internal readonly bool IsCloud = isCloud;
        internal volatile bool Foreground = true;
        internal volatile bool WantTelemetry = true;
        internal BridgeServer.VoiceWsSession? CloudVoice;
        internal readonly ConcurrentDictionary<string, CloudDownloadSession> CloudDownloads = new(StringComparer.Ordinal);
        internal readonly ConcurrentDictionary<string, CloudUploadSession> CloudUploads = new(StringComparer.Ordinal);
        internal readonly Channel<string> Outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
    }

    internal MobileHubServer(
        BridgeHost voice,
        Telemetry telemetry,
        SessionMonitor sessions,
        Action<Action> post,
        bool testing,
        UnifiedPortGateway? gateway = null,
        Clipboard.ClipboardService? clipboard = null)
    {
        this.voice = voice;
        this.telemetry = telemetry;
        this.sessions = sessions;
        this.gateway = gateway;
        this.clipboard = clipboard;
        remoteDesktop = new RemoteDesktopService(testing);
        this.post = post;
        this.testing = testing;
        config = MobileHubStore.Load(testing);
        if (gateway != null && config.Port != gateway.Port)
        {
            config.Port = gateway.Port;
            if (!testing) MobileHubStore.Save(config);
        }

        // Extensible WebSocket route table on unified port :8765
        RegisterWebSocketRoute("/ws", ServeWebSocketAsync);
        RegisterWebSocketRoute("/ws/desktop", ServeDesktopWebSocketAsync);
        RegisterWebSocketRoute("/ws/voice", ServeVoiceWebSocketAsync);
        wanRelay = new WanRelayClient(
            getConfig: () =>
            {
                lock (gate) return (config.RelayEnabled, config.RelayUrl, config.RelayToken, config.RelayUdpPort > 0 ? config.RelayUdpPort : 8096);
            },
            getHostId: () => config.HostId,
            getHostName: () => MachineName,
            getAllowRemoteControl: () => config.AllowRemoteControl,
            getMonitors: () => remoteDesktop.GetMonitors(),
            findTrustedDeviceById: FindTrustedDeviceById,
            tryCloudPairWithPin: TryCloudPairWithPin,
            remoteDesktop: remoteDesktop,
            serveControlTunnel: ServeWanControlClientAsync,
            testing: testing);
        wanRelay.Changed += NotifyUi;
        foreach (var item in MobileHubStore.LoadTransfers(testing))
        {
            transfers.Add(item);
            transferIndex[item.Id] = item;
        }
        if (clipboard == null)
        {
            foreach (var clip in MobileHubStore.LoadClipboard(testing))
            {
                clipboardHistory.Add(new ClipboardRecord(clip.Source, clip.Text, clip.Timestamp, clip.DeviceName));
            }
            if (clipboardHistory.Count > 0) lastClipText = clipboardHistory[0].Text;
        }
        else if (clipboard.Entries.FirstOrDefault(e => e.IsText) is { } firstText)
        {
            lastClipText = firstText.Text;
        }
        lastClipSeq = testing ? 0 : PcControlService.ClipboardSequence();

        sessions.Changed += OnSessionsChanged;
        sessions.Alerted += OnSessionsAlerted;
        telemetry.Changed += OnTelemetryChanged;
        voice.Changed += OnVoiceChanged;
        voice.MobileCaptureRequested += OnMobileCaptureRequested;
        if (clipboard != null)
        {
            clipboard.PcTextCaptured += OnUnifiedPcTextCaptured;
            clipboard.PcImageCaptured += OnUnifiedPcImageCaptured;
        }

        if (!testing)
        {
            Directory.CreateDirectory(config.DownloadDir);
            if (clipboard == null)
            {
                var (initClip, _, _) = PcControlService.ReadClipboard();
                if (!string.IsNullOrWhiteSpace(initClip))
                {
                    lastClipText = initClip;
                    RecordClipboard("pc", initClip, notify: false);
                }
            }
            StartServer();
            wanRelay.StartOrRestart();
        }
    }

    internal void RegisterWebSocketRoute(
        string path,
        Func<TcpClient, NetworkStream, TrustedMobileDevice, CancellationToken, Task> handler)
    {
        wsRoutes[path] = handler;
    }

    internal string BuildPairingUri(string ip, int port)
    {
        RefreshPairCodeIfExpired();
        int unifiedPort = Port;
        return $"mobilehub://connect?host={Uri.EscapeDataString(ip)}&port={unifiedPort}&hostId={Uri.EscapeDataString(config.HostId)}&name={Uri.EscapeDataString(MachineName)}&pairToken={Uri.EscapeDataString(currentPairToken)}";
    }

    internal void RotatePairCredentials()
    {
        lock (gate)
        {
            currentPairToken = MobileHubStore.NewToken(12);
            currentPairPin = MobileHubStore.NewPin();
            pairGeneratedAt = Environment.TickCount64;
        }
        NotifyUi();
    }

    void RefreshPairCodeIfExpired()
    {
        lock (gate)
        {
            if (Environment.TickCount64 - pairGeneratedAt > 30 * 60_000)
            {
                currentPairToken = MobileHubStore.NewToken(12);
                currentPairPin = MobileHubStore.NewPin();
                pairGeneratedAt = Environment.TickCount64;
            }
        }
    }

    internal void SetAllowRemoteControl(bool enabled)
    {
        lock (gate)
        {
            if (config.AllowRemoteControl == enabled) return;
            config.AllowRemoteControl = enabled;
            if (!testing) MobileHubStore.Save(config);
        }
        if (!enabled) remoteDesktop.DisconnectAllSessions();
        wanRelay.NotifyStateChanged();
        NotifyUi();
    }

    internal void SetLanDiscoveryEnabled(bool enabled)
    {
        lock (gate)
        {
            if (config.LanDiscoveryEnabled == enabled) return;
            config.LanDiscoveryEnabled = enabled;
            if (!testing) MobileHubStore.Save(config);
        }
        NotifyUi();
    }

    internal AssistantSettings ResolveEffectiveAssistantSettings(AssistantSettings raw)
    {
        if (!raw.IsHubMode) return raw;
        return raw with
        {
            HubEndpoint = RelayUrl,
            HubToken = RelayToken
        };
    }

    internal void SetRelayConfig(bool enabled, string url, string token, int udpPort = 8096)
    {
        string cleanUrl = (url ?? "").Trim().TrimEnd('/');
        string cleanToken = (token ?? "").Trim();
        int cleanPort = udpPort is > 0 and <= 65535 ? udpPort : 8096;
        lock (gate)
        {
            config.RelayEnabled = enabled;
            config.RelayUrl = cleanUrl;
            config.RelayToken = cleanToken;
            config.RelayUdpPort = cleanPort;
            if (!testing) MobileHubStore.Save(config);
        }
        wanRelay.StartOrRestart();
        Broadcast(BuildRelayConfigEventJson());
        NotifyUi();
    }

    internal (bool Ok, string Error, string Token, string HostId, string Name, string Ip, int Port) TryCloudPairWithPin(
        string pin,
        string deviceId,
        string deviceName)
    {
        RefreshPairCodeIfExpired();
        string cleanPin = (pin ?? "").Trim();
        bool valid;
        lock (gate)
            valid = cleanPin.Length == 6 &&
                    CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(cleanPin), Encoding.UTF8.GetBytes(currentPairPin));
        if (!valid)
            return (false, "6 位配对码不正确", "", "", "", "", Port);

        var trusted = IssueTrustedDevice(deviceId, deviceName);
        return (true, "", trusted.Token, config.HostId, MachineName, EffectiveIp(), Port);
    }

    internal TrustedMobileDevice? FindTrustedDeviceById(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (gate) return config.TrustedDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    internal bool RemoveTrustedDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        string cleanId = deviceId.Trim();
        bool removed;
        lock (gate)
        {
            removed = config.TrustedDevices.RemoveAll(d => string.Equals(d.Id, cleanId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed && !testing) MobileHubStore.Save(config);
        }

        List<WsClient> toClose = [];
        foreach (var kv in clients)
        {
            if (string.Equals(kv.Value.DeviceId, cleanId, StringComparison.OrdinalIgnoreCase) && clients.TryRemove(kv.Key, out var c))
                toClose.Add(c);
        }
        foreach (var c in toClose)
        {
            c.Outbox.Writer.TryComplete();
            try { c.Socket?.Abort(); } catch { }
        }

        if (removed || toClose.Count > 0) NotifyUi();
        return removed || toClose.Count > 0;
    }

    void WriteRelayBody(Utf8JsonWriter w)
    {
        bool enabled;
        string url;
        string token;
        int udpPort;
        lock (gate)
        {
            enabled = config.RelayEnabled;
            url = config.RelayUrl;
            token = config.RelayToken;
            udpPort = config.RelayUdpPort > 0 ? config.RelayUdpPort : 8096;
        }
        w.WriteStartObject();
        w.WriteBoolean("enabled", enabled);
        w.WriteString("url", url);
        w.WriteString("token", token);
        w.WriteNumber("udpPort", udpPort);
        w.WriteEndObject();
    }

    string BuildRelayConfigEventJson() => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "relay_config");
        w.WritePropertyName("relay");
        WriteRelayBody(w);
        w.WriteEndObject();
    });

    MobileDeviceInfo[] ResolveTargets(IReadOnlyCollection<string>? targetDeviceIds)
    {
        var online = OnlineDevices;
        if (targetDeviceIds == null || targetDeviceIds.Count == 0) return online;
        var set = new HashSet<string>(targetDeviceIds, StringComparer.OrdinalIgnoreCase);
        var matched = online.Where(d => set.Contains(d.Id)).ToArray();
        return matched.Length > 0 ? matched : online;
    }

    internal MobileTransferItem? SendTextToMobile(string text, IReadOnlyCollection<string>? targetDeviceIds = null)
    {
        string trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        var targets = ResolveTargets(targetDeviceIds);
        RecordClipboard("pc", trimmed, notify: false);
        MobileTransferItem? first = null;
        if (targets.Length == 0)
        {
            var item = new MobileTransferItem
            {
                Id = MobileHubStore.NewToken(8),
                Direction = "pc_to_phone",
                Name = trimmed,
                Size = Encoding.UTF8.GetByteCount(trimmed),
                Mime = "text/plain",
                LocalPath = "",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Source = "text"
            };
            RecordTransfer(item);
            Broadcast(BuildTransferEventJson("text_message", item));
            Broadcast(BuildClipboardJson(trimmed, null));
            return item;
        }
        foreach (var dev in targets)
        {
            var item = new MobileTransferItem
            {
                Id = MobileHubStore.NewToken(8),
                Direction = "pc_to_phone",
                Name = trimmed,
                Size = Encoding.UTF8.GetByteCount(trimmed),
                Mime = "text/plain",
                LocalPath = "",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Source = "text",
                DeviceId = dev.Id,
                DeviceName = dev.Name
            };
            first ??= item;
            RecordTransfer(item);
            SendToDevices([dev.Id], BuildTransferEventJson("text_message", item));
            SendToDevices([dev.Id], BuildClipboardJson(trimmed, null));
        }
        return first;
    }

    internal void PushPcClipboardToMobile(IReadOnlyCollection<string>? targetDeviceIds = null)
    {
        if (testing) return;
        var (text, png, _) = PcControlService.ReadClipboard();
        if (!string.IsNullOrEmpty(text))
        {
            lastClipText = text;
            RecordClipboard("pc", text, notify: true);
            SendToDevices(targetDeviceIds, BuildClipboardJson(text, null));
        }
        else if (png is { Length: > 0 and <= 4 * 1024 * 1024 })
        {
            SendToDevices(targetDeviceIds, BuildClipboardJson(null, Convert.ToBase64String(png)));
        }
    }

    internal MobileTransferItem? CaptureAndSendScreenToMobile(IReadOnlyCollection<string>? targetDeviceIds = null)
    {
        if (testing) return null;
        var png = PcControlService.CapturePrimaryScreenPng();
        if (png == null) return null;
        return OfferClipboardPngToMobile(png, $"Screen_{DateTime.Now:yyyyMMdd_HHmmss}.png", targetDeviceIds, "screenshot");
    }

    internal MobileTransferItem? OfferClipboardPngToMobile(
        byte[] png,
        string? fileName = null,
        IReadOnlyCollection<string>? targetDeviceIds = null,
        string source = "photo")
    {
        if (testing || png.Length == 0) return null;
        Directory.CreateDirectory(config.DownloadDir);
        string safe = SanitizeFileName(string.IsNullOrWhiteSpace(fileName) ? $"Clip_{DateTime.Now:yyyyMMdd_HHmmss}.png" : fileName);
        if (!safe.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) safe += ".png";
        string filePath = UniqueFilePath(config.DownloadDir, safe);
        File.WriteAllBytes(filePath, png);
        var list = OfferPcFiles([filePath], source, targetDeviceIds);
        return list.Length > 0 ? list[0] : null;
    }

    internal void NotifyPcClipboardSynced(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lastClipText = text;
        lastClipSource = "pc";
        lastClipSeq = PcControlService.ClipboardSequence();
        if (clipboard == null) RecordClipboard("pc", text, notify: true);
    }

    internal void CopyTextToPcClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lastClipText = text;
        lastClipSource = "pc";
        if (clipboard != null)
            clipboard.WritePcTextFromHub(text);
        else
            PcControlService.WriteClipboardText(text, autoPaste: false);
        lastClipSeq = PcControlService.ClipboardSequence();
        if (clipboard == null) RecordClipboard("pc", text, notify: true);
    }

    void OnUnifiedPcTextCaptured(string text)
    {
        if (string.IsNullOrEmpty(text) || text == lastClipText) return;
        lastClipText = text;
        lastClipSource = "pc";
        lastClipImageSig = "";
        lastClipSeq = PcControlService.ClipboardSequence();
        RecordClipboard("pc", text, notify: true);
        if (!clients.IsEmpty) Broadcast(BuildClipboardJson(text, null, "pc"));
    }

    void OnUnifiedPcImageCaptured(byte[] png)
    {
        if (clients.IsEmpty || png.Length is <= 0 or > 4 * 1024 * 1024) return;
        string sig = $"{png.Length}:{png[0]}:{png[png.Length / 2]}:{png[^1]}";
        if (sig == lastClipImageSig) return;
        lastClipImageSig = sig;
        lastClipText = "";
        lastClipSource = "pc";
        lastClipSeq = PcControlService.ClipboardSequence();
        Broadcast(BuildClipboardJson(null, Convert.ToBase64String(png), "pc"));
    }

    void RecordClipboard(string source, string text, bool notify = true, string deviceName = "")
    {
        if (clipboard != null)
        {
            if (notify) NotifyUi();
            return;
        }
        string clean = text.Trim();
        if (string.IsNullOrEmpty(clean)) return;
        if (clean.Length > 4000) clean = clean[..4000];
        List<MobileClipboardItem> snapshot;
        lock (gate)
        {
            clipboardHistory.RemoveAll(c => c.Text == clean);
            clipboardHistory.Insert(0, new ClipboardRecord(source, clean, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), deviceName));
            if (clipboardHistory.Count > 5) clipboardHistory.RemoveRange(5, clipboardHistory.Count - 5);
            snapshot = [.. clipboardHistory.Select(c => new MobileClipboardItem { Source = c.Source, Text = c.Text, Timestamp = c.Timestamp, DeviceName = c.DeviceName })];
        }
        if (!testing) MobileHubStore.SaveClipboard(snapshot);
        if (notify) NotifyUi();
    }

    internal bool CancelTransfer(string id, bool broadcast = true)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        bool found = false;
        if (transferCts.TryRemove(id, out var cts))
        {
            found = true;
            try { cts.Cancel(); } catch { }
        }
        List<MobileTransferItem>? updatedHistory = null;
        lock (gate)
        {
            canceledTransferIds.Add(id);
            if (batches.Remove(id, out var tracker) && tracker.Total > 1)
                tracker.Total--;
            var active = activeTransfers.FirstOrDefault(a => a.Id == id);
            if (active != null)
            {
                found = true;
                active.Status = "canceled";
                active.UpdatedAt = Environment.TickCount64;
            }
            if (transferIndex.Remove(id, out _))
            {
                transfers.RemoveAll(t => t.Id == id);
                updatedHistory = [.. transfers];
                found = true;
            }
        }
        if (updatedHistory != null && !testing) MobileHubStore.SaveTransfers(updatedHistory);
        if (broadcast)
        {
            Broadcast(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "transfer_cancel");
                w.WriteString("id", id);
                w.WriteEndObject();
            }));
        }
        NotifyTransferUiThrottled(force: true);
        return found;
    }

    internal readonly record struct TransferDeleteResult(int RemovedRecords, int DeletedFiles, int FailedFiles);

    internal TransferDeleteResult DeleteTransfers(IReadOnlyCollection<string> ids, bool deleteLocalFiles = false)
    {
        if (ids == null || ids.Count == 0) return default;
        var targetIds = new HashSet<string>(ids.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
        if (targetIds.Count == 0) return default;

        foreach (var id in targetIds)
        {
            if (transferCts.TryRemove(id, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        List<MobileTransferItem>? updatedHistory = null;
        HashSet<string> localPathsToDelete = new(StringComparer.OrdinalIgnoreCase);
        int removed = 0;

        lock (gate)
        {
            foreach (var id in targetIds)
            {
                canceledTransferIds.Add(id);
                if (batches.Remove(id, out var tracker) && tracker.Total > 1)
                    tracker.Total--;
                activeTransfers.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
                if (transferIndex.Remove(id, out var item))
                {
                    removed++;
                    if (deleteLocalFiles && !string.Equals(item.Source, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.LocalPath))
                        localPathsToDelete.Add(item.LocalPath);
                }
            }
            if (removed > 0)
            {
                transfers.RemoveAll(t => targetIds.Contains(t.Id));
                updatedHistory = [.. transfers];
            }
        }

        if (updatedHistory != null && !testing) MobileHubStore.SaveTransfers(updatedHistory);

        int deletedFiles = 0;
        int failedFiles = 0;
        if (deleteLocalFiles && localPathsToDelete.Count > 0)
        {
            foreach (var path in localPathsToDelete)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        deletedFiles++;
                    }
                }
                catch
                {
                    failedFiles++;
                }
            }
        }

        if (removed > 0 || deletedFiles > 0)
            NotifyTransferUiThrottled(force: true);

        return new TransferDeleteResult(removed, deletedFiles, failedFiles);
    }

    internal MobileTransferItem? OfferPcFile(string path, string source = "file", IReadOnlyCollection<string>? targetDeviceIds = null)
    {
        var list = OfferPcFiles([path], source, targetDeviceIds);
        return list.Length > 0 ? list[0] : null;
    }

    internal MobileTransferItem[] OfferPcFiles(string[] paths, string source = "file", IReadOnlyCollection<string>? targetDeviceIds = null)
    {
        var valid = paths.Where(File.Exists).ToArray();
        if (valid.Length == 0) return [];
        var resolvedTargets = ResolveTargets(targetDeviceIds);
        MobileDeviceInfo[] recipients = resolvedTargets.Length > 0
            ? resolvedTargets
            : [new MobileDeviceInfo("", "", "", false)];

        List<MobileTransferItem> allCreated = [];
        long now = Environment.TickCount64;
        foreach (var dev in recipients)
        {
            string batchId = MobileHubStore.NewToken(6);
            List<MobileTransferItem> items = [];
            long totalBytes = 0;
            foreach (var path in valid)
            {
                var info = new FileInfo(path);
                totalBytes += info.Length;
                var item = new MobileTransferItem
                {
                    Id = MobileHubStore.NewToken(8),
                    Direction = "pc_to_phone",
                    Name = info.Name,
                    Size = info.Length,
                    Mime = GuessMime(info.Name),
                    LocalPath = info.FullName,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Source = source,
                    DeviceId = dev.Id,
                    DeviceName = dev.Name
                };
                items.Add(item);
                allCreated.Add(item);
                RecordTransfer(item);
                lock (gate)
                {
                    activeTransfers.Insert(0, new ActiveTransfer
                    {
                        Id = item.Id,
                        Direction = "pc_to_phone",
                        Name = item.Name,
                        Source = item.Source,
                        LocalPath = item.LocalPath,
                        DeviceId = dev.Id,
                        DeviceName = dev.Name,
                        Size = item.Size,
                        Status = "waiting",
                        UpdatedAt = now
                    });
                    TrimActiveLocked();
                }
            }
            lock (gate)
            {
                var shared = new BatchTracker
                {
                    Total = items.Count,
                    FirstName = items[0].Name,
                    TotalBytes = totalBytes,
                    StartNotified = true
                };
                foreach (var it in items) batches[it.Id] = shared;
            }
            IReadOnlyCollection<string>? destIds = string.IsNullOrEmpty(dev.Id) ? null : [dev.Id];
            if (items.Count == 1)
            {
                SendToDevices(destIds, BuildTransferEventJson("file_offer", items[0]));
            }
            else
            {
                SendToDevices(destIds, WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "file_batch_offer");
                    w.WriteString("batchId", batchId);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    foreach (var it in items) WriteTransferItem(w, it);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }));
            }
        }
        NotifyUi();
        return [.. allCreated];
    }

    void TrimActiveLocked()
    {
        while (activeTransfers.Count > 12) activeTransfers.RemoveAt(activeTransfers.Count - 1);
    }

    void NotifyTransferUiThrottled(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - lastTransferUiNotify < 160) return;
        lastTransferUiNotify = now;
        NotifyUi();
    }

    void FireTransferNotification(string title, string body, bool completed)
    {
        if (testing) return;
        post(() => TransferNotified?.Invoke(title, body, completed));
    }

    static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    void RecordTransfer(MobileTransferItem item)
    {
        List<MobileTransferItem> snapshot;
        lock (gate)
        {
            transfers.Insert(0, item);
            transferIndex[item.Id] = item;
            while (transfers.Count > 100)
            {
                var old = transfers[^1];
                transfers.RemoveAt(transfers.Count - 1);
                transferIndex.Remove(old.Id);
            }
            snapshot = [.. transfers];
        }
        if (!testing) MobileHubStore.SaveTransfers(snapshot);
        NotifyUi();
    }

    void StartServer()
    {
        if (gateway != null)
        {
            gateway.HttpHandler = HandleGatewayHttpAsync;
            Listening = gateway.Listening;
            Error = gateway.Error;
        }
        else
        {
            try
            {
                httpListener = new TcpListener(IPAddress.Any, Port);
                httpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                httpListener.Start(32);
                Listening = true;
                Error = null;
                _ = Task.Run(() => AcceptLoopAsync(cts.Token));
            }
            catch (Exception ex)
            {
                Listening = false;
                Error = $"DeskHub 端口 {Port} 启动失败：{ex.Message}";
            }
        }

        try
        {
            udpListener = new UdpClient();
            udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udpListener.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            udpListener.EnableBroadcast = true;
            _ = Task.Run(() => DiscoveryLoopAsync(cts.Token));
            _ = Task.Run(() => BeaconLoopAsync(cts.Token));
        }
        catch { /* UDP discovery is best-effort; QR and manual IP still work. */ }

        _ = Task.Run(() => ClipboardWatchLoopAsync(cts.Token));
    }

    async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && httpListener != null)
        {
            try
            {
                var client = await httpListener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleTcpClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { await Task.Delay(200, ct); }
        }
    }

    async Task DiscoveryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && udpListener != null)
        {
            try
            {
                var res = await udpListener.ReceiveAsync(ct);
                if (!LanDiscoveryEnabled) continue;
                var msg = Encoding.UTF8.GetString(res.Buffer);
                if (!msg.Contains("mobilehub-discover", StringComparison.Ordinal)) continue;
                var reply = Encoding.UTF8.GetBytes(BuildDiscoveryPayload("mobilehub-announce"));
                await udpListener.SendAsync(reply, reply.Length, res.RemoteEndPoint);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    async Task BeaconLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (udpListener == null) break;
                if (!LanDiscoveryEnabled) continue;
                var ip = EffectiveIp();
                if (string.IsNullOrEmpty(ip) || ip == "127.0.0.1") continue;
                var payload = Encoding.UTF8.GetBytes(BuildDiscoveryPayload("mobilehub-beacon"));
                try { await udpListener.SendAsync(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort)); }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
    }

    void WakeMediaLoop()
    {
        if (mediaLoopSignal.CurrentCount == 0)
        {
            try { mediaLoopSignal.Release(); } catch { }
        }
    }

    async Task ClipboardWatchLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if ((!HasForegroundClient()) && clipboard != null)
                {
                    // Unified ClipboardService handles OS clipboard via WM_CLIPBOARDUPDATE;
                    // sleep with zero wakeups until a foreground mobile client is active.
                    await mediaLoopSignal.WaitAsync(ct);
                    continue;
                }
                if (!await timer.WaitForNextTickAsync(ct)) break;
                if (!clients.IsEmpty)
                {
                    SyncMediaAndVolumeState();
                }
                if (clipboard != null) continue; // Unified ClipboardService owns OS clipboard monitoring
                uint seq = PcControlService.ClipboardSequence();
                if (seq == lastClipSeq) continue;
                lastClipSeq = seq;
                var (text, png, _) = PcControlService.ReadClipboard();
                if (!string.IsNullOrEmpty(text) && text != lastClipText)
                {
                    lastClipText = text;
                    lastClipSource = "pc";
                    lastClipImageSig = "";
                    RecordClipboard("pc", text, notify: true);
                    if (!clients.IsEmpty) Broadcast(BuildClipboardJson(text, null, "pc"));
                }
                else if (!clients.IsEmpty && png is { Length: > 0 and <= 4 * 1024 * 1024 })
                {
                    string sig = $"{png.Length}:{png[0]}:{png[png.Length / 2]}:{png[^1]}";
                    if (sig != lastClipImageSig)
                    {
                        lastClipImageSig = sig;
                        lastClipText = "";
                        lastClipSource = "pc";
                        Broadcast(BuildClipboardJson(null, Convert.ToBase64String(png), "pc"));
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    string EffectiveIp()
    {
        if (!string.IsNullOrWhiteSpace(voice.Address) && voice.Address != "127.0.0.1") return voice.Address;
        try { return NetworkAddressHelper.GetPreferredLocalIp(); }
        catch { return "127.0.0.1"; }
    }

    string BuildDiscoveryPayload(string type) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", type);
        w.WriteString("hostId", config.HostId);
        w.WriteString("name", MachineName);
        w.WriteString("ip", EffectiveIp());
        w.WriteNumber("port", Port);
        w.WriteString("version", AppVersion);
        w.WriteEndObject();
    });

    Task HandleTcpClientAsync(TcpClient tcp, CancellationToken ct) =>
        HandleGatewayHttpAsync(tcp, tcp.GetStream(), [], ct);

    async Task HandleGatewayHttpAsync(TcpClient tcp, NetworkStream stream, byte[] prefetched, CancellationToken ct)
    {
        bool keepOpen = false;
        try
        {
            tcp.NoDelay = true;
            var (method, target, headers, leftover) = await ReadHttpHeaderAsync(stream, prefetched, ct);
            if (method == null || target == null) return;

            string path = target;
            string query = "";
            int qIdx = target.IndexOf('?');
            if (qIdx >= 0) { path = target[..qIdx]; query = target[(qIdx + 1)..]; }
            var queryMap = ParseQuery(query);

            // Extensible WebSocket upgrade router (/ws, /ws/desktop, /ws/voice, ...)
            if (wsRoutes.TryGetValue(path, out var wsHandler) &&
                headers.TryGetValue("upgrade", out var upgrade) &&
                upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
            {
                string? token = ExtractToken(headers, queryMap);
                var device = FindTrustedDevice(token);
                if (device == null)
                {
                    await WriteHttpJsonAsync(stream, 401, """{"ok":false,"error":"unauthorized"}""", ct);
                    return;
                }
                if (!headers.TryGetValue("sec-websocket-key", out var wsKey) || string.IsNullOrWhiteSpace(wsKey))
                {
                    await WriteHttpJsonAsync(stream, 400, """{"ok":false,"error":"missing ws key"}""", ct);
                    return;
                }
                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + WsGuid)));
                string handshake = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);
                if (string.Equals(path, "/ws/desktop", StringComparison.OrdinalIgnoreCase))
                {
                    // Cap kernel TCP send buffer so congestion surfaces promptly instead of building multi-second bufferbloat.
                    try { tcp.SendBufferSize = 128 * 1024; } catch { }
                }
                keepOpen = true;
                await wsHandler(tcp, stream, device, ct);
                return;
            }

            // CORS preflight
            if (method == "OPTIONS")
            {
                await WriteRawAsync(stream, "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: *\r\nAccess-Control-Allow-Methods: GET,POST,OPTIONS\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
                return;
            }

            long contentLength = headers.TryGetValue("content-length", out var clStr) && long.TryParse(clStr, out var cl) ? cl : 0;

            // Public endpoints
            if (method == "GET" && path == "/api/info")
            {
                await WriteHttpJsonAsync(stream, 200, BuildDiscoveryPayload("info"), ct);
                return;
            }
            if (method == "POST" && path == "/api/pair/qr")
            {
                var body = await ReadBodyBytesAsync(stream, leftover, contentLength, 64 * 1024, ct);
                await HandlePairQrAsync(stream, body, ct);
                return;
            }
            if (method == "POST" && path == "/api/pair/pin")
            {
                var body = await ReadBodyBytesAsync(stream, leftover, contentLength, 64 * 1024, ct);
                await HandlePairPinAsync(stream, body, ct);
                return;
            }

            // Authenticated endpoints
            var authed = FindTrustedDevice(ExtractToken(headers, queryMap));
            if (authed == null)
            {
                await WriteHttpJsonAsync(stream, 401, """{"ok":false,"error":"unauthorized"}""", ct);
                return;
            }

            if (method == "POST" && path == "/api/pair/verify")
            {
                await WriteHttpJsonAsync(stream, 200, WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", true);
                    w.WriteString("hostId", config.HostId);
                    w.WriteString("name", MachineName);
                    w.WriteNumber("port", Port);
                    w.WriteString("deviceName", authed.Name);
                    w.WriteEndObject();
                }), ct);
                return;
            }

            if (method == "POST" && path == "/api/files/upload")
            {
                await HandleFileUploadAsync(stream, leftover, contentLength, queryMap, authed, ct);
                return;
            }

            if (method == "POST" && path == "/api/sessions/upload")
            {
                await HandleSessionAttachmentUploadAsync(stream, leftover, contentLength, queryMap, ct);
                return;
            }

            if (method == "GET" && path.StartsWith("/api/files/", StringComparison.OrdinalIgnoreCase))
            {
                var tail = path["/api/files/".Length..];
                if (tail.Equals("list", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHttpJsonAsync(stream, 200, BuildTransferListJson(authed.Id), ct);
                    return;
                }
                if (tail.EndsWith("/thumb", StringComparison.OrdinalIgnoreCase))
                {
                    var fileId = tail[..^"/thumb".Length];
                    await HandleFileThumbAsync(stream, fileId, ct);
                    return;
                }
                await HandleFileDownloadAsync(stream, tail, headers, ct);
                return;
            }

            if (method == "GET" && path == "/api/clipboard")
            {
                var (text, png, _) = PcControlService.ReadClipboard();
                await WriteHttpJsonAsync(stream, 200, BuildClipboardJson(text, png != null ? Convert.ToBase64String(png) : null), ct);
                return;
            }

            if (method == "POST" && path == "/api/clipboard")
            {
                var body = await ReadBodyBytesAsync(stream, leftover, contentLength, 16 * 1024 * 1024, ct);
                await HandleClipboardPushAsync(stream, body, authed, ct);
                return;
            }

            if (method == "GET" && path == "/api/desktop/monitors")
            {
                var monitors = remoteDesktop.GetMonitors();
                await WriteHttpJsonAsync(stream, 200, WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", true);
                    w.WritePropertyName("monitors");
                    RemoteDesktopFramePacket.WriteMonitorArray(w, monitors);
                    w.WriteEndObject();
                }), ct);
                return;
            }

            if (method == "POST" && path == "/api/remote")
            {
                var body = await ReadBodyBytesAsync(stream, leftover, contentLength, 64 * 1024, ct);
                await HandleRemoteHttpAsync(stream, body, ct);
                return;
            }

            if (method == "POST" && path == "/api/ai/read")
            {
                post(() => sessions.MarkRead());
                await WriteHttpJsonAsync(stream, 200, """{"ok":true}""", ct);
                return;
            }

            if (method == "GET" && path == "/api/assistant/info")
            {
                await WriteHttpJsonAsync(stream, 200, BuildAssistantInfoJson(), ct);
                return;
            }

            if (method == "POST" && path == "/api/assistant/turn")
            {
                var body = await ReadBodyBytesAsync(stream, leftover, contentLength, 4 * 1024 * 1024, ct);
                await HandleAssistantTurnAsync(stream, body, queryMap, ct);
                return;
            }

            await WriteHttpJsonAsync(stream, 404, """{"ok":false,"error":"not_found"}""", ct);
        }
        catch { }
        finally
        {
            if (!keepOpen) tcp.Dispose();
        }
    }

    async Task ServeVoiceWebSocketAsync(TcpClient tcp, NetworkStream stream, TrustedMobileDevice device, CancellationToken ct)
    {
        using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
        string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
        string label = string.IsNullOrWhiteSpace(device.Name) ? remoteIp : device.Name;
        var voiceSession = voice.OpenWebSocketVoiceSession(label);
        if (voiceSession == null)
        {
            try
            {
                var errBytes = Encoding.UTF8.GetBytes("""{"type":"error","message":"电脑端声音桥接未启动"}""");
                await ws.SendAsync(errBytes, WebSocketMessageType.Text, true, ct);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bridge_stopped", CancellationToken.None);
            }
            catch { }
            finally { tcp.Dispose(); }
            return;
        }

        try
        {
            var readyBytes = Encoding.UTF8.GetBytes("""{"type":"voice_ready","sampleRate":16000,"channels":1,"format":"pcm16"}""");
            await ws.SendAsync(readyBytes, WebSocketMessageType.Text, true, ct);

            var buf = new byte[16 * 1024];
            using var msgBuf = new MemoryStream();
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                msgBuf.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close) goto voiceDone;
                    if (msgBuf.Length + res.Count <= 256 * 1024)
                        msgBuf.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Binary)
                {
                    int len = (int)msgBuf.Length & ~1; // keep PCM16 2-byte aligned
                    if (len > 0)
                    {
                        var pcm = new byte[len];
                        Buffer.BlockCopy(msgBuf.GetBuffer(), 0, pcm, 0, len);
                        voiceSession.PushPcm(pcm);
                    }
                    continue;
                }

                if (res.MessageType == WebSocketMessageType.Text)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(msgBuf.GetBuffer(), 0, (int)msgBuf.Length));
                        var root = doc.RootElement;
                        string type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                        switch (type)
                        {
                            case "start":
                                bool appCap = root.TryGetProperty("appCapture", out var ac) && ac.ValueKind == JsonValueKind.True;
                                voiceSession.Start(appCap);
                                break;
                            case "stop":
                                await voiceSession.StopAsync(ct);
                                break;
                            case "ping":
                                long ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tv) ? tv : 0;
                                var pong = Encoding.UTF8.GetBytes(WriteJson(w =>
                                {
                                    w.WriteStartObject();
                                    w.WriteString("type", "pong");
                                    w.WriteNumber("ts", ts);
                                    w.WriteEndObject();
                                }));
                                await ws.SendAsync(pong, WebSocketMessageType.Text, true, ct);
                                break;
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        voiceDone:
        await voiceSession.DisposeAsync();
        tcp.Dispose();
    }

    async Task ServeDesktopWebSocketAsync(TcpClient tcp, NetworkStream stream, TrustedMobileDevice device, CancellationToken ct)
    {
        var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
        string connId = MobileHubStore.NewToken(6);
        string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
        var transport = new WebSocketDesktopTransport(
            transportId: connId,
            transportKind: "lan_ws",
            deviceId: device.Id,
            deviceName: device.Name,
            remoteAddress: remoteIp,
            socket: ws,
            onDispose: () => { try { tcp.Dispose(); } catch { } });
        await remoteDesktop.RunSessionAsync(transport, () => config.AllowRemoteControl, config.HostId, MachineName, ct);
    }

    async Task ServeWebSocketAsync(TcpClient tcp, NetworkStream stream, TrustedMobileDevice device, CancellationToken ct)
    {
        using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
        string connId = MobileHubStore.NewToken(6);
        string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
        var client = new WsClient(connId, device.Id, device.Name, remoteIp, ws);
        clients[connId] = client;
        WakeMediaLoop();
        NotifyUi();

        // Enqueue initial snapshot filtered for this device
        client.Outbox.Writer.TryWrite(BuildHelloJson(device.Id));

        var writeTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in client.Outbox.Reader.ReadAllAsync(ct))
                {
                    if (ws.State != WebSocketState.Open) break;
                    var bytes = Encoding.UTF8.GetBytes(msg);
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
                }
            }
            catch { }
        }, ct);

        try
        {
            var buf = new byte[16 * 1024];
            using var msgBuf = new MemoryStream();
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(buf, ct);
                if (res.MessageType == WebSocketMessageType.Close) break;
                if (res.MessageType != WebSocketMessageType.Text) continue;
                msgBuf.Write(buf, 0, res.Count);
                if (!res.EndOfMessage) continue;
                var json = Encoding.UTF8.GetString(msgBuf.ToArray());
                msgBuf.SetLength(0);
                HandleWsMessage(client, json);
            }
        }
        catch { }
        finally
        {
            clients.TryRemove(connId, out _);
            client.Outbox.Writer.TryComplete();
            try { await writeTask; } catch { }
            tcp.Dispose();
            NotifyUi();
        }
    }

    internal async Task ServeWanControlClientAsync(
        TrustedMobileDevice device,
        Func<string, CancellationToken, Task> sendJson,
        Func<byte[], CancellationToken, Task> sendFile,
        ChannelReader<string> incoming,
        ChannelReader<byte[]> incomingVoice,
        ChannelReader<byte[]> incomingFile,
        CancellationToken ct)
    {
        string connId = "wan_" + MobileHubStore.NewToken(6);
        var client = new WsClient(connId, device.Id, device.Name, "云端", socket: null, customSend: sendJson, isCloud: true, customSendFile: sendFile);
        clients[connId] = client;
        WakeMediaLoop();
        NotifyUi();

        // Push initial full snapshot over the E2EE CloudHub tunnel
        client.Outbox.Writer.TryWrite(BuildHelloJson(device.Id));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, ct);
        var tok = linked.Token;

        var writeTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in client.Outbox.Reader.ReadAllAsync(tok))
                {
                    await sendJson(msg, tok);
                }
            }
            catch { }
        }, tok);

        var voiceTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var pcm in incomingVoice.ReadAllAsync(tok))
                {
                    if (pcm.Length >= 2 && (pcm.Length & 1) == 0)
                        client.CloudVoice?.PushPcm(pcm);
                }
            }
            catch { }
        }, tok);

        var fileTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in incomingFile.ReadAllAsync(tok))
                {
                    await HandleCloudFileChunkAsync(client, frame, tok);
                }
            }
            catch { }
        }, tok);

        try
        {
            await foreach (var json in incoming.ReadAllAsync(tok))
            {
                HandleWsMessage(client, json);
            }
        }
        catch { }
        finally
        {
            clients.TryRemove(connId, out _);
            client.Outbox.Writer.TryComplete();
            foreach (var dl in client.CloudDownloads.Values)
            {
                try { dl.Cts.Cancel(); } catch { }
            }
            client.CloudDownloads.Clear();
            foreach (var kv in client.CloudUploads)
            {
                if (client.CloudUploads.TryRemove(kv.Key, out var up))
                    _ = AbortCloudUploadAsync(up, wasCanceled: false);
            }
            var cv = Interlocked.Exchange(ref client.CloudVoice, null);
            if (cv != null)
            {
                try { await cv.DisposeAsync(); } catch { }
            }
            try { await writeTask; } catch { }
            try { await voiceTask; } catch { }
            try { await fileTask; } catch { }
            NotifyUi();
        }
    }

    void HandleWsMessage(WsClient client, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tProp) || tProp.ValueKind != JsonValueKind.String) return;
            switch (tProp.GetString())
            {
                case "ping":
                    long ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var v) ? v : 0;
                    client.Outbox.Writer.TryWrite(WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "pong");
                        w.WriteNumber("ts", ts);
                        w.WriteEndObject();
                    }));
                    break;
                case "voice_start":
                    if (client.IsCloud)
                    {
                        bool appCap = root.TryGetProperty("appCapture", out var ac) && ac.ValueKind == JsonValueKind.True;
                        var session = client.CloudVoice;
                        if (session == null)
                        {
                            string label = (string.IsNullOrWhiteSpace(client.DeviceName) ? "手机设备" : client.DeviceName) + " · 云端";
                            session = voice.OpenWebSocketVoiceSession(label);
                            if (session != null) client.CloudVoice = session;
                        }
                        if (session != null)
                        {
                            session.Start(appCap);
                        }
                        else
                        {
                            client.Outbox.Writer.TryWrite("""{"type":"voice_error","message":"电脑端声音桥接未启动"}""");
                        }
                    }
                    break;
                case "voice_stop":
                    if (client.IsCloud && client.CloudVoice is { } stopSession)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { await stopSession.StopAsync(CancellationToken.None); } catch { }
                        });
                    }
                    break;
                case "set_auto_mic":
                    if (root.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        bool val = en.GetBoolean();
                        mobileAutoMicEnabled = val;
                        post(() => voice.SetAutoMic(val));
                        Broadcast(BuildVoiceStateJson());
                    }
                    break;
                case "mark_ai_read":
                    post(() => sessions.MarkRead());
                    break;
                case "client_state":
                    {
                        bool fg = !root.TryGetProperty("foreground", out var fgEl) || fgEl.ValueKind != JsonValueKind.False;
                        bool wantTel = root.TryGetProperty("wantTelemetry", out var telEl) && telEl.ValueKind == JsonValueKind.True;
                        bool becameForeground = !client.Foreground && fg;
                        bool becameTelemetry = !(client.Foreground && client.WantTelemetry) && fg && wantTel;
                        client.Foreground = fg;
                        client.WantTelemetry = fg && wantTel;
                        if (fg) WakeMediaLoop();
                        if (becameForeground)
                        {
                            client.Outbox.Writer.TryWrite(BuildSessionsJson());
                            if (!testing)
                            {
                                var (vNow, mNow) = PcControlService.GetMasterVolume();
                                bool playNow = PcControlService.GetMediaPlaybackState();
                                string dmNow = PcControlService.GetDisplayMode();
                                lastBroadcastVolume = vNow;
                                lastBroadcastMuted = mNow;
                                lastMediaPlaying = playNow;
                                mediaStateInitialized = true;
                                lastDisplayMode = dmNow;
                                lastDisplayCheckMs = Environment.TickCount64;
                                client.Outbox.Writer.TryWrite(BuildVolumeStateJson(vNow, mNow));
                                client.Outbox.Writer.TryWrite(BuildMediaStateJson(playNow));
                                client.Outbox.Writer.TryWrite(BuildDisplayStateJson(dmNow));
                            }
                        }
                        if (becameTelemetry)
                        {
                            var latest = telemetry.History.LastOrDefault();
                            if (latest != null) client.Outbox.Writer.TryWrite(BuildTelemetryJson(latest));
                        }
                    }
                    break;
                case "set_volume":
                    if (config.AllowRemoteControl && root.TryGetProperty("value", out var vol) && vol.TryGetInt32(out int pct))
                    {
                        var (vNow, muted) = PcControlService.SetMasterVolume(pct);
                        BroadcastVolume(vNow, muted);
                    }
                    break;
                case "remote":
                    {
                        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                        string payload = root.TryGetProperty("payload", out var p) ? p.GetString() ?? "" : "";
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        var (ok, message, _, displayMode) = config.AllowRemoteControl
                            ? ExecuteRemoteAction(action, payload)
                            : (false, "电脑端未开启远程控制", null, null);
                        if (!string.IsNullOrEmpty(reqId))
                        {
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "remote_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteString("message", message);
                                if (!string.IsNullOrEmpty(displayMode))
                                    w.WriteString("displayMode", displayMode);
                                w.WriteEndObject();
                            }));
                        }
                    }
                    break;
                case "session_launch_catalog":
                    {
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        bool forceRefresh = root.TryGetProperty("forceRefresh", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                        _ = Task.Run(async () =>
                        {
                            var cat = await sessions.GetLaunchCatalogAsync(forceRefresh, cts.Token);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_launch_catalog_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", true);
                                w.WriteBoolean("orcaAvailable", cat.OrcaAvailable);
                                w.WriteBoolean("codexAvailable", cat.CodexAvailable);
                                w.WriteBoolean("antigravityAvailable", cat.AntigravityAvailable);
                                w.WritePropertyName("workspaces");
                                w.WriteStartArray();
                                foreach (var ws in cat.Workspaces)
                                {
                                    w.WriteStartObject();
                                    w.WriteString("id", ws.Id);
                                    w.WriteString("name", ws.Name);
                                    w.WriteString("path", ws.Path);
                                    w.WriteString("branch", ws.Branch);
                                    w.WriteEndObject();
                                }
                                w.WriteEndArray();
                                w.WritePropertyName("orcaAgents");
                                w.WriteStartArray();
                                foreach (var ag in cat.OrcaAgents)
                                {
                                    w.WriteStartObject();
                                    w.WriteString("id", ag.Id);
                                    w.WriteString("name", ag.Name);
                                    w.WriteBoolean("isDefault", ag.IsDefault);
                                    w.WritePropertyName("models");
                                    WriteLaunchModels(w, ag.Models);
                                    w.WriteEndObject();
                                }
                                w.WriteEndArray();
                                w.WritePropertyName("codexModels");
                                WriteLaunchModels(w, cat.CodexModels);
                                w.WritePropertyName("antigravityModels");
                                WriteLaunchModels(w, cat.AntigravityModels);
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_launch":
                    {
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        string mode = root.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "orca").Trim() : "orca";
                        string agent = root.TryGetProperty("agent", out var aEl) ? (aEl.GetString() ?? "").Trim() : "";
                        string wsPath = root.TryGetProperty("workspacePath", out var wpEl) ? (wpEl.GetString() ?? "").Trim() : "";
                        string wsId = root.TryGetProperty("workspaceId", out var wiEl) ? (wiEl.GetString() ?? "").Trim() : "";
                        string model = root.TryGetProperty("model", out var modEl) ? (modEl.GetString() ?? "").Trim() : "";
                        string effort = root.TryGetProperty("effort", out var efEl) ? (efEl.GetString() ?? "").Trim() : "";
                        string prompt = root.TryGetProperty("prompt", out var pEl) ? (pEl.GetString() ?? "").Trim() : "";
                        _ = Task.Run(async () =>
                        {
                            var (ok, message, sessionKey) = config.AllowRemoteControl
                                ? await sessions.LaunchSessionAsync(new DeskHub.Sessions.SessionLaunchRequest(mode, agent, wsPath, wsId, model, effort, prompt), cts.Token)
                                : (false, "电脑端未开启远程控制", "");
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_launch_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteString("message", message);
                                if (!string.IsNullOrEmpty(sessionKey)) w.WriteString("sessionKey", sessionKey);
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_suggest":
                    {
                        string key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        _ = Task.Run(async () =>
                        {
                            var suggestions = await sessions.PredictNextPromptsAsync(key, cts.Token);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_suggest_result");
                                w.WriteString("reqId", reqId);
                                w.WriteString("key", key);
                                w.WritePropertyName("suggestions");
                                w.WriteStartArray();
                                foreach (var s in suggestions) w.WriteStringValue(s);
                                w.WriteEndArray();
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_activity":
                    {
                        string key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        int limit = root.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int lv) ? Math.Clamp(lv, 1, 500) : 45;
                        string filter = root.TryGetProperty("filter", out var fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() ?? "all" : "all";
                        _ = Task.Run(() =>
                        {
                            var snap = sessions.ReadActivity(key, limit, filter);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_activity_result");
                                w.WriteString("reqId", reqId);
                                w.WriteString("key", snap.Key);
                                w.WriteString("source", snap.Source);
                                w.WriteBoolean("canReply", snap.CanReply);
                                w.WriteString("replyHint", snap.ReplyHint);
                                w.WriteBoolean("hasMore", snap.HasMore);
                                w.WritePropertyName("suggestions");
                                w.WriteStartArray();
                                if (snap.Suggestions != null)
                                {
                                    foreach (var s in snap.Suggestions)
                                        w.WriteStringValue(s);
                                }
                                w.WriteEndArray();
                                w.WritePropertyName("items");
                                w.WriteStartArray();
                                foreach (var item in snap.Items)
                                {
                                    w.WriteStartObject();
                                    w.WriteString("kind", item.Kind);
                                    w.WriteString("title", item.Title);
                                    w.WriteString("detail", item.Detail);
                                    w.WriteString("output", item.Output);
                                    w.WriteString("status", item.Status);
                                    w.WriteNumber("timestamp", item.Timestamp);
                                    if (item.Prompt is { } pr)
                                    {
                                        w.WritePropertyName("prompt");
                                        w.WriteStartObject();
                                        w.WriteString("promptKind", pr.PromptKind);
                                        w.WriteString("itemId", pr.ItemId);
                                        w.WriteNumber("revision", pr.Revision);
                                        w.WriteBoolean("resolved", pr.Resolved);
                                        w.WriteString("title", pr.Title);
                                        w.WriteString("description", pr.Description);
                                        w.WritePropertyName("questions");
                                        w.WriteStartArray();
                                        foreach (var pq in pr.Questions)
                                        {
                                            w.WriteStartObject();
                                            w.WriteString("id", pq.Id);
                                            w.WriteString("header", pq.Header);
                                            w.WriteString("question", pq.Question);
                                            w.WriteBoolean("multiSelect", pq.MultiSelect);
                                            w.WriteBoolean("allowOther", pq.AllowOther);
                                            w.WriteBoolean("skippable", pq.Skippable);
                                            w.WritePropertyName("options");
                                            w.WriteStartArray();
                                            foreach (var opt in pq.Options)
                                            {
                                                w.WriteStartObject();
                                                w.WriteString("id", opt.Id);
                                                w.WriteString("label", opt.Label);
                                                w.WriteString("description", opt.Description);
                                                w.WriteBoolean("recommended", opt.Recommended);
                                                w.WriteString("intent", opt.Intent);
                                                w.WriteEndObject();
                                            }
                                            w.WriteEndArray();
                                            w.WritePropertyName("selectedOptionIds");
                                            w.WriteStartArray();
                                            foreach (var sid in pq.SelectedOptionIds) w.WriteStringValue(sid);
                                            w.WriteEndArray();
                                            w.WriteString("selectedOther", pq.SelectedOther);
                                            w.WriteEndObject();
                                        }
                                        w.WriteEndArray();
                                        w.WriteEndObject();
                                    }
                                    w.WriteEndObject();
                                }
                                w.WriteEndArray();
                                w.WritePropertyName("files");
                                w.WriteStartArray();
                                foreach (var f in snap.Files)
                                {
                                    w.WriteStartObject();
                                    w.WriteString("fileName", f.FileName);
                                    w.WriteString("path", f.Path);
                                    w.WriteNumber("added", f.Added);
                                    w.WriteNumber("removed", f.Removed);
                                    w.WriteString("diffText", f.DiffText);
                                    w.WriteEndObject();
                                }
                                w.WriteEndArray();
                                w.WritePropertyName("queued");
                                w.WriteStartArray();
                                if (snap.Queued != null)
                                {
                                    foreach (var q in snap.Queued)
                                    {
                                        w.WriteStartObject();
                                        w.WriteString("id", q.Id);
                                        w.WriteString("text", q.Text);
                                        w.WriteString("state", q.State);
                                        w.WriteString("mode", q.Mode);
                                        w.WriteNumber("timestamp", q.Timestamp);
                                        w.WriteNumber("imageCount", q.ImageCount);
                                        w.WriteBoolean("managed", q.Managed);
                                        if (!string.IsNullOrEmpty(q.Reason))
                                            w.WriteString("reason", q.Reason);
                                        if (!string.IsNullOrEmpty(q.TargetAgent))
                                            w.WriteString("targetAgent", q.TargetAgent);
                                        w.WriteEndObject();
                                    }
                                }
                                w.WriteEndArray();
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_visual":
                    {
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        string key = root.TryGetProperty("key", out var kEl) ? (kEl.GetString() ?? "").Trim() : "";
                        string file = root.TryGetProperty("file", out var fEl) ? (fEl.GetString() ?? "").Trim() : "";
                        _ = Task.Run(() =>
                        {
                            string lookupId = sessions.GetOrcaNativeId(key) ?? key;
                            var (ok, html, _, size, err) = SessionVisuals.ReadVisualHtml(lookupId, file);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_visual_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteString("file", file);
                                w.WriteNumber("size", size);
                                if (!string.IsNullOrEmpty(html)) w.WriteString("html", html);
                                if (!string.IsNullOrEmpty(err)) w.WriteString("message", err);
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_attach_preview":
                    {
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        string rawPath = root.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "").Trim() : "";
                        string sessionKey = root.TryGetProperty("sessionKey", out var skEl) ? (skEl.GetString() ?? "").Trim() : "";
                        bool full = root.TryGetProperty("full", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                        _ = Task.Run(() =>
                        {
                            var (ok, isImg, missing, name, size, b64, textSnippet, err) = BuildSessionAttachmentPreview(rawPath, full, sessionKey);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_attach_preview_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteBoolean("isImage", isImg);
                                if (missing) w.WriteBoolean("missing", true);
                                w.WriteString("name", name);
                                w.WriteNumber("size", size);
                                if (!string.IsNullOrEmpty(b64)) w.WriteString("dataBase64", b64);
                                if (!string.IsNullOrEmpty(textSnippet)) w.WriteString("textSnippet", textSnippet);
                                if (!string.IsNullOrEmpty(err)) w.WriteString("message", err);
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_attach_chunk":
                    {
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        string uploadId = root.TryGetProperty("uploadId", out var uEl) ? (uEl.GetString() ?? "").Trim() : "";
                        string name = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "").Trim() : "attachment.bin";
                        int index = root.TryGetProperty("index", out var iEl) && iEl.TryGetInt32(out var iv) ? iv : -1;
                        int total = root.TryGetProperty("total", out var totEl) && totEl.TryGetInt32(out var tv) ? tv : 0;
                        string b64 = root.TryGetProperty("dataBase64", out var bEl) ? (bEl.GetString() ?? "").Trim() : "";
                        _ = Task.Run(async () =>
                        {
                            var (ok, done, savedPath, errMsg) = config.AllowRemoteControl
                                ? await HandleSessionAttachmentChunkAsync(uploadId, name, index, total, b64, cts.Token)
                                : (false, false, "", "电脑端未开启远程控制");
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_attach_chunk_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteBoolean("done", done);
                                if (!string.IsNullOrEmpty(savedPath)) w.WriteString("path", savedPath);
                                if (!string.IsNullOrEmpty(errMsg)) w.WriteString("message", errMsg);
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_reply":
                    {
                        string key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                        string text = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                        bool steerNow = root.TryGetProperty("now", out var nEl) && nEl.ValueKind == JsonValueKind.True;
                        bool forceQueue = root.TryGetProperty("queue", out var qEl) && qEl.ValueKind == JsonValueKind.True;
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";

                        List<string> preUploadedPaths = [];
                        if (root.TryGetProperty("attachmentPaths", out var apEl) && apEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in apEl.EnumerateArray())
                            {
                                string p = item.ValueKind == JsonValueKind.String ? (item.GetString() ?? "").Trim() : "";
                                if (p.Length > 0) preUploadedPaths.Add(p);
                            }
                        }
                        List<(string Name, string Base64)> inlineAttachments = [];
                        if (root.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in attEl.EnumerateArray())
                            {
                                if (item.ValueKind != JsonValueKind.Object) continue;
                                string name = item.TryGetProperty("name", out var nm) ? (nm.GetString() ?? "").Trim() : "";
                                string b64 = item.TryGetProperty("dataBase64", out var b64El) ? (b64El.GetString() ?? "").Trim() : "";
                                if (b64.Length > 0 && b64.Length <= 14 * 1024 * 1024)
                                    inlineAttachments.Add((name.Length > 0 ? name : "attachment.bin", b64));
                            }
                        }

                        _ = Task.Run(async () =>
                        {
                            if (!config.AllowRemoteControl)
                            {
                                client.Outbox.Writer.TryWrite(WriteJson(w =>
                                {
                                    w.WriteStartObject();
                                    w.WriteString("type", "session_reply_result");
                                    w.WriteString("reqId", reqId);
                                    w.WriteBoolean("ok", false);
                                    w.WriteString("message", "电脑端未开启远程控制");
                                    w.WriteEndObject();
                                }));
                                return;
                            }

                            var resolvedPaths = new List<string>();
                            string attachDir = GetAiAttachmentsDir();
                            string normAttachRoot = Path.GetFullPath(attachDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                            foreach (var p in preUploadedPaths)
                            {
                                try
                                {
                                    string full = Path.GetFullPath(p);
                                    if (full.StartsWith(normAttachRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                                        resolvedPaths.Add(full);
                                }
                                catch { }
                            }
                            foreach (var (name, b64) in inlineAttachments)
                            {
                                try
                                {
                                    byte[] bytes = Convert.FromBase64String(b64);
                                    if (bytes.Length == 0 || bytes.Length > 10 * 1024 * 1024) continue;
                                    Directory.CreateDirectory(attachDir);
                                    string safeName = SanitizeFileName(name);
                                    string destPath = UniqueFilePath(attachDir, safeName);
                                    await File.WriteAllBytesAsync(destPath, bytes, cts.Token);
                                    resolvedPaths.Add(destPath);
                                }
                                catch { }
                            }

                            bool isOrca = sessions.IsOrcaSession(key);
                            var parts = new List<string>();
                            foreach (var p in resolvedPaths) parts.Add(SessionVisuals.FormatAttachmentReference(isOrca, p));
                            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text.Trim());
                            else if (resolvedPaths.Count > 0) parts.Add("请查看以上附件");
                            string finalText = string.Join("\n", parts);

                            var (ok, message, queuedItem) = await sessions.ReplyToSessionAsync(key, finalText, steerNow, forceQueue, cts.Token);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_reply_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteString("message", message);
                                if (queuedItem != null)
                                {
                                    w.WritePropertyName("queuedItem");
                                    w.WriteStartObject();
                                    w.WriteString("id", queuedItem.Id);
                                    w.WriteString("text", queuedItem.Text);
                                    w.WriteString("state", queuedItem.State);
                                    w.WriteString("mode", queuedItem.Mode);
                                    w.WriteNumber("timestamp", queuedItem.Timestamp);
                                    w.WriteNumber("imageCount", queuedItem.ImageCount);
                                    w.WriteBoolean("managed", queuedItem.Managed);
                                    if (!string.IsNullOrEmpty(queuedItem.Reason))
                                        w.WriteString("reason", queuedItem.Reason);
                                    if (!string.IsNullOrEmpty(queuedItem.TargetAgent))
                                        w.WriteString("targetAgent", queuedItem.TargetAgent);
                                    w.WriteEndObject();
                                }
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_queue_action":
                    {
                        string key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                        string action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "" : "";
                        string itemId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        string text = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        List<string> orderedIds = [];
                        if (root.TryGetProperty("orderedIds", out var oiEl) && oiEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in oiEl.EnumerateArray())
                            {
                                string s = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "").Trim() : "";
                                if (s.Length > 0) orderedIds.Add(s);
                            }
                        }

                        _ = Task.Run(async () =>
                        {
                            if (!config.AllowRemoteControl)
                            {
                                client.Outbox.Writer.TryWrite(WriteJson(w =>
                                {
                                    w.WriteStartObject();
                                    w.WriteString("type", "session_queue_action_result");
                                    w.WriteString("reqId", reqId);
                                    w.WriteBoolean("ok", false);
                                    w.WriteString("message", "电脑端未开启远程控制");
                                    w.WriteEndObject();
                                }));
                                return;
                            }
                            var (ok, message) = await sessions.HandleQueueActionAsync(
                                key, action, itemId, text, [.. orderedIds], cts.Token);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_queue_action_result");
                                w.WriteString("reqId", reqId);
                                w.WriteBoolean("ok", ok);
                                w.WriteString("message", message);
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "session_completions":
                    {
                        string key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                        string mode = root.TryGetProperty("mode", out var mEl) ? mEl.GetString() ?? "slash" : "slash";
                        string query = root.TryGetProperty("query", out var qEl) ? qEl.GetString() ?? "" : "";
                        string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                        int limit = root.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out int lv) ? Math.Clamp(lv, 1, 60) : 28;
                        _ = Task.Run(() =>
                        {
                            var res = sessions.QueryCompletions(key, mode, query, limit);
                            client.Outbox.Writer.TryWrite(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "session_completions_result");
                                w.WriteString("reqId", reqId);
                                w.WriteString("key", res.Key);
                                w.WriteString("mode", res.Mode);
                                w.WriteString("query", res.Query);
                                w.WriteString("workspace", res.Workspace);
                                w.WritePropertyName("items");
                                w.WriteStartArray();
                                foreach (var it in res.Items)
                                {
                                    w.WriteStartObject();
                                    w.WriteString("kind", it.Kind);
                                    w.WriteString("section", it.Section);
                                    w.WriteString("label", it.Label);
                                    w.WriteString("description", it.Description);
                                    w.WriteString("insertText", it.InsertText);
                                    if (!string.IsNullOrEmpty(it.Badge))
                                        w.WriteString("badge", it.Badge);
                                    w.WriteEndObject();
                                }
                                w.WriteEndArray();
                                w.WriteEndObject();
                            }));
                        });
                    }
                    break;
                case "clipboard_push":
                    {
                        string text = root.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                        bool autoPaste = root.TryGetProperty("autoPaste", out var ap) && ap.ValueKind == JsonValueKind.True;
                        bool openUrl = root.TryGetProperty("openUrl", out var ou) && ou.ValueKind == JsonValueKind.True;
                        bool recordInChat = root.TryGetProperty("recordInChat", out var rc) && rc.ValueKind == JsonValueKind.True;
                        ApplyClipboardPush(text, autoPaste, openUrl, recordInChat, client.DeviceId, client.DeviceName);
                    }
                    break;
                case "transfer_cancel":
                    {
                        string id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(id)) CancelTransfer(id, broadcast: false);
                    }
                    break;
                case "cloud_file_get":
                    if (client.IsCloud && client.CustomSend != null && client.CustomSendFile != null)
                    {
                        string txId = root.TryGetProperty("txId", out var txEl) ? txEl.GetString() ?? "" : "";
                        string fileId = root.TryGetProperty("fileId", out var fEl) ? fEl.GetString() ?? "" : "";
                        long offset = root.TryGetProperty("offset", out var offEl) && offEl.TryGetInt64(out var ov) && ov > 0 ? ov : 0;
                        bool thumb = root.TryGetProperty("thumb", out var thEl) && thEl.ValueKind == JsonValueKind.True;
                        if (!string.IsNullOrWhiteSpace(txId) && !string.IsNullOrWhiteSpace(fileId))
                        {
                            _ = Task.Run(() => RunCloudFileDownloadAsync(client, txId, fileId, offset, thumb, cts.Token));
                        }
                    }
                    break;
                case "cloud_file_ack":
                    if (client.IsCloud)
                    {
                        string txId = root.TryGetProperty("txId", out var txEl) ? txEl.GetString() ?? "" : "";
                        long acked = root.TryGetProperty("ackedSeq", out var aEl) && aEl.TryGetInt64(out var av) ? av : 0;
                        if (client.CloudDownloads.TryGetValue(txId, out var dl) && acked > 0)
                        {
                            long prev;
                            do { prev = Volatile.Read(ref dl.AckedSeq); }
                            while (acked > prev && Interlocked.CompareExchange(ref dl.AckedSeq, acked, prev) != prev);
                            try { dl.WindowSignal.Release(); } catch { }
                        }
                    }
                    break;
                case "cloud_file_put":
                    if (client.IsCloud && client.CustomSend != null)
                    {
                        string txId = root.TryGetProperty("txId", out var txEl) ? txEl.GetString() ?? "" : "";
                        string rawName = root.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        long size = root.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
                        string mime = root.TryGetProperty("mime", out var mEl) ? mEl.GetString() ?? "" : "";
                        string source = root.TryGetProperty("source", out var srcEl) ? srcEl.GetString() ?? "file" : "file";
                        string batchId = root.TryGetProperty("batchId", out var bEl) ? bEl.GetString() ?? "" : "";
                        int batchCount = root.TryGetProperty("batchCount", out var bcEl) && bcEl.TryGetInt32(out var bcv) && bcv > 0 ? bcv : 1;
                        if (!string.IsNullOrWhiteSpace(txId))
                        {
                            _ = Task.Run(() => StartCloudFileUploadAsync(client, txId, rawName, size, mime, source, batchId, batchCount, cts.Token));
                        }
                    }
                    break;
                case "cloud_file_end":
                    if (client.IsCloud)
                    {
                        string txId = root.TryGetProperty("txId", out var txEl) ? txEl.GetString() ?? "" : "";
                        bool ok = !root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.False;
                        if (!string.IsNullOrWhiteSpace(txId))
                        {
                            _ = Task.Run(() => FinishCloudFileUploadAsync(client, txId, ok, cts.Token));
                        }
                    }
                    break;
                case "cloud_file_cancel":
                    if (client.IsCloud)
                    {
                        string txId = root.TryGetProperty("txId", out var txEl) ? txEl.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(txId))
                        {
                            if (client.CloudDownloads.TryGetValue(txId, out var dl))
                            {
                                try { dl.Cts.Cancel(); } catch { }
                            }
                            if (client.CloudUploads.TryRemove(txId, out var up))
                            {
                                _ = Task.Run(() => AbortCloudUploadAsync(up, wasCanceled: true));
                            }
                        }
                    }
                    break;
                case "transfer_saved":
                    {
                        string id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        string savedName = root.TryGetProperty("savedName", out var snEl) ? snEl.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(savedName))
                        {
                            List<MobileTransferItem>? snapshot = null;
                            lock (gate)
                            {
                                if (transferIndex.TryGetValue(id, out var existing) && !string.Equals(existing.Name, savedName, StringComparison.Ordinal))
                                {
                                    existing.Name = savedName;
                                    snapshot = [.. transfers];
                                }
                            }
                            if (snapshot != null)
                            {
                                if (!testing) MobileHubStore.SaveTransfers(snapshot);
                                NotifyUi();
                            }
                        }
                    }
                    break;
            }
        }
        catch { }
    }

    void ApplyClipboardPush(string text, bool autoPaste, bool openUrl, bool recordInChat = false, string deviceId = "", string deviceName = "")
    {
        if (string.IsNullOrEmpty(text)) return;
        lastClipText = text;
        lastClipSource = "phone";
        lastClipImageSig = "";
        if (clipboard != null)
            clipboard.RecordFromPhone(text, deviceName, autoPaste);
        else
            PcControlService.WriteClipboardText(text, autoPaste);
        lastClipSeq = PcControlService.ClipboardSequence();
        RecordClipboard("phone", text, notify: !recordInChat, deviceName: deviceName);
        if (openUrl) PcControlService.OpenUrl(text);
        if (recordInChat)
        {
            string trimmed = text.Trim();
            if (trimmed.Length > 0)
            {
                var item = new MobileTransferItem
                {
                    Id = MobileHubStore.NewToken(8),
                    Direction = "phone_to_pc",
                    Name = trimmed,
                    Size = Encoding.UTF8.GetByteCount(trimmed),
                    Mime = "text/plain",
                    LocalPath = "",
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Source = "text",
                    DeviceId = deviceId,
                    DeviceName = deviceName
                };
                RecordTransfer(item);
                SendToDevices(string.IsNullOrEmpty(deviceId) ? null : [deviceId], BuildTransferEventJson("text_message", item));
                string preview = trimmed.Length > 80 ? trimmed[..80] + "…" : trimmed;
                string title = string.IsNullOrWhiteSpace(deviceName) ? "已收到手机消息" : $"已收到 {deviceName} 的消息";
                FireTransferNotification(title, preview, completed: true);
            }
        }
    }

    (bool Ok, string Message, MobileTransferItem? Offered, string? DisplayMode) ExecuteRemoteAction(string action, string payload)
    {
        if (!config.AllowRemoteControl) return (false, "电脑端未开启远程控制", null, null);
        switch (action)
        {
            case "lock":
                PcControlService.LockScreen();
                return (true, "已锁屏", null, null);
            case "screen_off":
                PcControlService.TurnOffDisplay();
                return (true, "已关闭显示器", null, null);
            case "sleep":
                if (!testing)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await Task.Delay(350, cts.Token); } catch { }
                        PcControlService.Sleep();
                    });
                }
                return (true, "电脑即将进入睡眠", null, null);
            case "restart":
                if (!testing)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await Task.Delay(350, cts.Token); } catch { }
                        PcControlService.Restart();
                    });
                }
                return (true, "电脑即将重启", null, null);
            case "shutdown":
                if (!testing)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await Task.Delay(350, cts.Token); } catch { }
                        PcControlService.Shutdown();
                    });
                }
                return (true, "电脑即将关机", null, null);
            case "mute":
                {
                    var (v, m) = PcControlService.ToggleMute();
                    BroadcastVolume(v, m);
                    return (true, m ? "已静音" : "已取消静音", null, null);
                }
            case "volume":
                if (int.TryParse(payload, out int pct))
                {
                    var (v, m) = PcControlService.SetMasterVolume(pct);
                    BroadcastVolume(v, m);
                    return (true, $"音量 {v}%", null, null);
                }
                return (false, "音量参数无效", null, null);
            case "media":
                PcControlService.SendMediaKey(payload);
                if (!testing)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(180, cts.Token);
                            SyncMediaAndVolumeState();
                            await Task.Delay(380, cts.Token);
                            SyncMediaAndVolumeState();
                        }
                        catch { }
                    });
                }
                return (true, "已执行媒体指令", null, null);
            case "hotkey":
                return PcControlService.SendHotkey(payload) ? (true, $"已触发 {payload}", null, null) : (false, "快捷键无效", null, null);
            case "display_mode":
                {
                    if (testing)
                    {
                        string target = string.Equals(payload, "clone", StringComparison.OrdinalIgnoreCase)
                            ? "clone"
                            : string.Equals(payload, "extend", StringComparison.OrdinalIgnoreCase)
                                ? "extend"
                                : (lastDisplayMode == "clone" ? "extend" : "clone");
                        BroadcastDisplayState(target);
                        return (true, target == "clone" ? "已切换为屏幕复制" : "已切换为屏幕扩展", null, target);
                    }
                    var (ok, mode, msg) = PcControlService.SwitchDisplayMode(payload);
                    BroadcastDisplayState(mode);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(600, cts.Token);
                            SyncDisplayState(force: true);
                            await Task.Delay(900, cts.Token);
                            SyncDisplayState(force: false);
                        }
                        catch { }
                    });
                    return (ok, msg, null, mode);
                }
            case "screenshot":
                {
                    var png = PcControlService.CapturePrimaryScreenPng();
                    if (png == null) return (false, "截屏失败", null, null);
                    Directory.CreateDirectory(config.DownloadDir);
                    string name = $"Screen_{DateTime.Now:yyyyMMdd_HHmmss}.png";
                    string filePath = Path.Combine(config.DownloadDir, name);
                    File.WriteAllBytes(filePath, png);
                    var offered = OfferPcFile(filePath, "screenshot");
                    return (true, "截屏已发送到手机", offered, null);
                }
            case "open_url":
                return PcControlService.OpenUrl(payload) ? (true, "已在电脑浏览器打开", null, null) : (false, "无效链接", null, null);
            default:
                return (false, "不支持的控制动作", null, null);
        }
    }

    void SyncMediaAndVolumeState()
    {
        if (testing || !HasForegroundClient()) return;
        try
        {
            bool playing = PcControlService.GetMediaPlaybackState();
            if (!mediaStateInitialized || playing != lastMediaPlaying)
            {
                mediaStateInitialized = true;
                lastMediaPlaying = playing;
                BroadcastMediaState(playing);
            }
            var (vol, muted) = PcControlService.GetMasterVolume();
            if (vol != lastBroadcastVolume || muted != lastBroadcastMuted)
            {
                lastBroadcastVolume = vol;
                lastBroadcastMuted = muted;
                BroadcastVolume(vol, muted);
            }
            SyncDisplayState(force: false);
        }
        catch { }
    }

    void SyncDisplayState(bool force = false)
    {
        if (testing || !HasForegroundClient()) return;
        long now = Environment.TickCount64;
        if (!force && now - lastDisplayCheckMs < 1200) return;
        lastDisplayCheckMs = now;
        try
        {
            string mode = PcControlService.GetDisplayMode();
            if (force || !string.Equals(mode, lastDisplayMode, StringComparison.Ordinal))
            {
                BroadcastDisplayState(mode);
            }
        }
        catch { }
    }

    string BuildDisplayStateJson(string mode)
    {
        var monitors = remoteDesktop.GetMonitors();
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "display_state");
            w.WriteString("displayMode", mode);
            w.WritePropertyName("monitors");
            RemoteDesktopFramePacket.WriteMonitorArray(w, monitors);
            w.WriteEndObject();
        });
    }

    void BroadcastDisplayState(string mode)
    {
        lastDisplayMode = mode;
        lastDisplayCheckMs = Environment.TickCount64;
        if (!HasForegroundClient()) return;
        BroadcastForeground(BuildDisplayStateJson(mode));
    }

    static string BuildVolumeStateJson(int volume, bool muted) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "volume_state");
        w.WriteNumber("volume", volume);
        w.WriteBoolean("muted", muted);
        w.WriteEndObject();
    });

    void BroadcastVolume(int volume, bool muted)
    {
        lastBroadcastVolume = volume;
        lastBroadcastMuted = muted;
        if (!HasForegroundClient()) return;
        BroadcastForeground(BuildVolumeStateJson(volume, muted));
    }

    static string BuildMediaStateJson(bool playing) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "media_state");
        w.WriteBoolean("playing", playing);
        w.WriteEndObject();
    });

    void BroadcastMediaState(bool playing)
    {
        lastMediaPlaying = playing;
        mediaStateInitialized = true;
        if (!HasForegroundClient()) return;
        BroadcastForeground(BuildMediaStateJson(playing));
    }

    async Task HandlePairQrAsync(NetworkStream stream, byte[] body, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string pairToken = root.TryGetProperty("pairToken", out var pt) ? pt.GetString() ?? "" : "";
        string deviceId = root.TryGetProperty("deviceId", out var did) ? did.GetString() ?? "" : "";
        string deviceName = root.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "MobileHub" : "MobileHub";

        bool valid;
        lock (gate) valid = !string.IsNullOrEmpty(pairToken) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pairToken), Encoding.UTF8.GetBytes(currentPairToken));
        if (!valid)
        {
            await WriteHttpJsonAsync(stream, 403, """{"ok":false,"error":"配对码已过期，请刷新电脑二维码重试"}""", ct);
            return;
        }
        var trusted = IssueTrustedDevice(deviceId, deviceName);
        await WritePairSuccessAsync(stream, trusted, ct);
    }

    async Task HandlePairPinAsync(NetworkStream stream, byte[] body, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string pin = root.TryGetProperty("pin", out var p) ? (p.GetString() ?? "").Trim() : "";
        string deviceId = root.TryGetProperty("deviceId", out var did) ? did.GetString() ?? "" : "";
        string deviceName = root.TryGetProperty("deviceName", out var dn) ? dn.GetString() ?? "MobileHub" : "MobileHub";

        bool valid;
        lock (gate) valid = pin.Length == 6 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pin), Encoding.UTF8.GetBytes(currentPairPin));
        if (!valid)
        {
            await WriteHttpJsonAsync(stream, 403, """{"ok":false,"error":"6 位配对码不正确"}""", ct);
            return;
        }
        var trusted = IssueTrustedDevice(deviceId, deviceName);
        await WritePairSuccessAsync(stream, trusted, ct);
    }

    TrustedMobileDevice IssueTrustedDevice(string deviceId, string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) deviceId = MobileHubStore.NewToken(8);
        if (string.IsNullOrWhiteSpace(deviceName)) deviceName = "MobileHub";
        lock (gate)
        {
            var existing = config.TrustedDevices.FirstOrDefault(d => d.Id == deviceId);
            if (existing != null)
            {
                existing.Name = deviceName;
                existing.PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!testing) MobileHubStore.Save(config);
                NotifyUi();
                return existing;
            }
            var created = new TrustedMobileDevice
            {
                Id = deviceId,
                Name = deviceName,
                Token = MobileHubStore.NewToken(24),
                PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            config.TrustedDevices.Add(created);
            if (!testing) MobileHubStore.Save(config);
            NotifyUi();
            return created;
        }
    }

    Task WritePairSuccessAsync(NetworkStream stream, TrustedMobileDevice device, CancellationToken ct) =>
        WriteHttpJsonAsync(stream, 200, WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("token", device.Token);
            w.WriteString("hostId", config.HostId);
            w.WriteString("name", MachineName);
            w.WriteNumber("port", Port);
            w.WritePropertyName("relay");
            WriteRelayBody(w);
            w.WriteEndObject();
        }), ct);

    sealed class SessionChunkUpload
    {
        public required string TempPath;
        public required string FileName;
        public required int TotalChunks;
        public int NextIndex;
        public long TotalBytes;
        public long LastUpdatedTick;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    readonly ConcurrentDictionary<string, SessionChunkUpload> sessionChunkUploads = new(StringComparer.Ordinal);

    string GetAiAttachmentsDir() => Path.Combine(config.DownloadDir, "ai-attachments");

    static bool HasValidImageMagicHeader(ReadOnlySpan<byte> hdr)
    {
        if (hdr.Length < 4) return false;
        // PNG: 89 50 4E 47
        if (hdr[0] == 0x89 && hdr[1] == 0x50 && hdr[2] == 0x4E && hdr[3] == 0x47) return true;
        // JPEG: FF D8 FF
        if (hdr[0] == 0xFF && hdr[1] == 0xD8 && hdr[2] == 0xFF) return true;
        // GIF: GIF8
        if (hdr[0] == 0x47 && hdr[1] == 0x49 && hdr[2] == 0x46 && hdr[3] == 0x38) return true;
        // BMP: BM
        if (hdr[0] == 0x42 && hdr[1] == 0x4D) return true;
        // WebP: RIFF....WEBP
        if (hdr.Length >= 12 && hdr[0] == 0x52 && hdr[1] == 0x49 && hdr[2] == 0x46 && hdr[3] == 0x46 &&
            hdr[8] == 0x57 && hdr[9] == 0x45 && hdr[10] == 0x42 && hdr[11] == 0x50) return true;
        return false;
    }

    static bool HasValidImageMagicHeader(string filePath)
    {
        try
        {
            Span<byte> hdr = stackalloc byte[12];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int n = fs.Read(hdr);
            return HasValidImageMagicHeader(hdr[..n]);
        }
        catch { return false; }
    }

    static bool IsSafeNonSystemImagePath(string rawPath, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        try
        {
            string trimmed = rawPath.Trim().Trim('"');
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
                return false;
            string norm = Path.GetFullPath(trimmed);
            if (norm.Length < 4 || !char.IsLetter(norm[0]) || norm[1] != ':' || norm[2] != '\\')
                return false;
            string ext = Path.GetExtension(norm).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp"))
                return false;
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string progFiles86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            bool inSystemDir =
                (!string.IsNullOrEmpty(winDir) && norm.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(progFiles) && norm.StartsWith(progFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(progFiles86) && norm.StartsWith(progFiles86 + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                norm.Contains(@"\.ssh\", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains(@"\.aws\", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains(@"\.gnupg\", StringComparison.OrdinalIgnoreCase);
            if (inSystemDir) return false;
            normalized = norm;
            return true;
        }
        catch { return false; }
    }

    bool IsAllowedSessionPreviewPath(string rawPath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        try
        {
            string trimmed = rawPath.Trim().Trim('"');
            // Never allow UNC network shares or Win32 device paths.
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
                return false;
            string normalized = Path.GetFullPath(trimmed);
            if (normalized.Length < 4 || !char.IsLetter(normalized[0]) || normalized[1] != ':' || normalized[2] != '\\')
                return false;
            if (!File.Exists(normalized)) return false;
            if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
                return false;

            string ext = Path.GetExtension(normalized).ToLowerInvariant();
            bool isImageExt = ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp";
            if (isImageExt)
            {
                if (IsSafeNonSystemImagePath(normalized, out _) && HasValidImageMagicHeader(normalized))
                {
                    fullPath = normalized;
                    return true;
                }
                return false;
            }

            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] allowedRoots =
            [
                GetAiAttachmentsDir(),
                config.DownloadDir,
                Path.Combine(appData, "orca", "agy-sessions"),
                Path.Combine(appData, "orca", "agent-session-attachments"),
                Path.Combine(userHome, ".gemini"),
                Path.Combine(userHome, ".codex"),
                Path.Combine(userHome, "Downloads"),
                Path.Combine(userHome, "Desktop"),
                Path.Combine(userHome, "Pictures"),
                Path.Combine(userHome, "Documents")
            ];
            foreach (var root in allowedRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (normalized.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    fullPath = normalized;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    (bool Ok, bool IsImage, bool Missing, string Name, long Size, string DataBase64, string TextSnippet, string Error) BuildSessionAttachmentPreview(string rawPath, bool full, string? sessionKey = null)
    {
        if (!IsAllowedSessionPreviewPath(rawPath, out string fullPath))
        {
            // Zero-disk-junk recovery: if a temporary Codex ImageView screenshot was deleted from disk,
            // extract the exact original bytes strictly in memory from the session's Codex rollout JSONL.
            if (IsSafeNonSystemImagePath(rawPath, out string safeImgPath) && !File.Exists(safeImgPath))
            {
                string name = Path.GetFileName(safeImgPath);
                byte[]? recovered = sessions?.TryRecoverMissingSessionImageBytes(safeImgPath, sessionKey);
                if (recovered != null && HasValidImageMagicHeader(recovered))
                {
                    try
                    {
                        long size = recovered.Length;
                        byte[]? outBytes;
                        if (!full)
                        {
                            if (size <= 160 * 1024)
                                outBytes = recovered;
                            else
                            {
                                outBytes = ThumbnailCache.GenerateFitJpegFromBytes(recovered, 960, 960, quality: 84);
                                if (outBytes != null && outBytes.Length > 380 * 1024)
                                    outBytes = ThumbnailCache.GenerateFitJpegFromBytes(recovered, 720, 720, quality: 80);
                                if (outBytes == null || outBytes.Length == 0)
                                    outBytes = size <= 1800 * 1024 ? recovered : null;
                            }
                        }
                        else
                        {
                            if (size <= 1800 * 1024)
                                outBytes = recovered;
                            else
                                outBytes = ThumbnailCache.GenerateFitJpegFromBytes(recovered, 1920, 1920, quality: 90);
                        }

                        if (outBytes != null && outBytes.Length > 0 && outBytes.Length <= 2400 * 1024)
                            return (true, true, false, name, size, Convert.ToBase64String(outBytes), "", "");
                    }
                    catch { }
                }
                return (false, true, true, name, 0, "", "", "临时图片已清理");
            }
            bool fileMissing = true;
            try { fileMissing = !File.Exists(rawPath.Trim().Trim('"')); } catch { }
            return (false, false, fileMissing, Path.GetFileName(rawPath), 0, "", "", fileMissing ? "文件已移除" : "文件不可预览或已移除");
        }
        try
        {
            var info = new FileInfo(fullPath);
            string name = info.Name;
            long size = info.Length;
            string ext = info.Extension.ToLowerInvariant();
            bool isImg = ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp";

            if (isImg)
            {
                byte[]? bytes = null;
                if (!full)
                {
                    if (size <= 160 * 1024 && ext is ".jpg" or ".jpeg" or ".webp" or ".png")
                        bytes = File.ReadAllBytes(fullPath);
                    else
                    {
                        bytes = ThumbnailCache.GenerateFitJpeg(fullPath, 960, 960, quality: 84);
                        if (bytes != null && bytes.Length > 380 * 1024)
                            bytes = ThumbnailCache.GenerateFitJpeg(fullPath, 720, 720, quality: 80);
                        if (bytes == null || bytes.Length == 0)
                        {
                            bytes = ThumbnailCache.GenerateFitPng(fullPath, 420, 420);
                            if (bytes != null && bytes.Length > 320 * 1024)
                                bytes = ThumbnailCache.GenerateFitPng(fullPath, 260, 260);
                        }
                    }
                }
                else
                {
                    if (size <= 1800 * 1024 && ext is ".jpg" or ".jpeg" or ".webp" or ".png" or ".gif")
                        bytes = File.ReadAllBytes(fullPath);
                    else
                    {
                        bytes = ThumbnailCache.GenerateFitJpeg(fullPath, 1920, 1920, quality: 90);
                        if (bytes == null || bytes.Length == 0)
                            bytes = ThumbnailCache.GenerateFitPng(fullPath, 1280, 1280);
                    }
                }

                if (bytes == null || bytes.Length == 0 || bytes.Length > 2400 * 1024)
                    return (true, true, false, name, size, "", "", "图片过大无法生成预览");
                return (true, true, false, name, size, Convert.ToBase64String(bytes), "", "");
            }

            string textSnippet = "";
            if (full && size > 0 && size <= 512 * 1024 &&
                ext is ".txt" or ".md" or ".json" or ".log" or ".cs" or ".dart" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".yaml" or ".yml" or ".xml" or ".csv" or ".css" or ".html" or ".ps1" or ".sh" or ".sql" or ".ini" or ".toml")
            {
                try
                {
                    using var sr = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var buf = new char[4000];
                    int n = sr.Read(buf, 0, buf.Length);
                    if (n > 0)
                        textSnippet = DeskHub.Scheduling.DefaultScheduleActionRuntime.RedactSecrets(new string(buf, 0, n));
                }
                catch { }
            }
            return (true, false, false, name, size, "", textSnippet, "");
        }
        catch (Exception ex)
        {
            return (false, false, false, Path.GetFileName(rawPath), 0, "", "", ex.Message);
        }
    }

    async Task<(bool Ok, bool Done, string Path, string Error)> HandleSessionAttachmentChunkAsync(
        string uploadId, string name, int index, int total, string dataBase64, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || uploadId.Length > 64 || index < 0 || total <= 0 || total > 256 || index >= total)
            return (false, false, "", "分片参数无效");

        // Prune stale unfinished uploads older than 5 minutes
        long now = Environment.TickCount64;
        foreach (var kv in sessionChunkUploads)
        {
            if (now - kv.Value.LastUpdatedTick > 300_000 && sessionChunkUploads.TryRemove(kv.Key, out var stale))
            {
                try { if (File.Exists(stale.TempPath)) File.Delete(stale.TempPath); } catch { }
            }
        }

        byte[] chunk;
        try
        {
            chunk = Convert.FromBase64String(dataBase64);
        }
        catch
        {
            return (false, false, "", "附件分片解码失败");
        }
        if (chunk.Length == 0 || chunk.Length > 384 * 1024)
            return (false, false, "", "附件分片大小异常");

        string attachDir = GetAiAttachmentsDir();
        Directory.CreateDirectory(attachDir);

        SessionChunkUpload state;
        if (index == 0)
        {
            string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(name) ? "attachment.bin" : name);
            string tmpPath = Path.Combine(attachDir, $".tmp_{MobileHubStore.NewToken(8)}_{safeName}");
            state = new SessionChunkUpload
            {
                TempPath = tmpPath,
                FileName = safeName,
                TotalChunks = total,
                NextIndex = 0,
                TotalBytes = 0,
                LastUpdatedTick = now
            };
            if (sessionChunkUploads.TryRemove(uploadId, out var prev))
            {
                try { if (File.Exists(prev.TempPath)) File.Delete(prev.TempPath); } catch { }
            }
            sessionChunkUploads[uploadId] = state;
        }
        else if (!sessionChunkUploads.TryGetValue(uploadId, out state!))
        {
            return (false, false, "", "附件上传会话已失效，请重试");
        }

        await state.Gate.WaitAsync(ct);
        try
        {
            if (state.TotalChunks != total || index != state.NextIndex)
                return (false, false, "", "附件分片顺序不一致");
            if (state.TotalBytes + chunk.Length > 25L * 1024 * 1024)
                return (false, false, "", "单个附件不能超过 25MB");

            await using (var fs = new FileStream(state.TempPath, FileMode.Append, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await fs.WriteAsync(chunk, ct);
            }
            state.NextIndex++;
            state.TotalBytes += chunk.Length;
            state.LastUpdatedTick = Environment.TickCount64;

            if (state.NextIndex < state.TotalChunks)
                return (true, false, "", "");

            sessionChunkUploads.TryRemove(uploadId, out _);
            string destPath = UniqueFilePath(attachDir, state.FileName);
            File.Move(state.TempPath, destPath);
            return (true, true, destPath, "");
        }
        catch (Exception ex)
        {
            sessionChunkUploads.TryRemove(uploadId, out _);
            try { if (File.Exists(state.TempPath)) File.Delete(state.TempPath); } catch { }
            return (false, false, "", "写入附件失败：" + ex.Message);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    async Task HandleSessionAttachmentUploadAsync(NetworkStream stream, byte[] leftover, long contentLength, Dictionary<string, string> query, CancellationToken ct)
    {
        if (contentLength <= 0 || contentLength > 30L * 1024 * 1024)
        {
            await WriteHttpJsonAsync(stream, 400, """{"ok":false,"error":"invalid_size"}""", ct);
            return;
        }
        string rawName = query.TryGetValue("name", out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"attach_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        string safeName = SanitizeFileName(rawName);
        string attachDir = GetAiAttachmentsDir();
        Directory.CreateDirectory(attachDir);
        string destPath = UniqueFilePath(attachDir, safeName);
        long remaining = contentLength;
        try
        {
            await using var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            if (leftover.Length > 0)
            {
                int take = (int)Math.Min(leftover.Length, remaining);
                await fs.WriteAsync(leftover.AsMemory(0, take), ct);
                remaining -= take;
            }
            var buffer = new byte[64 * 1024];
            while (remaining > 0)
            {
                int want = (int)Math.Min(buffer.Length, remaining);
                int read = await stream.ReadAsync(buffer.AsMemory(0, want), ct);
                if (read <= 0) throw new EndOfStreamException();
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                remaining -= read;
            }
        }
        catch
        {
            try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            await WriteHttpJsonAsync(stream, 500, """{"ok":false,"error":"upload_failed"}""", ct);
            return;
        }

        await WriteHttpJsonAsync(stream, 200, WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("path", destPath);
            w.WriteString("name", Path.GetFileName(destPath));
            w.WriteEndObject();
        }), ct);
    }

    async Task HandleFileUploadAsync(NetworkStream stream, byte[] leftover, long contentLength, Dictionary<string, string> query, TrustedMobileDevice sender, CancellationToken ct)
    {
        if (contentLength <= 0 || contentLength > 2L * 1024 * 1024 * 1024)
        {
            await WriteHttpJsonAsync(stream, 400, """{"ok":false,"error":"invalid_size"}""", ct);
            return;
        }
        string rawName = query.TryGetValue("name", out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        string safeName = SanitizeFileName(rawName);
        string mime = query.TryGetValue("mime", out var m) && !string.IsNullOrWhiteSpace(m) ? m : GuessMime(safeName);
        string source = query.TryGetValue("source", out var s) && !string.IsNullOrWhiteSpace(s) ? s : "file";
        string batchId = query.TryGetValue("batchId", out var b) && !string.IsNullOrWhiteSpace(b) ? b : MobileHubStore.NewToken(6);
        int batchCount = query.TryGetValue("batchCount", out var bc) && int.TryParse(bc, out var parsedBc) && parsedBc > 0 ? parsedBc : 1;

        var active = new ActiveTransfer
        {
            Id = MobileHubStore.NewToken(8),
            Direction = "phone_to_pc",
            Name = safeName,
            Source = source,
            DeviceId = sender.Id,
            DeviceName = sender.Name,
            Size = contentLength,
            Status = "transferring",
            UpdatedAt = Environment.TickCount64
        };
        BatchTracker tracker;
        bool shouldNotifyStart = false;
        lock (gate)
        {
            activeTransfers.Insert(0, active);
            TrimActiveLocked();
            if (!batches.TryGetValue(batchId, out tracker!))
            {
                tracker = new BatchTracker { Total = batchCount, FirstName = safeName };
                batches[batchId] = tracker;
            }
            tracker.TotalBytes += contentLength;
            if (!tracker.StartNotified)
            {
                tracker.StartNotified = true;
                shouldNotifyStart = true;
            }
        }
        NotifyTransferUiThrottled(force: true);
        if (shouldNotifyStart)
        {
            string kindLabel = source == "photo" ? "照片" : source == "scan" ? "文档" : "文件";
            string startTitle = batchCount > 1 ? $"手机正在发送 {batchCount} 个{kindLabel}" : $"手机正在发送{kindLabel}";
            string startBody = batchCount > 1 ? $"{safeName} 等 {batchCount} 项" : $"{safeName} ({FormatBytes(contentLength)})";
            FireTransferNotification(startTitle, startBody, completed: false);
        }

        Directory.CreateDirectory(config.DownloadDir);
        string destPath = UniqueFilePath(config.DownloadDir, safeName);
        long remaining = contentLength;
        long received = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transferCts[active.Id] = localCts;
        var uct = localCts.Token;
        try
        {
            await using (var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                if (leftover.Length > 0)
                {
                    int take = (int)Math.Min(leftover.Length, remaining);
                    await fs.WriteAsync(leftover.AsMemory(0, take), uct);
                    remaining -= take;
                    received += take;
                    active.Transferred = received;
                    active.BytesPerSec = received / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    active.UpdatedAt = Environment.TickCount64;
                }
                var buffer = new byte[64 * 1024];
                while (remaining > 0)
                {
                    int want = (int)Math.Min(buffer.Length, remaining);
                    int read = await stream.ReadAsync(buffer.AsMemory(0, want), uct);
                    if (read <= 0) throw new EndOfStreamException();
                    await fs.WriteAsync(buffer.AsMemory(0, read), uct);
                    remaining -= read;
                    received += read;
                    active.Transferred = received;
                    active.BytesPerSec = received / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    active.UpdatedAt = Environment.TickCount64;
                    NotifyTransferUiThrottled();
                }
            }
            active.Status = "done";
            active.Transferred = contentLength;
            active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);
        }
        catch (Exception)
        {
            bool wasCanceled = localCts.IsCancellationRequested && !ct.IsCancellationRequested;
            if (!wasCanceled)
            {
                lock (gate) wasCanceled = canceledTransferIds.Contains(active.Id);
            }
            try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            active.Status = wasCanceled ? "canceled" : "failed";
            active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);
            throw;
        }
        finally
        {
            transferCts.TryRemove(active.Id, out _);
        }

        var item = new MobileTransferItem
        {
            Id = active.Id,
            Direction = "phone_to_pc",
            Name = Path.GetFileName(destPath),
            Size = contentLength,
            Mime = mime,
            LocalPath = destPath,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Source = source,
            DeviceId = sender.Id,
            DeviceName = sender.Name
        };
        active.LocalPath = destPath;
        if (!testing && ThumbnailCache.IsImageFile(item.Name, item.Source))
            ThumbnailCache.RequestAsync(item.Id, item.LocalPath, _ => NotifyUi());
        RecordTransfer(item);
        SendToDevices(string.IsNullOrEmpty(sender.Id) ? null : [sender.Id], BuildTransferEventJson("file_received", item));

        bool shouldNotifyDone = false;
        int doneTotal = 1;
        long doneBytes = contentLength;
        string doneFirst = item.Name;
        lock (gate)
        {
            tracker.Completed++;
            if (!tracker.EndNotified && tracker.Completed >= tracker.Total)
            {
                tracker.EndNotified = true;
                shouldNotifyDone = true;
                doneTotal = tracker.Total;
                doneBytes = tracker.TotalBytes;
                doneFirst = tracker.FirstName;
                batches.Remove(batchId);
            }
        }
        if (shouldNotifyDone)
        {
            string fromLabel = string.IsNullOrWhiteSpace(sender.Name) ? "手机" : sender.Name;
            string doneTitle = doneTotal > 1 ? $"已接收 {fromLabel} 的 {doneTotal} 个文件" : $"已收到 {fromLabel} 的文件";
            string doneBody = doneTotal > 1
                ? $"{doneFirst} 等共 {FormatBytes(doneBytes)}"
                : $"{item.Name} ({FormatBytes(item.Size)})";
            FireTransferNotification(doneTitle, doneBody, completed: true);
        }

        await WriteHttpJsonAsync(stream, 200, WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("id", item.Id);
            w.WriteString("name", item.Name);
            w.WriteString("savedPath", item.LocalPath);
            w.WriteNumber("size", item.Size);
            w.WriteEndObject();
        }), ct);
    }

    async Task HandleFileThumbAsync(NetworkStream stream, string id, CancellationToken ct)
    {
        MobileTransferItem? item;
        lock (gate) transferIndex.TryGetValue(id, out item);
        if (item == null || !ThumbnailCache.IsImageFile(item.Name, item.Source))
        {
            await WriteHttpJsonAsync(stream, 404, """{"ok":false,"error":"thumb_not_available"}""", ct);
            return;
        }
        string mime = "image/jpeg";
        var bytes = await Task.Run(() => ThumbnailCache.GetOrCreatePreviewSync(item.Id, item.LocalPath, out mime), ct);
        if (bytes == null || bytes.Length == 0)
        {
            await WriteHttpJsonAsync(stream, 404, """{"ok":false,"error":"thumb_decode_failed"}""", ct);
            return;
        }
        string header = $"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {bytes.Length}\r\nCache-Control: public, max-age=86400\r\nConnection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headBytes, ct);
        await stream.WriteAsync(bytes, ct);
    }

    async Task RunCloudFileDownloadAsync(WsClient client, string txId, string fileId, long offset, bool thumb, CancellationToken ct)
    {
        if (client.CustomSend == null || client.CustomSendFile == null) return;

        async Task SendCtrlAsync(string json, CancellationToken token)
        {
            try { await client.CustomSend(json, token); } catch { }
        }

        if (thumb)
        {
            MobileTransferItem? thumbItem;
            lock (gate) transferIndex.TryGetValue(fileId, out thumbItem);
            if (thumbItem == null || !ThumbnailCache.IsImageFile(thumbItem.Name, thumbItem.Source))
            {
                await SendCtrlAsync(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "cloud_file_meta");
                    w.WriteString("txId", txId);
                    w.WriteBoolean("ok", false);
                    w.WriteNumber("status", 404);
                    w.WriteString("error", "thumb_not_available");
                    w.WriteEndObject();
                }), ct);
                return;
            }
            string thumbMime = "image/jpeg";
            var thumbBytes = await Task.Run(() => ThumbnailCache.GetOrCreatePreviewSync(thumbItem.Id, thumbItem.LocalPath, out thumbMime), ct);
            if (thumbBytes == null || thumbBytes.Length == 0)
            {
                await SendCtrlAsync(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "cloud_file_meta");
                    w.WriteString("txId", txId);
                    w.WriteBoolean("ok", false);
                    w.WriteNumber("status", 404);
                    w.WriteString("error", "thumb_decode_failed");
                    w.WriteEndObject();
                }), ct);
                return;
            }
            await SendCtrlAsync(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "cloud_file_meta");
                w.WriteString("txId", txId);
                w.WriteBoolean("ok", true);
                w.WriteNumber("size", thumbBytes.Length);
                w.WriteNumber("offset", 0);
                w.WriteString("mime", thumbMime);
                w.WriteString("name", thumbItem.Name);
                w.WriteEndObject();
            }), ct);
            uint seq = 0;
            for (int pos = 0; pos < thumbBytes.Length; pos += CloudFileChunkSize)
            {
                int len = Math.Min(CloudFileChunkSize, thumbBytes.Length - pos);
                var frame = WanProtocol.EncodeFileChunk(txId, ++seq, thumbBytes.AsSpan(pos, len));
                await client.CustomSendFile(frame, ct);
            }
            await SendCtrlAsync(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "cloud_file_end");
                w.WriteString("txId", txId);
                w.WriteBoolean("ok", true);
                w.WriteNumber("total", thumbBytes.Length);
                w.WriteEndObject();
            }), ct);
            return;
        }

        MobileTransferItem? item;
        lock (gate)
        {
            transferIndex.TryGetValue(fileId, out item);
            if (item != null && File.Exists(item.LocalPath))
                canceledTransferIds.Remove(fileId);
        }
        if (item == null || !File.Exists(item.LocalPath))
        {
            await SendCtrlAsync(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "cloud_file_meta");
                w.WriteString("txId", txId);
                w.WriteBoolean("ok", false);
                w.WriteNumber("status", 404);
                w.WriteString("error", "file_not_found");
                w.WriteEndObject();
            }), ct);
            return;
        }

        var info = new FileInfo(item.LocalPath);
        long totalLen = info.Length;
        long rangeStart = offset > 0 && offset < totalLen ? offset : 0;

        ActiveTransfer? active;
        lock (gate)
        {
            active = activeTransfers.FirstOrDefault(a => a.Id == fileId);
            if (active == null)
            {
                active = new ActiveTransfer
                {
                    Id = fileId,
                    Direction = "pc_to_phone",
                    Name = item.Name,
                    Source = item.Source,
                    LocalPath = item.LocalPath,
                    DeviceId = item.DeviceId,
                    DeviceName = item.DeviceName,
                    Size = totalLen,
                    Transferred = rangeStart,
                    Status = "transferring",
                    UpdatedAt = Environment.TickCount64
                };
                activeTransfers.Insert(0, active);
                TrimActiveLocked();
            }
            else
            {
                active.Status = "transferring";
                active.Transferred = rangeStart;
                active.UpdatedAt = Environment.TickCount64;
            }
        }
        NotifyTransferUiThrottled(force: true);

        // Cancel any previous stalled cloud download attempt for the same file on this client before resuming.
        foreach (var prev in client.CloudDownloads.Values.ToArray())
        {
            if (string.Equals(prev.FileId, fileId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(prev.TxId, txId, StringComparison.Ordinal))
            {
                try { prev.Cts.Cancel(); } catch { }
            }
        }

        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = new CloudDownloadSession(txId, fileId, localCts);
        client.CloudDownloads[txId] = session;
        transferCts[fileId] = localCts;
        var dct = localCts.Token;

        try
        {
            await SendCtrlAsync(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "cloud_file_meta");
                w.WriteString("txId", txId);
                w.WriteBoolean("ok", true);
                w.WriteNumber("size", totalLen);
                w.WriteNumber("offset", rangeStart);
                w.WriteString("mime", item.Mime);
                w.WriteString("name", item.Name);
                w.WriteEndObject();
            }), dct);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            long sentThisRun = 0;
            uint seq = 0;
            var buf = new byte[CloudFileChunkSize];

            await using var fs = new FileStream(item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, CloudFileChunkSize, useAsync: true);
            if (rangeStart > 0) fs.Seek(rangeStart, SeekOrigin.Begin);

            int read;
            while ((read = await fs.ReadAsync(buf, dct)) > 0)
            {
                uint nextSeq = ++seq;
                while (nextSeq - Volatile.Read(ref session.AckedSeq) > CloudFileWindowChunks)
                {
                    if (!await session.WindowSignal.WaitAsync(TimeSpan.FromSeconds(20), dct))
                        throw new TimeoutException("cloud_file_ack_timeout");
                }
                var frame = WanProtocol.EncodeFileChunk(txId, nextSeq, buf.AsSpan(0, read));
                await client.CustomSendFile(frame, dct);

                sentThisRun += read;
                active.Transferred = rangeStart + sentThisRun;
                active.BytesPerSec = sentThisRun / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                active.UpdatedAt = Environment.TickCount64;
                NotifyTransferUiThrottled();
            }

            await SendCtrlAsync(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "cloud_file_end");
                w.WriteString("txId", txId);
                w.WriteBoolean("ok", true);
                w.WriteNumber("total", totalLen);
                w.WriteEndObject();
            }), dct);

            active.Status = "done";
            active.Transferred = totalLen;
            active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);
        }
        catch (Exception ex)
        {
            bool isCurrentAttempt = transferCts.TryGetValue(fileId, out var curCts) && ReferenceEquals(curCts, localCts);
            bool wasCanceled = localCts.IsCancellationRequested && !ct.IsCancellationRequested;
            if (!wasCanceled)
            {
                lock (gate) wasCanceled = canceledTransferIds.Contains(fileId);
            }
            if (isCurrentAttempt)
            {
                active.Status = wasCanceled ? "canceled" : "failed";
                active.UpdatedAt = Environment.TickCount64;
                NotifyTransferUiThrottled(force: true);
            }
            await SendCtrlAsync(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "cloud_file_end");
                w.WriteString("txId", txId);
                w.WriteBoolean("ok", false);
                w.WriteString("error", wasCanceled ? "canceled" : ex.Message);
                w.WriteEndObject();
            }), CancellationToken.None);
        }
        finally
        {
            client.CloudDownloads.TryRemove(txId, out _);
            transferCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(fileId, localCts));
            try { session.WindowSignal.Dispose(); } catch { }
        }
    }

    async Task StartCloudFileUploadAsync(
        WsClient client,
        string txId,
        string rawName,
        long size,
        string mime,
        string source,
        string batchId,
        int batchCount,
        CancellationToken ct)
    {
        if (client.CustomSend == null) return;
        async Task SendReadyAsync(bool ok, string? error = null)
        {
            try
            {
                await client.CustomSend(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "cloud_file_put_ready");
                    w.WriteString("txId", txId);
                    w.WriteBoolean("ok", ok);
                    if (ok)
                    {
                        w.WriteNumber("chunkSize", CloudFileChunkSize);
                        w.WriteNumber("window", CloudFileWindowChunks);
                    }
                    else if (!string.IsNullOrEmpty(error))
                    {
                        w.WriteString("error", error);
                    }
                    w.WriteEndObject();
                }), ct);
            }
            catch { }
        }

        if (size <= 0 || size > 2L * 1024 * 1024 * 1024)
        {
            await SendReadyAsync(false, "invalid_size");
            return;
        }

        string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(rawName) ? $"file_{DateTime.Now:yyyyMMdd_HHmmss}.bin" : rawName);
        string resolvedMime = string.IsNullOrWhiteSpace(mime) ? GuessMime(safeName) : mime;
        string resolvedSource = string.IsNullOrWhiteSpace(source) ? "file" : source;
        string resolvedBatchId = string.IsNullOrWhiteSpace(batchId) ? MobileHubStore.NewToken(6) : batchId;

        var active = new ActiveTransfer
        {
            Id = MobileHubStore.NewToken(8),
            Direction = "phone_to_pc",
            Name = safeName,
            Source = resolvedSource,
            DeviceId = client.DeviceId,
            DeviceName = client.DeviceName,
            Size = size,
            Status = "transferring",
            UpdatedAt = Environment.TickCount64
        };

        BatchTracker tracker;
        bool shouldNotifyStart = false;
        lock (gate)
        {
            activeTransfers.Insert(0, active);
            TrimActiveLocked();
            if (!batches.TryGetValue(resolvedBatchId, out tracker!))
            {
                tracker = new BatchTracker { Total = batchCount, FirstName = safeName };
                batches[resolvedBatchId] = tracker;
            }
            tracker.TotalBytes += size;
            if (!tracker.StartNotified)
            {
                tracker.StartNotified = true;
                shouldNotifyStart = true;
            }
        }
        NotifyTransferUiThrottled(force: true);
        if (shouldNotifyStart)
        {
            string kindLabel = resolvedSource == "photo" ? "照片" : resolvedSource == "scan" ? "文档" : "文件";
            string startTitle = batchCount > 1 ? $"手机正在发送 {batchCount} 个{kindLabel}" : $"手机正在发送{kindLabel}";
            string startBody = batchCount > 1 ? $"{safeName} 等 {batchCount} 项" : $"{safeName} ({FormatBytes(size)})";
            FireTransferNotification(startTitle, startBody, completed: false);
        }

        FileStream? fs = null;
        string destPath = "";
        try
        {
            Directory.CreateDirectory(config.DownloadDir);
            destPath = UniqueFilePath(config.DownloadDir, safeName);
            fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CloudFileChunkSize, useAsync: true);
        }
        catch (Exception ex)
        {
            try { fs?.Dispose(); } catch { }
            active.Status = "failed";
            active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);
            await SendReadyAsync(false, ex.Message);
            return;
        }

        var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = new CloudUploadSession(txId, active, tracker, resolvedBatchId, destPath, resolvedMime, resolvedSource, size, fs, localCts);
        client.CloudUploads[txId] = session;
        transferCts[active.Id] = localCts;
        localCts.Token.Register(() =>
        {
            if (client.CloudUploads.TryRemove(txId, out var canceledUp))
            {
                _ = Task.Run(async () =>
                {
                    await AbortCloudUploadAsync(canceledUp, wasCanceled: true);
                    if (client.CustomSend != null)
                    {
                        try
                        {
                            await client.CustomSend(WriteJson(w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("type", "cloud_file_cancel");
                                w.WriteString("txId", txId);
                                w.WriteEndObject();
                            }), CancellationToken.None);
                        }
                        catch { }
                    }
                });
            }
        });

        await SendReadyAsync(true);
    }

    async Task HandleCloudFileChunkAsync(WsClient client, byte[] frame, CancellationToken ct)
    {
        if (!WanProtocol.TryDecodeFileChunk(frame, out string txId, out uint chunkSeq, out var dataSpan))
            return;
        if (!client.CloudUploads.TryGetValue(txId, out var up))
            return;

        byte[] chunkBytes = dataSpan.ToArray();
        await up.Gate.WaitAsync(ct);
        bool shouldAck = false;
        try
        {
            if (up.Finalized || up.Cts.IsCancellationRequested) return;
            if (chunkSeq != up.ExpectedSeq || up.Received + chunkBytes.Length > up.Size)
            {
                if (client.CloudUploads.TryRemove(txId, out _))
                    _ = Task.Run(() => AbortCloudUploadAsync(up, wasCanceled: false));
                return;
            }
            if (chunkBytes.Length > 0)
            {
                await up.Stream.WriteAsync(chunkBytes, up.Cts.Token);
                up.Received += chunkBytes.Length;
            }
            up.ExpectedSeq++;
            up.ChunksSinceAck++;
            up.Active.Transferred = up.Received;
            up.Active.BytesPerSec = up.Received / Math.Max(0.05, up.Sw.Elapsed.TotalSeconds);
            up.Active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled();

            if (up.Received >= up.Size)
            {
                up.AllReceivedTcs.TrySetResult();
                shouldAck = true;
            }
            else if (up.ChunksSinceAck >= 4)
            {
                up.ChunksSinceAck = 0;
                shouldAck = true;
            }
        }
        finally
        {
            up.Gate.Release();
        }

        if (shouldAck && client.CustomSend != null)
        {
            try
            {
                await client.CustomSend(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "cloud_file_ack");
                    w.WriteString("txId", txId);
                    w.WriteNumber("ackedSeq", chunkSeq);
                    w.WriteEndObject();
                }), ct);
            }
            catch { }
        }
    }

    async Task FinishCloudFileUploadAsync(WsClient client, string txId, bool clientOk, CancellationToken ct)
    {
        if (!client.CloudUploads.TryGetValue(txId, out var up)) return;

        if (clientOk)
        {
            try { await up.AllReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), up.Cts.Token); }
            catch { }
        }

        if (!client.CloudUploads.TryRemove(txId, out _)) return;

        bool completeOk = false;
        string errorMsg = "";
        await up.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (up.Finalized) return;
            up.Finalized = true;
            try { await up.Stream.FlushAsync(CancellationToken.None); } catch { }
            try { await up.Stream.DisposeAsync(); } catch { }
            transferCts.TryRemove(up.Active.Id, out _);

            if (clientOk && !up.Cts.IsCancellationRequested && up.Received == up.Size)
            {
                completeOk = true;
                up.Active.Status = "done";
                up.Active.Transferred = up.Size;
                up.Active.LocalPath = up.DestPath;
                up.Active.UpdatedAt = Environment.TickCount64;
                NotifyTransferUiThrottled(force: true);
            }
            else
            {
                errorMsg = up.Cts.IsCancellationRequested ? "canceled" : "incomplete_upload";
                try { if (File.Exists(up.DestPath)) File.Delete(up.DestPath); } catch { }
                up.Active.Status = up.Cts.IsCancellationRequested ? "canceled" : "failed";
                up.Active.UpdatedAt = Environment.TickCount64;
                NotifyTransferUiThrottled(force: true);
            }
        }
        finally
        {
            up.Gate.Release();
            try { up.Cts.Dispose(); } catch { }
            try { up.Gate.Dispose(); } catch { }
        }

        if (!completeOk)
        {
            if (client.CustomSend != null)
            {
                try
                {
                    await client.CustomSend(WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "cloud_file_put_done");
                        w.WriteString("txId", txId);
                        w.WriteBoolean("ok", false);
                        w.WriteString("error", errorMsg);
                        w.WriteEndObject();
                    }), CancellationToken.None);
                }
                catch { }
            }
            return;
        }

        var item = new MobileTransferItem
        {
            Id = up.Active.Id,
            Direction = "phone_to_pc",
            Name = Path.GetFileName(up.DestPath),
            Size = up.Size,
            Mime = up.Mime,
            LocalPath = up.DestPath,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Source = up.Source,
            DeviceId = client.DeviceId,
            DeviceName = client.DeviceName
        };
        if (!testing && ThumbnailCache.IsImageFile(item.Name, item.Source))
            ThumbnailCache.RequestAsync(item.Id, item.LocalPath, _ => NotifyUi());
        RecordTransfer(item);
        SendToDevices(string.IsNullOrEmpty(client.DeviceId) ? null : [client.DeviceId], BuildTransferEventJson("file_received", item));

        bool shouldNotifyDone = false;
        int doneTotal = 1;
        long doneBytes = up.Size;
        string doneFirst = item.Name;
        lock (gate)
        {
            up.Tracker.Completed++;
            if (!up.Tracker.EndNotified && up.Tracker.Completed >= up.Tracker.Total)
            {
                up.Tracker.EndNotified = true;
                shouldNotifyDone = true;
                doneTotal = up.Tracker.Total;
                doneBytes = up.Tracker.TotalBytes;
                doneFirst = up.Tracker.FirstName;
                batches.Remove(up.BatchId);
            }
        }
        if (shouldNotifyDone)
        {
            string fromLabel = string.IsNullOrWhiteSpace(client.DeviceName) ? "手机" : client.DeviceName;
            string doneTitle = doneTotal > 1 ? $"已接收 {fromLabel} 的 {doneTotal} 个文件" : $"已收到 {fromLabel} 的文件";
            string doneBody = doneTotal > 1
                ? $"{doneFirst} 等共 {FormatBytes(doneBytes)}"
                : $"{item.Name} ({FormatBytes(item.Size)})";
            FireTransferNotification(doneTitle, doneBody, completed: true);
        }

        if (client.CustomSend != null)
        {
            try
            {
                await client.CustomSend(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "cloud_file_put_done");
                    w.WriteString("txId", txId);
                    w.WriteBoolean("ok", true);
                    w.WriteString("id", item.Id);
                    w.WriteString("name", item.Name);
                    w.WriteString("savedPath", item.LocalPath);
                    w.WriteNumber("size", item.Size);
                    w.WriteEndObject();
                }), ct);
            }
            catch { }
        }
    }

    async Task AbortCloudUploadAsync(CloudUploadSession up, bool wasCanceled)
    {
        up.AllReceivedTcs.TrySetCanceled();
        await up.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (up.Finalized) return;
            up.Finalized = true;
            try { await up.Stream.DisposeAsync(); } catch { }
            transferCts.TryRemove(up.Active.Id, out _);
            try { if (File.Exists(up.DestPath)) File.Delete(up.DestPath); } catch { }
            up.Active.Status = wasCanceled ? "canceled" : "failed";
            up.Active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);
        }
        finally
        {
            up.Gate.Release();
            try { up.Cts.Dispose(); } catch { }
            try { up.Gate.Dispose(); } catch { }
        }
    }

    async Task HandleFileDownloadAsync(NetworkStream stream, string id, Dictionary<string, string> headers, CancellationToken ct)
    {
        MobileTransferItem? item;
        lock (gate)
        {
            transferIndex.TryGetValue(id, out item);
            if (item != null && File.Exists(item.LocalPath))
                canceledTransferIds.Remove(id);
        }
        if (item == null || !File.Exists(item.LocalPath))
        {
            await WriteHttpJsonAsync(stream, 404, """{"ok":false,"error":"file_not_found"}""", ct);
            return;
        }
        var info = new FileInfo(item.LocalPath);
        long totalLen = info.Length;
        long rangeStart = 0;
        bool isPartial = false;
        if (headers.TryGetValue("range", out var rangeVal) &&
            rangeVal.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeVal["bytes=".Length..].Trim();
            int dash = spec.IndexOf('-');
            if (dash > 0 && long.TryParse(spec[..dash], out long parsedStart) &&
                parsedStart > 0 && parsedStart < totalLen)
            {
                rangeStart = parsedStart;
                isPartial = true;
            }
        }
        long sendLen = totalLen - rangeStart;
        ActiveTransfer? active;
        lock (gate)
        {
            active = activeTransfers.FirstOrDefault(a => a.Id == id);
            if (active == null)
            {
                active = new ActiveTransfer
                {
                    Id = id,
                    Direction = "pc_to_phone",
                    Name = item.Name,
                    Source = item.Source,
                    LocalPath = item.LocalPath,
                    DeviceId = item.DeviceId,
                    DeviceName = item.DeviceName,
                    Size = totalLen,
                    Transferred = rangeStart,
                    Status = "transferring",
                    UpdatedAt = Environment.TickCount64
                };
                activeTransfers.Insert(0, active);
                TrimActiveLocked();
            }
            else
            {
                active.Status = "transferring";
                active.Transferred = rangeStart;
                active.UpdatedAt = Environment.TickCount64;
            }
        }
        NotifyTransferUiThrottled(force: true);

        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transferCts[id] = localCts;
        var dct = localCts.Token;

        string header = isPartial
            ? $"HTTP/1.1 206 Partial Content\r\nContent-Type: {item.Mime}\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {rangeStart}-{totalLen - 1}/{totalLen}\r\nContent-Length: {sendLen}\r\nContent-Disposition: attachment; filename=\"{Uri.EscapeDataString(item.Name)}\"\r\nConnection: close\r\n\r\n"
            : $"HTTP/1.1 200 OK\r\nContent-Type: {item.Mime}\r\nAccept-Ranges: bytes\r\nContent-Length: {totalLen}\r\nContent-Disposition: attachment; filename=\"{Uri.EscapeDataString(item.Name)}\"\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), dct);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long sentThisRun = 0;
        var buf = new byte[64 * 1024];
        try
        {
            await using var fs = new FileStream(item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            if (rangeStart > 0) fs.Seek(rangeStart, SeekOrigin.Begin);
            int read;
            while ((read = await fs.ReadAsync(buf, dct)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, read), dct);
                sentThisRun += read;
                active.Transferred = rangeStart + sentThisRun;
                active.BytesPerSec = sentThisRun / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                active.UpdatedAt = Environment.TickCount64;
                NotifyTransferUiThrottled();
            }
            active.Status = "done";
            active.Transferred = info.Length;
            active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);

            bool shouldNotifyDone = false;
            int doneTotal = 1;
            long doneBytes = info.Length;
            string doneFirst = item.Name;
            lock (gate)
            {
                if (batches.TryGetValue(id, out var tracker))
                {
                    tracker.Completed++;
                    if (!tracker.EndNotified && tracker.Completed >= tracker.Total)
                    {
                        tracker.EndNotified = true;
                        shouldNotifyDone = true;
                        doneTotal = tracker.Total;
                        doneBytes = tracker.TotalBytes;
                        doneFirst = tracker.FirstName;
                    }
                    batches.Remove(id);
                }
                else
                {
                    shouldNotifyDone = true;
                }
            }
            if (shouldNotifyDone)
            {
                string toLabel = string.IsNullOrWhiteSpace(item.DeviceName) ? "手机" : item.DeviceName;
                string doneTitle = doneTotal > 1 ? $"已发送 {doneTotal} 个文件到 {toLabel}" : $"文件已发送到 {toLabel}";
                string doneBody = doneTotal > 1
                    ? $"{doneFirst} 等共 {FormatBytes(doneBytes)}"
                    : $"{item.Name} ({FormatBytes(info.Length)})";
                FireTransferNotification(doneTitle, doneBody, completed: true);
            }
        }
        catch
        {
            bool wasCanceled = localCts.IsCancellationRequested && !ct.IsCancellationRequested;
            if (!wasCanceled)
            {
                lock (gate) wasCanceled = canceledTransferIds.Contains(id);
            }
            active.Status = wasCanceled ? "canceled" : "failed";
            active.UpdatedAt = Environment.TickCount64;
            NotifyTransferUiThrottled(force: true);
            throw;
        }
        finally
        {
            transferCts.TryRemove(id, out _);
        }
    }

    async Task HandleClipboardPushAsync(NetworkStream stream, byte[] body, TrustedMobileDevice sender, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string text = root.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
        bool autoPaste = root.TryGetProperty("autoPaste", out var ap) && ap.ValueKind == JsonValueKind.True;
        bool openUrl = root.TryGetProperty("openUrl", out var ou) && ou.ValueKind == JsonValueKind.True;
        bool recordInChat = root.TryGetProperty("recordInChat", out var rc) && rc.ValueKind == JsonValueKind.True;
        ApplyClipboardPush(text, autoPaste, openUrl, recordInChat, sender.Id, sender.Name);
        await WriteHttpJsonAsync(stream, 200, """{"ok":true}""", ct);
    }

    async Task HandleRemoteHttpAsync(NetworkStream stream, byte[] body, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        string payload = root.TryGetProperty("payload", out var p) ? p.GetString() ?? "" : "";
        var (ok, message, offered, displayMode) = ExecuteRemoteAction(action, payload);
        await WriteHttpJsonAsync(stream, ok ? 200 : 400, WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", ok);
            w.WriteString("message", message);
            if (!string.IsNullOrEmpty(displayMode))
                w.WriteString("displayMode", displayMode);
            if (offered != null)
            {
                w.WriteString("fileId", offered.Id);
                w.WriteString("fileName", offered.Name);
            }
            w.WriteEndObject();
        }), ct);
    }

    string BuildAssistantInfoJson()
    {
        var cfg = ResolveEffectiveAssistantSettings(AssistantSettings.Load(AssistantSettings.Location));
        bool configured = cfg.IsHubMode
            ? !string.IsNullOrWhiteSpace(cfg.HubEndpoint) && !string.IsNullOrWhiteSpace(cfg.HubToken)
            : !string.IsNullOrWhiteSpace(cfg.Endpoint) && !string.IsNullOrWhiteSpace(cfg.Key) && !string.IsNullOrWhiteSpace(cfg.EffectiveAsrKey());
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteBoolean("configured", configured);
            w.WriteString("mode", cfg.IsHubMode ? "CloudHub 站点" : "自定义接口");
            w.WriteString("role", cfg.Role.ToString());
            w.WriteString("voice", cfg.EffectiveVoice());
            w.WriteString("model", cfg.IsHubMode ? "CloudHub" : cfg.Model);
            w.WriteEndObject();
        });
    }

    async Task HandleAssistantTurnAsync(NetworkStream stream, byte[] pcm16k, Dictionary<string, string> query, CancellationToken ct)
    {
        bool reset = query.TryGetValue("reset", out var r) && r == "1";
        bool playOnPc = !query.TryGetValue("playOnPc", out var p) || p != "0";
        bool returnAudio = query.TryGetValue("returnAudio", out var ra) && ra == "1";

        if (pcm16k.Length < 4000)
        {
            await WriteHttpJsonAsync(stream, 400, """{"ok":false,"error":"录音太短，请重新按住说话"}""", ct);
            return;
        }

        await assistantLock.WaitAsync(ct);
        try
        {
            var cfg = ResolveEffectiveAssistantSettings(AssistantSettings.Load(AssistantSettings.Location));
            string sig = $"{cfg.Mode}|{cfg.HubEndpoint}|{cfg.HubToken}|{cfg.Endpoint}|{cfg.Model}|{cfg.Role.Effective}|{cfg.EffectiveVoice()}";
            if (reset || assistantDialogue == null || assistantSignature != sig)
            {
                assistantDialogue = new AssistantProbe.TextDialogue(new AssistantProbe(cfg));
                assistantSignature = sig;
            }
            var pcm24k = Resample16kTo24k(pcm16k);
            string question = "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            CableOutput? speaker = null;
            try
            {
                if (playOnPc)
                {
                    try { speaker = CableOutput.VoiceSpeaker(); }
                    catch { speaker = null; }
                }
                Action<byte[]>? play = (speaker != null || returnAudio)
                    ? chunk => { speaker?.AddSamples(chunk); }
                    : null;
                var (answer, audio, ttsErr) = await assistantDialogue.Respond(
                    pcm24k,
                    q => question = q,
                    (_, _) => { },
                    play,
                    ct);
                if (speaker != null)
                {
                    await speaker.DrainAsync(TimeSpan.FromSeconds(120), ct);
                }
                if (string.IsNullOrWhiteSpace(answer))
                {
                    await WriteHttpJsonAsync(stream, 422, """{"ok":false,"error":"未识别到清晰语音"}""", ct);
                    return;
                }
                await WriteHttpJsonAsync(stream, 200, WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", true);
                    w.WriteString("question", question);
                    w.WriteString("answer", answer);
                    w.WriteNumber("elapsedMs", sw.ElapsedMilliseconds);
                    if (ttsErr != null) w.WriteString("ttsWarning", ttsErr.Message);
                    if (returnAudio && audio is { Length: > 0 })
                        w.WriteString("audioWavBase64", Convert.ToBase64String(BuildWav24k(audio)));
                    w.WriteEndObject();
                }), ct);
            }
            finally { speaker?.Dispose(); }
        }
        catch (Exception ex)
        {
            await WriteHttpJsonAsync(stream, 500, WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", false);
                w.WriteString("error", ex.Message);
                w.WriteEndObject();
            }), ct);
        }
        finally { assistantLock.Release(); }
    }

    static byte[] Resample16kTo24k(byte[] pcm16k)
    {
        int n = pcm16k.Length / 2;
        if (n == 0) return [];
        int outLen = (n * 3) / 2;
        var dst = new byte[outLen * 2];
        for (int i = 0; i < outLen; i++)
        {
            int idx = (i * 2) / 3;
            int w = (i * 2) % 3;
            int next = Math.Min(idx + 1, n - 1);
            short a = BinaryPrimitives.ReadInt16LittleEndian(pcm16k.AsSpan(idx * 2, 2));
            short b = BinaryPrimitives.ReadInt16LittleEndian(pcm16k.AsSpan(next * 2, 2));
            short val = (short)((a * (3 - w) + b * w) / 3);
            BinaryPrimitives.WriteInt16LittleEndian(dst.AsSpan(i * 2, 2), val);
        }
        return dst;
    }

    static byte[] BuildWav24k(byte[] pcm24k)
    {
        var wav = new byte[44 + pcm24k.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm24k.Length);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 24000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 48000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm24k.Length);
        Buffer.BlockCopy(pcm24k, 0, wav, 44, pcm24k.Length);
        return wav;
    }

    // Event relays -> WebSocket broadcast
    void OnSessionsChanged()
    {
        if (!HasForegroundClient()) return;
        BroadcastForeground(BuildSessionsJson());
    }

    void OnSessionsAlerted(Session[] alerts)
    {
        if (clients.IsEmpty || alerts.Length == 0) return;
        Broadcast(WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "ai_alert");
            w.WriteNumber("unread", sessions.Unread);
            w.WritePropertyName("items");
            w.WriteStartArray();
            foreach (var s in alerts)
            {
                w.WriteStartObject();
                w.WriteString("source", s.Source);
                w.WriteString("label", s.Label);
                w.WriteString("title", s.Title);
                w.WriteString("state", s.State);
                w.WriteNumber("questions", s.Questions);
                w.WriteNumber("time", s.Time);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }));
    }

    void OnTelemetryChanged()
    {
        if (clients.IsEmpty) return;
        bool anyWant = false;
        bool hasLanClient = false;
        foreach (var kv in clients)
        {
            var c = kv.Value;
            if (!c.Foreground || !c.WantTelemetry) continue;
            anyWant = true;
            if (!c.IsCloud) hasLanClient = true;
        }
        if (!anyWant) return;
        long now = Environment.TickCount64;
        int intervalMs = hasLanClient ? 1500 : 2500;
        if (now - lastTelemetryPush < intervalMs) return;
        lastTelemetryPush = now;
        var latest = telemetry.History.LastOrDefault();
        if (latest != null) BroadcastTelemetry(BuildTelemetryJson(latest));
    }

    void OnVoiceChanged()
    {
        if (clients.IsEmpty) return;
        Broadcast(BuildVoiceStateJson());
    }

    void OnMobileCaptureRequested(bool active)
    {
        if (clients.IsEmpty || !mobileAutoMicEnabled) return;
        Broadcast(WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "auto_mic_cmd");
            w.WriteString("action", active ? "start" : "stop");
            w.WriteEndObject();
        }));
    }

    bool HasForegroundClient()
    {
        foreach (var kv in clients)
        {
            if (kv.Value.Foreground) return true;
        }
        return false;
    }

    void Broadcast(string json)
    {
        foreach (var kv in clients)
            kv.Value.Outbox.Writer.TryWrite(json);
    }

    void BroadcastForeground(string json)
    {
        foreach (var kv in clients)
        {
            if (kv.Value.Foreground)
                kv.Value.Outbox.Writer.TryWrite(json);
        }
    }

    void BroadcastTelemetry(string json)
    {
        foreach (var kv in clients)
        {
            if (kv.Value.Foreground && kv.Value.WantTelemetry)
                kv.Value.Outbox.Writer.TryWrite(json);
        }
    }

    void SendToDevices(IReadOnlyCollection<string>? targetDeviceIds, string json)
    {
        if (targetDeviceIds == null || targetDeviceIds.Count == 0)
        {
            Broadcast(json);
            return;
        }
        var set = targetDeviceIds as HashSet<string> ?? new HashSet<string>(targetDeviceIds, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in clients)
        {
            if (set.Contains(kv.Value.DeviceId))
                kv.Value.Outbox.Writer.TryWrite(json);
        }
    }

    string BuildHelloJson(string? deviceId = null)
    {
        var latest = telemetry.History.LastOrDefault() ?? new Reading(DateTime.Now);
        var (vol, muted) = testing ? (50, false) : PcControlService.GetMasterVolume();
        bool mediaPlaying = !testing && PcControlService.GetMediaPlaybackState();
        string displayMode = testing ? "extend" : PcControlService.GetDisplayMode();
        lastBroadcastVolume = vol;
        lastBroadcastMuted = muted;
        lastMediaPlaying = mediaPlaying;
        mediaStateInitialized = true;
        lastDisplayMode = displayMode;
        lastDisplayCheckMs = Environment.TickCount64;
        var (clipText, _, _) = testing ? (null, null, 0u) : PcControlService.ReadClipboard();
        string clipSource = (!string.IsNullOrEmpty(clipText) && clipText == lastClipText) ? lastClipSource : "pc";
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "hello");
            w.WriteString("hostId", config.HostId);
            w.WriteString("name", MachineName);
            w.WriteString("ip", EffectiveIp());
            w.WriteNumber("port", Port);
            w.WriteString("version", AppVersion);
            w.WriteBoolean("allowRemoteControl", config.AllowRemoteControl);
            w.WriteNumber("volume", vol);
            w.WriteBoolean("muted", muted);
            w.WriteBoolean("mediaPlaying", mediaPlaying);
            w.WriteString("displayMode", displayMode);
            w.WriteString("clipboardText", clipText ?? "");
            w.WriteString("clipboardSource", clipSource);

            w.WritePropertyName("voice");
            WriteVoiceBody(w);
            w.WritePropertyName("telemetry");
            WriteTelemetryBody(w, latest);
            w.WritePropertyName("sessions");
            WriteSessionsBody(w);

            w.WritePropertyName("macros");
            w.WriteStartArray();
            lock (gate)
            {
                foreach (var m in config.Macros)
                {
                    w.WriteStartObject();
                    w.WriteString("id", m.Id);
                    w.WriteString("label", m.Label);
                    w.WriteString("action", m.Action);
                    w.WriteString("payload", m.Payload);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            w.WritePropertyName("monitors");
            RemoteDesktopFramePacket.WriteMonitorArray(w, remoteDesktop.GetMonitors());

            w.WritePropertyName("relay");
            WriteRelayBody(w);

            w.WritePropertyName("transfers");
            WriteTransfersArray(w, deviceId);
            w.WriteEndObject();
        });
    }

    string BuildVoiceStateJson() => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "voice_state");
        w.WritePropertyName("voice");
        WriteVoiceBody(w);
        w.WriteEndObject();
    });

    void WriteVoiceBody(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteBoolean("listening", voice.Listening);
        w.WriteBoolean("talking", voice.Talking);
        w.WriteBoolean("autoMic", voice.AutoMic);
        w.WriteBoolean("appRecording", voice.AppRecording);
        w.WriteBoolean("useKeys", voice.UseKeys);
        w.WriteString("shortcut", voice.Shortcut);
        w.WriteString("output", voice.Output);
        w.WriteNumber("volume", voice.Volume);
        w.WriteEndObject();
    }

    string BuildTelemetryJson(Reading r) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "telemetry");
        w.WritePropertyName("telemetry");
        WriteTelemetryBody(w, r);
        w.WriteEndObject();
    });

    static void WriteTelemetryBody(Utf8JsonWriter w, Reading r)
    {
        w.WriteStartObject();
        WriteNullable(w, "cpu", r.Cpu);
        WriteNullable(w, "gpu", r.Gpu);
        WriteNullable(w, "memory", r.Memory);
        WriteNullable(w, "cpuTemp", r.CpuTemp);
        WriteNullable(w, "gpuTemp", r.GpuTemp);
        WriteNullable(w, "down", r.Down);
        WriteNullable(w, "up", r.Up);
        WriteNullable(w, "usedGiB", r.UsedGiB);
        WriteNullable(w, "totalGiB", r.TotalGiB);
        w.WriteString("cpuName", r.CpuName);
        w.WriteString("gpuName", r.GpuName);
        w.WriteEndObject();
    }

    static void WriteNullable(Utf8JsonWriter w, string name, double? value)
    {
        if (value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value))
            w.WriteNumber(name, Math.Round(value.Value, 1));
        else w.WriteNull(name);
    }

    string BuildSessionsJson() => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "sessions");
        w.WritePropertyName("sessions");
        WriteSessionsBody(w);
        w.WriteEndObject();
    });

    void WriteSessionsBody(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteNumber("unread", sessions.Unread);
        w.WritePropertyName("quota");
        w.WriteStartObject();
        WriteByte(w, "codex5h", sessions.Quota.Codex5h);
        WriteByte(w, "codexWeek", sessions.Quota.CodexWeek);
        WriteByte(w, "gemini5h", sessions.Quota.Gemini5h);
        WriteByte(w, "geminiWeek", sessions.Quota.GeminiWeek);
        w.WriteEndObject();
        w.WritePropertyName("rows");
        w.WriteStartArray();
        foreach (var s in sessions.Rows.Take(40))
        {
            w.WriteStartObject();
            w.WriteString("key", s.Key);
            w.WriteString("source", s.Source);
            w.WriteString("label", s.Label);
            w.WriteString("title", s.Title);
            w.WriteString("state", s.State);
            w.WriteString("clock", s.Clock);
            w.WriteNumber("time", s.Time);
            w.WriteNumber("questions", s.Questions);
            if (!string.IsNullOrEmpty(s.Activity)) w.WriteString("activity", s.Activity);
            if (!string.IsNullOrEmpty(s.Project)) w.WriteString("project", s.Project);
            if (!string.IsNullOrEmpty(s.Model)) w.WriteString("model", s.Model);
            if (s.CanReply) w.WriteBoolean("canReply", true);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    static void WriteLaunchModels(Utf8JsonWriter w, DeskHub.Sessions.LaunchModelOption[] models)
    {
        w.WriteStartArray();
        foreach (var m in models)
        {
            w.WriteStartObject();
            w.WriteString("id", m.Id);
            w.WriteString("label", m.Label);
            w.WriteBoolean("isDefault", m.IsDefault);
            w.WriteString("defaultEffort", m.DefaultEffort);
            w.WritePropertyName("efforts");
            w.WriteStartArray();
            foreach (var ef in m.Efforts) w.WriteStringValue(ef);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    static void WriteByte(Utf8JsonWriter w, string name, byte? value)
    {
        if (value.HasValue) w.WriteNumber(name, value.Value);
        else w.WriteNull(name);
    }

    string BuildClipboardJson(string? text, string? imageBase64, string source = "pc") => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "clipboard");
        w.WriteString("source", source);
        w.WriteString("text", text ?? "");
        if (!string.IsNullOrEmpty(imageBase64)) w.WriteString("imageBase64", imageBase64);
        w.WriteNumber("timestamp", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        w.WriteEndObject();
    });

    string BuildTransferEventJson(string type, MobileTransferItem item) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", type);
        w.WritePropertyName("item");
        WriteTransferItem(w, item);
        w.WriteEndObject();
    });

    string BuildTransferListJson(string? deviceId = null) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", true);
        w.WritePropertyName("items");
        WriteTransfersArray(w, deviceId);
        w.WriteEndObject();
    });

    void WriteTransfersArray(Utf8JsonWriter w, string? deviceId = null)
    {
        w.WriteStartArray();
        lock (gate)
        {
            foreach (var t in transfers)
            {
                if (!string.IsNullOrEmpty(deviceId) &&
                    !string.IsNullOrEmpty(t.DeviceId) &&
                    !t.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase))
                    continue;
                WriteTransferItem(w, t);
            }
        }
        w.WriteEndArray();
    }

    static void WriteTransferItem(Utf8JsonWriter w, MobileTransferItem t)
    {
        w.WriteStartObject();
        w.WriteString("id", t.Id);
        w.WriteString("direction", t.Direction);
        w.WriteString("name", t.Name);
        w.WriteNumber("size", t.Size);
        w.WriteString("mime", t.Mime);
        w.WriteNumber("timestamp", t.Timestamp);
        w.WriteString("source", t.Source);
        if (!string.IsNullOrEmpty(t.DeviceId)) w.WriteString("deviceId", t.DeviceId);
        if (!string.IsNullOrEmpty(t.DeviceName)) w.WriteString("deviceName", t.DeviceName);
        w.WriteString("downloadUrl", $"/api/files/{t.Id}");
        if (ThumbnailCache.IsImageFile(t.Name, t.Source))
            w.WriteString("thumbUrl", $"/api/files/{t.Id}/thumb?v=2");
        w.WriteEndObject();
    }

    TrustedMobileDevice? FindTrustedDevice(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        lock (gate)
        {
            foreach (var d in config.TrustedDevices)
            {
                var candidate = Encoding.UTF8.GetBytes(d.Token);
                if (candidate.Length == tokenBytes.Length && CryptographicOperations.FixedTimeEquals(candidate, tokenBytes))
                    return d;
            }
            return null;
        }
    }

    static string? ExtractToken(Dictionary<string, string> headers, Dictionary<string, string> query)
    {
        if (headers.TryGetValue("authorization", out var auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return auth["Bearer ".Length..].Trim();
        if (query.TryGetValue("token", out var qt) && !string.IsNullOrWhiteSpace(qt))
            return qt.Trim();
        return null;
    }

    static async Task<(string? Method, string? Target, Dictionary<string, string> Headers, byte[] Leftover)> ReadHttpHeaderAsync(
        NetworkStream stream,
        byte[] prefetched,
        CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var ms = new MemoryStream();
        if (prefetched.Length > 0) ms.Write(prefetched, 0, prefetched.Length);
        var buf = new byte[4096];
        int headerEnd = -1;
        while (ms.Length < 64 * 1024)
        {
            if (ms.Length > 0)
            {
                var arr0 = ms.ToArray();
                headerEnd = IndexOfHeaderEnd(arr0);
                if (headerEnd >= 0) return ParseHttpHeaderBlock(arr0, headerEnd, headers);
            }
            int n = await stream.ReadAsync(buf, ct);
            if (n <= 0) return (null, null, headers, []);
            ms.Write(buf, 0, n);
            var arr = ms.ToArray();
            headerEnd = IndexOfHeaderEnd(arr);
            if (headerEnd >= 0)
            {
                return ParseHttpHeaderBlock(arr, headerEnd, headers);
            }
        }
        return (null, null, headers, []);
    }

    static (string? Method, string? Target, Dictionary<string, string> Headers, byte[] Leftover) ParseHttpHeaderBlock(
        byte[] arr,
        int headerEnd,
        Dictionary<string, string> headers)
    {
        string text = Encoding.ASCII.GetString(arr, 0, headerEnd);
        var lines = text.Split("\r\n");
        if (lines.Length == 0) return (null, null, headers, []);
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return (null, null, headers, []);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        int bodyStart = headerEnd + 4;
        var leftover = bodyStart < arr.Length ? arr[bodyStart..] : [];
        return (parts[0].ToUpperInvariant(), parts[1], headers, leftover);
    }

    static int IndexOfHeaderEnd(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
        return -1;
    }

    static async Task<byte[]> ReadBodyBytesAsync(NetworkStream stream, byte[] leftover, long contentLength, int maxBytes, CancellationToken ct)
    {
        if (contentLength <= 0) return leftover;
        if (contentLength > maxBytes) throw new InvalidDataException("body_too_large");
        var result = new byte[contentLength];
        int copied = Math.Min(leftover.Length, (int)contentLength);
        Buffer.BlockCopy(leftover, 0, result, 0, copied);
        int offset = copied;
        while (offset < result.Length)
        {
            int n = await stream.ReadAsync(result.AsMemory(offset), ct);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
        return result;
    }

    static Task WriteHttpJsonAsync(NetworkStream stream, int code, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        string status = code switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 422 => "Unprocessable Entity", _ => "Internal Server Error" };
        string head = $"HTTP/1.1 {code} {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        var packet = new byte[headBytes.Length + bytes.Length];
        Buffer.BlockCopy(headBytes, 0, packet, 0, headBytes.Length);
        Buffer.BlockCopy(bytes, 0, packet, headBytes.Length, bytes.Length);
        return stream.WriteAsync(packet, ct).AsTask();
    }

    static Task WriteRawAsync(NetworkStream stream, string raw, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(raw), ct).AsTask();

    static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return map;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0) map[Uri.UnescapeDataString(pair)] = "";
            else map[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return map;
    }

    static string SanitizeFileName(string name)
    {
        var clean = Path.GetFileName(name);
        foreach (var ch in Path.GetInvalidFileNameChars()) clean = clean.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(clean) ? $"file_{DateTime.Now:HHmmss}.bin" : clean;
    }

    static string UniqueFilePath(string dir, string fileName)
    {
        string path = Path.Combine(dir, fileName);
        if (!File.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem}({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    static string GuessMime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".pdf" => "application/pdf",
        ".txt" or ".md" or ".log" => "text/plain",
        ".json" => "application/json",
        ".mp4" => "video/mp4",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".zip" => "application/zip",
        ".apk" => "application/vnd.android.package-archive",
        _ => "application/octet-stream"
    };

    static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms)) write(writer);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    void NotifyUi() => post(() => Changed?.Invoke());

    public void Dispose()
    {
        sessions.Changed -= OnSessionsChanged;
        sessions.Alerted -= OnSessionsAlerted;
        telemetry.Changed -= OnTelemetryChanged;
        voice.Changed -= OnVoiceChanged;
        voice.MobileCaptureRequested -= OnMobileCaptureRequested;
        if (clipboard != null)
        {
            clipboard.PcTextCaptured -= OnUnifiedPcTextCaptured;
            clipboard.PcImageCaptured -= OnUnifiedPcImageCaptured;
        }
        cts.Cancel();
        wanRelay.Changed -= NotifyUi;
        try { wanRelay.Dispose(); } catch { }
        try { remoteDesktop.Dispose(); } catch { }
        if (gateway != null) gateway.HttpHandler = null;
        try { httpListener?.Stop(); } catch { }
        try { udpListener?.Dispose(); } catch { }
        foreach (var kv in clients.Values) kv.Outbox.Writer.TryComplete();
        assistantLock.Dispose();
        mediaLoopSignal.Dispose();
        cts.Dispose();
    }
}
