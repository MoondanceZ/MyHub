using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwAUI.Svg;
using DeskHub.Net;
using DeskHub.Storage;
using QRCoder;
using System.Text;

namespace DeskHub;

internal sealed class BridgeSettings
{
    public int Port { get; set; } = 8765;
    public string WeTypeOutputDeviceName { get; set; } = "";
    public string BridgeHotkey { get; set; } = "Alt+Q";
    public bool BridgeHotkeyEnabled { get; set; } = true;
    public int Volume { get; set; } = 100;
    public bool AutoMic { get; set; }
    public bool Listen { get; set; } = true;
    public bool SyncSessionTitles { get; set; }
    public string Theme { get; set; } = "light";
    public bool BatteryAlert { get; set; } = true;
    public int SessionContextFilter { get; set; }
    public string WeatherProvince { get; set; } = "";
    public string WeatherCity { get; set; } = "";
    public string WeatherCounty { get; set; } = "";
}
[JsonSerializable(typeof(BridgeSettings))]
internal partial class BridgeContext : JsonSerializerContext { }

internal sealed class BridgeHost : IDisposable
{
    const string BridgeSettingsKey = "bridge_settings";
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string PathName = Path.Combine(Local, "DeskHub", "bridge.json");
    readonly BridgeSettings settings;
    readonly Action<Action> post;
    readonly bool testing;
    readonly UnifiedPortGateway? gateway;
    readonly WeTypeHotkeyService keys = new();
    CableOutput? cable;
    volatile BridgeServer? server;
    Sessions.ScreenSummary? screen;
    internal BridgeServer.VoiceWsSession? OpenWebSocketVoiceSession(string label) =>
        server?.OpenWebSocketVoiceSession(label);
    internal UnifiedPortGateway? Gateway => gateway;
    internal bool SwitchProfile(PanelLink panel, byte[] packet) => server?.SwitchProfile(panel, packet) == true;
    internal bool RequestPair(long id, byte op) => server?.RequestPair(id, op) == true;
    internal bool SubmitPair(long id, int stage, string input, Func<byte[], byte[]> seal) =>
        server?.SubmitPair(id, stage, input, seal) == true;
    internal PhoneSource[] PhoneSources => server?.PhoneSources ?? [];
    internal BridgeServer.PhoneTrial? OpenPhone(PhoneSource source) => server?.OpenPhone(source);
    internal PanelLink[] Panels => server?.Panels ?? [];
    internal bool SetPanelTheme(PanelLink target, int theme) => server?.WritePanel(target, target.Settings, theme) == true;
    internal bool WritePanel(PanelLink target, PanelSettings values) => server?.WritePanel(target, values) == true;
    internal int MonitorCount => server?.MonitorCount ?? 0;
    internal void Sync(Monitoring.Reading sample) => server?.Publish(sample);
    internal int DisplayCount => server?.DisplayCount ?? 0;
    internal void Sync(Sessions.ScreenSummary data)
    {
        screen = data;
        server?.Publish(data);
    }
    int generation;
    readonly Timer monitor;
    int delay = 1;
    volatile bool disposed;
    internal bool WantsListening => settings.Listen;
    internal bool Recovering => WantsListening && !Listening;
    internal event Action? Changed;
    internal event Action<bool>? MobileCaptureRequested;
    internal Func<string, int, string>? PairUriFactory { get; set; }
    internal void RefreshCode()
    {
        if (!Listening || string.IsNullOrEmpty(Address)) return;
        Code = MakeCode(Address, Port, PairUriFactory);
        Changed?.Invoke();
    }
    internal string[] Outputs { get; private set; } = [];
    internal string Output => settings.WeTypeOutputDeviceName;
    internal string Address { get; private set; } = "";
    internal string? Error { get; private set; }
    internal int Port => gateway?.Port ?? (testing && server is { Closed: false } ? server.Port : settings.Port);
    internal int Volume => settings.Volume;
    internal string Shortcut => BridgeHotkeyDefinition.Parse(settings.BridgeHotkey).DisplayName;
    internal bool AutoMic => settings.AutoMic;
    internal bool AppRecording => server?.AppRecording == true;
    internal string MicHint => server?.MicNote is { Length: > 0 } note ? note :
        Panels is not [var panel] ? "请连接一台已配对设备" :
        panel.SupportsMic && ProfileSwitch.Available(panel.SwitchId)
            ? "应用使用 CABLE Output 时自动收音" : "请更新固件并在 AI 助手中配对";
    internal void SetAutoMic(bool enabled)
    {
        if (settings.AutoMic == enabled) return;
        settings.AutoMic = enabled;
        if (!testing) server?.WatchCapture(enabled);
        Save();
        Changed?.Invoke();
    }
    internal bool UseKeys => settings.BridgeHotkeyEnabled;
    internal string KeyText => UseKeys ? Shortcut : "仅音频";
    internal bool Listening => server != null;
    internal BridgeServer.VoiceSourceInfo[] VoiceSources => server?.VoiceSources ?? [];
    internal (int Count, string? Active, string? Peer) State => server?.State ?? default;
    internal bool Talking => State.Active != null;
    internal string Status => Recovering ? "自动重试中" : !Listening ? "已停止" : Talking ? "传输中" : "监听中";
    internal string Source => State.Active ?? (State.Count switch { 0 => "等待连接", 1 => State.Peer ?? "已连接", _ => $"{State.Count} 台在线" });
    internal SvgDocument? Code { get; private set; }
    internal void CopyLevels(Span<float> data) => server?.CopyLevels(data);

    internal BridgeHost(Action<Action> post, bool testing, UnifiedPortGateway? gateway = null)
    {
        this.testing = testing;
        this.post = post;
        this.gateway = gateway;
        monitor = new Timer(Probe, null, Timeout.Infinite, Timeout.Infinite);
        settings = new();
        if (!testing)
        {
            try
            {
                // Only the bridge fields above are read. Never copy legacy provider keys.
                string externalLegacyPath = Path.Combine(Local, "MobileToPcInput", "settings.json");
                bool hadLocalStore = DeskHubDb.Default.HasKv(BridgeSettingsKey) || File.Exists(PathName);
                var (found, loaded, migrated) = DeskHubDb.Default.LoadOrMigrateJson(
                    BridgeSettingsKey,
                    PathName,
                    BridgeContext.Default.BridgeSettings,
                    externalLegacyPath);
                if (found && loaded != null)
                {
                    settings = loaded;
                    if (!hadLocalStore && migrated)
                    {
                        settings.Port = 8765;
                        settings.SyncSessionTitles = false;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Error = "无法读取桥接设置，请检查后手动启动";
                settings.Listen = false;
            }
        }
        if (settings.Port is < 1 or > 65535) settings.Port = 8765;
        settings.Volume = Math.Clamp(settings.Volume, 0, 100);
        settings.BridgeHotkey = BridgeHotkeyDefinition.Parse(settings.BridgeHotkey).SerializedValue;
        settings.WeTypeOutputDeviceName = (settings.WeTypeOutputDeviceName ?? "").Split(" (")[0];
        if (settings.Theme is not ("light" or "dark" or "system")) settings.Theme = "light";
        if (!testing)
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        if (settings.Listen) Start();
        else RefreshDevices();
        if (!testing && Listening && !DeskHubDb.Default.HasKv(BridgeSettingsKey)) Save();
    }

    void RefreshDevices()
    {
        Outputs = testing ? ["CABLE Input", "CABLE In 16ch"] : CableOutput.List();
        if (string.IsNullOrWhiteSpace(Output)) settings.WeTypeOutputDeviceName = Outputs.FirstOrDefault() ?? "";
    }

    void Save()
    {
        if (testing) return;
        try
        {
            DeskHubDb.Default.SaveJson(BridgeSettingsKey, settings, BridgeContext.Default.BridgeSettings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error = "设置写入失败，当前修改仅本次有效"; }
    }
    internal bool SyncSessionTitles => settings.SyncSessionTitles;
    internal void SetSessionTitles(bool enabled)
    {
        if (enabled == SyncSessionTitles) return;
        settings.SyncSessionTitles = enabled;
        server?.SetSessionTitles(enabled);
        Save();
    }
    internal string Theme => settings.Theme;
    internal void SetTheme(string mode)
    {
        if (mode is not ("light" or "dark" or "system") || mode == settings.Theme) return;
        settings.Theme = mode;
        Save();
        Changed?.Invoke();
    }
    internal bool BatteryAlert => settings.BatteryAlert;
    internal void SetBatteryAlert(bool enabled)
    {
        if (enabled == settings.BatteryAlert) return;
        settings.BatteryAlert = enabled;
        Save();
        Changed?.Invoke();
    }
    internal string WeatherProvince => settings.WeatherProvince ?? "";
    internal string WeatherCity => settings.WeatherCity ?? "";
    internal string WeatherCounty => settings.WeatherCounty ?? "";
    internal bool WeatherAutoLocation =>
        string.IsNullOrWhiteSpace(WeatherProvince) &&
        string.IsNullOrWhiteSpace(WeatherCity) &&
        string.IsNullOrWhiteSpace(WeatherCounty);
    internal void SetWeatherLocation(string? province, string? city, string? county)
    {
        var (p, c, k, _) = PreviewWeather.NormalizeLocation(province, city, county);
        if (p == WeatherProvince && c == WeatherCity && k == WeatherCounty) return;
        settings.WeatherProvince = p;
        settings.WeatherCity = c;
        settings.WeatherCounty = k;
        server?.SetWeatherLocation(p, c, k, broadcast: true);
        Save();
        Changed?.Invoke();
    }
    internal int SessionContextFilter => Math.Clamp(settings.SessionContextFilter, 0, 2);
    internal void SetSessionContextFilter(int mode)
    {
        int clean = Math.Clamp(mode, 0, 2);
        if (clean == settings.SessionContextFilter) return;
        settings.SessionContextFilter = clean;
        Save();
    }
    internal void SetVolume(int v)
    {
        if (v == Volume) return;
        settings.Volume = Math.Clamp(v, 0, 100);
        if (server != null) server.Volume = settings.Volume;
        Save();
    }
    internal void ChangeKey(string combo, bool enable)
    {
        try
        {
            if (Talking) { Error = "说话结束后可修改快捷键"; return; }
            var key = BridgeHotkeyDefinition.Parse(combo);
            keys.SetHotkey(key.ForSession(enable));
            settings.BridgeHotkey = key.SerializedValue;
            settings.BridgeHotkeyEnabled = enable;
            Error = null;
            Save();
        }
        catch (InvalidOperationException e) { Error = e.Message; }
    }
    internal void Choose(string output)
    {
        if (Talking || !Outputs.Contains(output) || Output == output) return;
        bool restart = WantsListening;
        if (restart) Stop();
        settings.WeTypeOutputDeviceName = output;
        if (restart) Start();
        Save();
    }
    internal void Toggle()
    {
        settings.Listen = !settings.Listen;
        if (WantsListening) Start(); else Stop();
        Save();
        Changed?.Invoke();
    }

    void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (!disposed && WantsListening) monitor.Change(TimeSpan.FromMilliseconds(350), Timeout.InfiniteTimeSpan);
    }

    void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!disposed && WantsListening) monitor.Change(TimeSpan.FromMilliseconds(350), Timeout.InfiniteTimeSpan);
    }

    void Schedule()
    {
        if (disposed || testing || !WantsListening) return;
        int seconds = Listening ? 10 : delay;
        delay = Listening ? 1 : Math.Min(15, delay * 2);
        monitor.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
    }

    // One probe at a time. Hardware enumeration stays off the UI dispatcher.
    void Probe(object? _)
    {
        var id = Volatile.Read(ref generation);
        if (disposed) return;
        string address;
        string[] devices;
        try
        {
            address = NetworkAddressHelper.GetPreferredLocalIp();
            devices = CableOutput.List();
        }
        catch
        {
            if (!disposed) post(() => { if (!disposed && id == generation) Schedule(); });
            return;
        }
        if (!disposed) post(() => { if (id == generation) Reconcile(address, devices); });
    }

    internal void Reconcile(string address, string[] devices)
    {
        if (disposed || !WantsListening) return;
        if (Listening && server?.Closed == false && Address == address && devices.Contains(Output))
        {
            if (!Outputs.SequenceEqual(devices)) { Outputs = devices; Changed?.Invoke(); }
            Schedule();
            return;
        }
        Stop();
        Start(address, devices);
        Changed?.Invoke();
    }

    void Start(string? detectedAddress = null, string[]? devices = null)
    {
        if (disposed) return;
        Error = null;
        try
        {
            if (devices == null) RefreshDevices();
            else
            {
                Outputs = devices;
                if (string.IsNullOrWhiteSpace(Output)) settings.WeTypeOutputDeviceName = Outputs.FirstOrDefault() ?? "";
            }
            Address = detectedAddress ?? (testing ? "127.0.0.1" : NetworkAddressHelper.GetPreferredLocalIp());
            if (string.IsNullOrEmpty(Address) || (!testing && Address == "127.0.0.1")) throw new IOException("等待局域网连接");
            if (!Outputs.Contains(Output)) throw new IOException("等待虚拟声卡 " + Output);
            var id = ++generation;
            void Report(string? error) => post(() =>
            {
                if (disposed || id != generation) return;
                if (server?.Closed == true) { Stop(); Schedule(); }
                if (error != null) Error = error;
                else if (Talking || (Listening && State.Count > 0)) Error = null;
                Changed?.Invoke();
            });
            if (testing)
            {
                var silent = new SilentProbe();
                server = new BridgeServer(IPAddress.Parse(Address), 0, silent, silent, Report);
            }
            else if (gateway != null)
            {
                if (!gateway.Listening) throw new IOException(gateway.Error ?? $"统一端口 {gateway.Port} 未就绪");
                keys.SetHotkey(BridgeHotkeyDefinition.Parse(settings.BridgeHotkey).ForSession(UseKeys));
                cable = new CableOutput(Output);
                server = new BridgeServer(gateway.Port, cable, keys, Report);
                var currentServer = server;
                gateway.BinaryHandler = (tcp, stream, prefetched, ct) =>
                    currentServer.AcceptGatewayBinaryClientAsync(tcp, stream, prefetched, ct);
            }
            else
            {
                keys.SetHotkey(BridgeHotkeyDefinition.Parse(settings.BridgeHotkey).ForSession(UseKeys));
                cable = new CableOutput(Output);
                server = new BridgeServer(IPAddress.Parse(Address), settings.Port, cable, keys, Report);
            }
            if (!testing)
            {
                server.MobileCaptureRequested += active => MobileCaptureRequested?.Invoke(active);
                server.WatchCapture(AutoMic);
            }
            server.SetSessionTitles(SyncSessionTitles);
            server.SetWeatherLocation(WeatherProvince, WeatherCity, WeatherCounty, broadcast: false);
            if (screen != null) server.Publish(screen, initial: true);
            server.Volume = Volume;
            Code = MakeCode(Address, Port, PairUriFactory);
        }
        catch (Exception e)
        {
            Stop();
            Error = e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }
                ? $"端口 {settings.Port} 被占用或拒绝，正在等待端口可用" : e.Message;
        }
        Schedule();
    }
    internal static SvgDocument MakeCode(string address, int port, Func<string, int, string>? uriFactory = null)
    {
        var payload = uriFactory != null ? uriFactory(address, port) : $"mobiletopcinput://connect?host={address}&port={port}";
        using var qr = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var matrix = qr.ModuleMatrix;
        var svg = new StringBuilder($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {matrix.Count} {matrix.Count}'><rect width='{matrix.Count}' height='{matrix.Count}' fill='#ffffff'/><path fill='#0d1a32' d='");
        for (int y = 0; y < matrix.Count; y++)
            for (int x = 0; x < matrix.Count; x++)
            {
                if (!matrix[y][x]) continue;
                int left = x;
                while (x + 1 < matrix.Count && matrix[y][x + 1]) x++;
                svg.Append($"M{left} {y}h{x - left + 1}v1H{left}Z");
            }
        return SvgDocument.Parse(svg.Append("'/></svg>").ToString());
    }
    void Stop()
    {
        generation++;
        if (!disposed) monitor.Change(Timeout.Infinite, Timeout.Infinite);
        Error = null;
        Code = null;
        if (gateway != null) gateway.BinaryHandler = null;
        var old = server;
        server = null;
        try { old?.Dispose(); }
        catch (Exception ex) { Error = ex.Message; }
        try { cable?.Dispose(); }
        catch (Exception ex) { Error = ex.Message; }
        cable = null;
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!testing)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
        monitor.Dispose();
        Stop();
        keys.Dispose();
    }

    sealed class SilentProbe : IWeTypeHotkeyController, IWeTypeAudioOutput
    {
        public void Press() { }
        public void Release() { }
        public void AddSamples(byte[] bytes) { }
        public void AddSilence(TimeSpan duration) { }
        public void ClearBuffer() { }
        public TimeSpan BufferedDuration => TimeSpan.Zero;
        public Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
