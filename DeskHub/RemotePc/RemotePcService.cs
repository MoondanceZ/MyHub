using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DeskHub.Mobile;

namespace DeskHub.RemotePc;

internal sealed class RemotePcService : IDisposable
{
    const int DiscoveryPort = 48766;

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    readonly MobileHubServer mobile;
    readonly Action<Action> post;
    readonly bool testing;
    readonly object gate = new();
    readonly CancellationTokenSource stopCts = new();

    readonly RemotePcClientConfig config;
    readonly ConcurrentDictionary<string, DiscoveredLanPc> lanHosts = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, CloudOnlinePc> cloudHosts = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, RemotePcSession> activeSessions = new(StringComparer.OrdinalIgnoreCase);

    UdpClient? probeSocket;
    Task? probeRecvTask;
    bool refreshing;
    string lastCloudError = "";
    int disposed;

    internal event Action? Changed;
    internal event Action<string, string, ToastLevel>? Notified;

    internal string ClientDeviceId => config.ClientDeviceId;
    internal bool IsRefreshing => refreshing;
    internal string LastCloudError => lastCloudError;
    internal int ActiveSessionCount => activeSessions.Count;

    internal RemotePcService(MobileHubServer mobile, Action<Action> post, bool testing)
    {
        this.mobile = mobile;
        this.post = post;
        this.testing = testing;
        config = RemotePcStore.Load(testing);

        if (!testing)
        {
            StartLanDiscoverySocket();
        }
    }

    internal PairedPcHost[] PairedHosts
    {
        get
        {
            lock (gate)
            {
                return config.Hosts
                    .OrderByDescending(h => activeSessions.ContainsKey(h.HostId))
                    .ThenByDescending(h => IsHostOnline(h.HostId))
                    .ThenByDescending(h => h.LastConnectedAt)
                    .Select(h => h.Clone())
                    .ToArray();
            }
        }
    }

    internal bool LanDiscoveryEnabled => mobile.LanDiscoveryEnabled;

    internal void SetLanDiscoveryEnabled(bool enabled)
    {
        mobile.SetLanDiscoveryEnabled(enabled);
        if (!enabled)
        {
            // Drop any unpaired LAN-discovered entries immediately while keeping authenticated paired status
            HashSet<string> pairedIds;
            lock (gate) pairedIds = new HashSet<string>(config.Hosts.Select(h => h.HostId), StringComparer.OrdinalIgnoreCase);
            foreach (var key in lanHosts.Keys.ToArray())
                if (!pairedIds.Contains(key)) lanHosts.TryRemove(key, out _);
            NotifyChanged();
        }
        else if (!testing)
        {
            _ = RefreshDiscoveryAsync();
        }
    }

    internal DiscoveredLanPc[] LanDiscovered =>
        !mobile.LanDiscoveryEnabled
            ? []
            : lanHosts.Values
                .Where(h => Environment.TickCount64 - h.LastSeenMs <= 20_000)
                .OrderByDescending(h => h.LastSeenMs)
                .ToArray();

    internal CloudOnlinePc[] CloudOnline =>
        cloudHosts.Values.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    internal int OnlinePairedCount
    {
        get
        {
            lock (gate) return config.Hosts.Count(h => IsHostOnline(h.HostId));
        }
    }

    internal bool IsSessionOpen(string hostId) =>
        activeSessions.TryGetValue(hostId, out var s) && s.IsOpen;

    internal string ActiveTransportLabel(string hostId)
    {
        if (!activeSessions.TryGetValue(hostId, out var s) || !s.IsOpen) return "";
        return s.TransportKind switch
        {
            "lan_ws" => "局域网会话中",
            "wan_direct" => "P2P 会话中",
            "wan_relay" => "云端会话中",
            _ => "连接中…"
        };
    }

    internal DiscoveredLanPc? FindLanHost(string hostId) =>
        lanHosts.TryGetValue(hostId, out var h) && Environment.TickCount64 - h.LastSeenMs <= 20_000 ? h : null;

    internal CloudOnlinePc? FindCloudHost(string hostId) =>
        cloudHosts.TryGetValue(hostId, out var h) ? h : null;

    internal bool IsHostOnline(string hostId) => FindLanHost(hostId) != null || FindCloudHost(hostId) != null;

    void StartLanDiscoverySocket()
    {
        try
        {
            // Ephemeral local port (0) avoids colliding with MobileHubServer's own UDP :48766 listener!
            probeSocket = new UdpClient(0) { EnableBroadcast = true };
            probeRecvTask = Task.Run(() => LanDiscoveryReceiveLoopAsync(probeSocket, stopCts.Token));
        }
        catch { }
    }

    async Task LanDiscoveryReceiveLoopAsync(UdpClient sock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await sock.ReceiveAsync(ct);
                if (!mobile.LanDiscoveryEnabled) continue;
                using var doc = JsonDocument.Parse(res.Buffer);
                var root = doc.RootElement;
                string type = Str(root, "type");
                if (type is not ("mobilehub-announce" or "mobilehub-beacon")) continue;

                string hostId = Str(root, "hostId");
                if (hostId.Length == 0) hostId = res.RemoteEndPoint.Address.ToString();
                // Never list ourselves!
                if (string.Equals(hostId, mobile.HostId, StringComparison.OrdinalIgnoreCase)) continue;

                string ip = Str(root, "ip");
                if (ip.Length == 0 || ip == "127.0.0.1") ip = res.RemoteEndPoint.Address.ToString();
                if (ip == "127.0.0.1") continue;

                int port = root.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out int pv) && pv > 0 ? pv : 8765;
                string name = Str(root, "name");
                if (name.Length == 0) name = ip;
                string version = Str(root, "version");

                lanHosts[hostId] = new DiscoveredLanPc(hostId, name, ip, port, version, Environment.TickCount64);

                // Keep saved host's LAN IP up to date automatically if DHCP changed it
                bool savedUpdated = false;
                lock (gate)
                {
                    var saved = config.Hosts.FirstOrDefault(h => string.Equals(h.HostId, hostId, StringComparison.OrdinalIgnoreCase));
                    if (saved != null && (!string.Equals(saved.LanIp, ip, StringComparison.OrdinalIgnoreCase) || saved.LanPort != port || saved.Name != name))
                    {
                        saved.LanIp = ip;
                        saved.LanPort = port;
                        saved.Name = name;
                        savedUpdated = true;
                    }
                }
                if (savedUpdated) RemotePcStore.Save(config, testing);
                NotifyChanged();
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    internal void SendLanProbe()
    {
        if (testing || probeSocket == null || !mobile.LanDiscoveryEnabled) return;
        var payload = """{"type":"mobilehub-discover"}"""u8.ToArray();
        try { probeSocket.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort)); } catch { }

        string[] knownIps;
        lock (gate) knownIps = config.Hosts.Select(h => h.LanIp).Where(ip => !string.IsNullOrWhiteSpace(ip)).Distinct().ToArray();
        foreach (var ip in knownIps)
        {
            if (IPAddress.TryParse(ip, out var addr) && !IPAddress.IsLoopback(addr))
            {
                try { probeSocket.Send(payload, payload.Length, new IPEndPoint(addr, DiscoveryPort)); } catch { }
            }
        }
    }

    internal string LocalHostId => mobile.HostId;
    internal string LocalPairPin => mobile.PairPin;
    internal string BuildLocalMatchCode() => $"{mobile.HostId}-{mobile.PairPin}";

    internal static bool TryParseMatchCode(string? raw, out string hostId, out string pin)
    {
        hostId = "";
        pin = "";
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return false;

        if (text.StartsWith("myhub://", StringComparison.OrdinalIgnoreCase)) text = text["myhub://".Length..].Trim();
        else if (text.StartsWith("deskhub://", StringComparison.OrdinalIgnoreCase)) text = text["deskhub://".Length..].Trim();
        else if (text.StartsWith("MYHUB:", StringComparison.OrdinalIgnoreCase)) text = text["MYHUB:".Length..].Trim();

        // Support separators: '-', '#', ':', '/', whitespace, newline
        var parts = text.Split(['-', '#', ':', '/', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[1].Length == 6 && parts[1].All(char.IsAsciiDigit) && IsValidHostId(parts[0]))
        {
            hostId = parts[0].Trim();
            pin = parts[1].Trim();
            return true;
        }
        return false;
    }

    static bool IsValidHostId(string id) =>
        id.Length is >= 6 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal async Task RefreshDiscoveryAsync()
    {
        if (testing) return;
        refreshing = true;
        NotifyChanged();

        SendLanProbe();
        await Task.WhenAll(RefreshPairedLanStatusAsync(), RefreshPairedCloudStatusAsync());

        // Prune stale LAN entries
        long now = Environment.TickCount64;
        foreach (var kv in lanHosts)
            if (now - kv.Value.LastSeenMs > 20_000) lanHosts.TryRemove(kv.Key, out _);

        refreshing = false;
        NotifyChanged();
    }

    // Authenticated unicast LAN reachability check for ALREADY-PAIRED hosts.
    // Works even when LAN auto-discovery is disabled (zero UDP broadcasts, requires paired Bearer token).
    async Task RefreshPairedLanStatusAsync()
    {
        PairedPcHost[] candidates;
        lock (gate)
        {
            candidates = config.Hosts
                .Where(h => !string.IsNullOrWhiteSpace(h.LanIp) && h.LanPort > 0 && !string.IsNullOrWhiteSpace(h.Token))
                .Select(h => h.Clone())
                .ToArray();
        }
        if (candidates.Length == 0) return;

        var tasks = candidates.Select(async h =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
                cts.CancelAfter(1500);
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{h.LanIp}:{h.LanPort}/api/pair/verify");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {h.Token}");
                using var resp = await Http.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    if (!mobile.LanDiscoveryEnabled) lanHosts.TryRemove(h.HostId, out _);
                    return;
                }
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                {
                    string name = Str(root, "name");
                    if (name.Length == 0) name = h.DisplayName;
                    lanHosts[h.HostId] = new DiscoveredLanPc(h.HostId, name, h.LanIp, h.LanPort, "", Environment.TickCount64);
                }
            }
            catch
            {
                if (!mobile.LanDiscoveryEnabled) lanHosts.TryRemove(h.HostId, out _);
            }
        }).ToArray();

        await Task.WhenAll(tasks);
    }

    // Only checks online status of ALREADY-PAIRED hosts via /api/remote/hosts/{hostId}/status.
    // Never enumerates unpaired remote hosts on CloudHub.
    async Task RefreshPairedCloudStatusAsync()
    {
        string relayUrl = mobile.RelayUrl.Trim().TrimEnd('/');
        string relayToken = mobile.RelayToken.Trim();
        if (string.IsNullOrWhiteSpace(relayUrl) || string.IsNullOrWhiteSpace(relayToken))
        {
            cloudHosts.Clear();
            lastCloudError = "";
            return;
        }

        string[] pairedIds;
        lock (gate)
        {
            pairedIds = config.Hosts
                .Select(h => h.HostId)
                .Where(id => !string.IsNullOrWhiteSpace(id) && !string.Equals(id, mobile.HostId, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        if (pairedIds.Length == 0)
        {
            cloudHosts.Clear();
            lastCloudError = "";
            return;
        }

        string? firstErr = null;
        var tasks = pairedIds.Select(async hostId =>
        {
            try
            {
                string path = $"/api/remote/hosts/{Uri.EscapeDataString(hostId)}/status?token={Uri.EscapeDataString(relayToken)}";
                var (ok, body, status) = await GetWithHttpsFallbackAsync(relayUrl, path, relayToken, stopCts.Token);
                if (!ok)
                {
                    firstErr ??= status == 401 ? "CloudHub Token 鉴权失败" : $"CloudHub 状态查询失败 ({status})";
                    return;
                }
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                bool online = root.TryGetProperty("online", out var onEl) && onEl.ValueKind == JsonValueKind.True;
                if (online)
                {
                    string name = Str(root, "name");
                    if (name.Length == 0) name = hostId;
                    cloudHosts[hostId] = new CloudOnlinePc(hostId, name, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    lock (gate)
                    {
                        var saved = config.Hosts.FirstOrDefault(x => string.Equals(x.HostId, hostId, StringComparison.OrdinalIgnoreCase));
                        if (saved != null && !saved.SupportsWan)
                        {
                            saved.SupportsWan = true;
                            RemotePcStore.Save(config, testing);
                        }
                    }
                }
                else
                {
                    cloudHosts.TryRemove(hostId, out _);
                }
            }
            catch (Exception ex)
            {
                firstErr ??= "CloudHub 查询异常：" + ex.Message;
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        var pairedSet = new HashSet<string>(pairedIds, StringComparer.OrdinalIgnoreCase);
        foreach (var key in cloudHosts.Keys.ToArray())
            if (!pairedSet.Contains(key)) cloudHosts.TryRemove(key, out _);
        lastCloudError = firstErr ?? "";
    }

    internal async Task<(bool Ok, string Message)> PairLanAsync(string ip, int port, string pin)
    {
        string cleanIp = (ip ?? "").Trim();
        string cleanPin = (pin ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanIp)) return (false, "请输入目标电脑 IP 地址");
        if (cleanPin.Length != 6) return (false, "请输入 6 位数字配对码");
        int p = port > 0 ? port : 8765;

        string payload = RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("pin", cleanPin);
            w.WriteString("deviceId", config.ClientDeviceId);
            w.WriteString("deviceName", Environment.MachineName + " (PC)");
            w.WriteEndObject();
        });

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{cleanIp}:{p}/api/pair/pin")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await Http.SendAsync(req, stopCts.Token);
            string body = await resp.Content.ReadAsStringAsync(stopCts.Token);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!resp.IsSuccessStatusCode || !root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
                return (false, Str(root, "error") is { Length: > 0 } err ? err : $"配对失败 ({(int)resp.StatusCode})");

            string hostId = Str(root, "hostId");
            if (string.Equals(hostId, mobile.HostId, StringComparison.OrdinalIgnoreCase))
                return (false, "不能与本机电脑配对");
            string token = Str(root, "token");
            string name = Str(root, "name");
            if (name.Length == 0) name = cleanIp;
            if (hostId.Length == 0) hostId = cleanIp;

            UpsertPairedHost(hostId, name, cleanIp, p, token, supportsWan: cloudHosts.ContainsKey(hostId));
            return (true, $"已成功配对局域网电脑「{name}」");
        }
        catch (Exception ex)
        {
            return (false, "局域网配对失败：" + ex.Message);
        }
    }

    internal async Task<(bool Ok, string Message)> PairCloudAsync(string hostId, string pin)
    {
        string cleanId = (hostId ?? "").Trim();
        string cleanPin = (pin ?? "").Trim();
        if (cleanId.Length == 0) return (false, "请输入目标电脑的设备代码（Host ID）或粘贴远程匹配码");
        if (string.Equals(cleanId, mobile.HostId, StringComparison.OrdinalIgnoreCase))
            return (false, "不能与本机电脑配对");
        if (cleanPin.Length != 6) return (false, "请输入 6 位数字配对码");

        string relayUrl = mobile.RelayUrl.Trim().TrimEnd('/');
        string relayToken = mobile.RelayToken.Trim();
        if (string.IsNullOrWhiteSpace(relayUrl) || string.IsNullOrWhiteSpace(relayToken))
            return (false, "请先在「设备管理 → 云端互联」配置 CloudHub");

        string payload = RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("hostId", cleanId);
            w.WriteString("pin", cleanPin);
            w.WriteString("deviceId", config.ClientDeviceId);
            w.WriteString("deviceName", Environment.MachineName + " (PC)");
            w.WriteEndObject();
        });

        try
        {
            var (ok, body, status) = await PostWithHttpsFallbackAsync(
                relayUrl, $"/api/remote/pair?token={Uri.EscapeDataString(relayToken)}", relayToken, payload, stopCts.Token);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!ok || !root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
                return (false, Str(root, "error") is { Length: > 0 } err ? err : $"云端配对失败 ({status})");

            string token = Str(root, "token");
            string name = Str(root, "name");
            if (name.Length == 0) name = Str(root, "hostName");
            if (name.Length == 0 && cloudHosts.TryGetValue(cleanId, out var ch)) name = ch.Name;
            if (name.Length == 0) name = cleanId;
            string ip = Str(root, "ip");
            int port = root.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out int pv) && pv > 0 ? pv : 8765;

            UpsertPairedHost(cleanId, name, ip, port, token, supportsWan: true);
            return (true, $"已通过 CloudHub 配对「{name}」");
        }
        catch (Exception ex)
        {
            return (false, "云端配对失败：" + ex.Message);
        }
    }

    void UpsertPairedHost(string hostId, string name, string ip, int port, string token, bool supportsWan)
    {
        lock (gate)
        {
            var existing = config.Hosts.FirstOrDefault(h => string.Equals(h.HostId, hostId, StringComparison.OrdinalIgnoreCase));
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (existing != null)
            {
                existing.Name = name;
                if (!string.IsNullOrWhiteSpace(ip)) existing.LanIp = ip;
                if (port > 0) existing.LanPort = port;
                if (!string.IsNullOrWhiteSpace(token)) existing.Token = token;
                if (supportsWan) existing.SupportsWan = true;
                existing.PairedAt = now;
            }
            else
            {
                config.Hosts.Insert(0, new PairedPcHost
                {
                    HostId = hostId,
                    Name = name,
                    LanIp = ip,
                    LanPort = port > 0 ? port : 8765,
                    Token = token,
                    SupportsWan = supportsWan,
                    PairedAt = now,
                });
            }
            RemotePcStore.Save(config, testing);
        }
        NotifyChanged();
    }

    internal void RemovePairedHost(string hostId)
    {
        if (activeSessions.TryRemove(hostId, out var sess))
            sess.Dispose();
        lock (gate)
        {
            config.Hosts.RemoveAll(h => string.Equals(h.HostId, hostId, StringComparison.OrdinalIgnoreCase));
            RemotePcStore.Save(config, testing);
        }
        NotifyChanged();
    }

    internal void UpdateHostPrefs(string hostId, string quality, int fps, string codec, bool showCursor)
    {
        lock (gate)
        {
            var h = config.Hosts.FirstOrDefault(x => string.Equals(x.HostId, hostId, StringComparison.OrdinalIgnoreCase));
            if (h == null) return;
            h.Quality = quality;
            h.Fps = fps;
            h.Codec = codec;
            h.ShowCursor = showCursor;
            RemotePcStore.Save(config, testing);
        }
        NotifyChanged();
    }

    internal (bool Ok, string Message) OpenRemoteDesktop(string hostId, string? modeOverride = null)
    {
        if (testing) return (true, "测试模式下已模拟打开远程桌面");

        if (activeSessions.TryGetValue(hostId, out var existing))
        {
            if (existing.IsOpen)
            {
                existing.BringToFront();
                return (true, $"已前置「{existing.HostName}」远程桌面窗口");
            }
            activeSessions.TryRemove(hostId, out _);
            existing.Dispose();
        }

        PairedPcHost? host;
        lock (gate)
        {
            var found = config.Hosts.FirstOrDefault(h => string.Equals(h.HostId, hostId, StringComparison.OrdinalIgnoreCase));
            if (found == null) return (false, "未找到该已配对电脑");
            found.LastConnectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            RemotePcStore.Save(config, testing);
            host = found.Clone();
        }

        var lan = FindLanHost(host.HostId);
        string lanIp = lan?.Ip ?? host.LanIp;
        int lanPort = lan?.Port ?? host.LanPort;

        var ep = new RemotePcEndpoint(
            HostId: host.HostId,
            HostName: host.DisplayName,
            Token: host.Token,
            ClientDeviceId: config.ClientDeviceId,
            ClientDeviceName: Environment.MachineName + " (PC)",
            LanIp: lanIp,
            LanPort: lanPort,
            RelayUrl: mobile.RelayUrl,
            RelayToken: mobile.RelayToken,
            RelayUdpPort: mobile.RelayUdpPort,
            PreferredMode: modeOverride ?? host.PreferredMode,
            Quality: host.Quality,
            Fps: host.Fps,
            Codec: host.Codec,
            ShowCursor: host.ShowCursor);

        var session = new RemotePcSession(
            ep,
            notify: (title, msg, lvl) => post(() => Notified?.Invoke(title, msg, lvl)),
            onClosed: s =>
            {
                activeSessions.TryRemove(s.HostId, out _);
                NotifyChanged();
            },
            onSavePrefs: UpdateHostPrefs);

        if (!session.Start())
        {
            session.Dispose();
            return (false, "无法创建远程桌面窗口");
        }

        activeSessions[host.HostId] = session;
        NotifyChanged();
        return (true, $"正在连接「{host.DisplayName}」…");
    }

    static async Task<(bool Ok, string Body, int Status)> GetWithHttpsFallbackAsync(string baseUrl, string path, string bearer, CancellationToken ct)
    {
        async Task<HttpResponseMessage> Send(string b)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, b + path);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
            return await Http.SendAsync(req, ct);
        }
        using var r1 = await Send(baseUrl);
        HttpResponseMessage r = r1;
        HttpResponseMessage? r2 = null;
        if ((int)r.StatusCode is 301 or 302 or 307 or 308 && baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            r2 = await Send("https://" + baseUrl["http://".Length..]);
            r = r2;
        }
        try { return (r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(ct), (int)r.StatusCode); }
        finally { r2?.Dispose(); }
    }

    static async Task<(bool Ok, string Body, int Status)> PostWithHttpsFallbackAsync(string baseUrl, string path, string bearer, string json, CancellationToken ct)
    {
        async Task<HttpResponseMessage> Send(string b)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, b + path);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return await Http.SendAsync(req, ct);
        }
        using var r1 = await Send(baseUrl);
        HttpResponseMessage r = r1;
        HttpResponseMessage? r2 = null;
        if ((int)r.StatusCode is 301 or 302 or 307 or 308 or 405 && baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            r2 = await Send("https://" + baseUrl["http://".Length..]);
            r = r2;
        }
        try { return (r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(ct), (int)r.StatusCode); }
        finally { r2?.Dispose(); }
    }

    static string Str(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "").Trim()
            : "";

    void NotifyChanged() => post(() => Changed?.Invoke());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { stopCts.Cancel(); } catch { }
        foreach (var kv in activeSessions.ToArray())
        {
            if (activeSessions.TryRemove(kv.Key, out var sess))
                sess.Dispose();
        }
        try { probeSocket?.Close(); } catch { }
        try { probeRecvTask?.Wait(300); } catch { }
        stopCts.Dispose();
    }
}
