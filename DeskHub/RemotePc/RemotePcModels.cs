using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using DeskHub.Mobile;
using DeskHub.Storage;

namespace DeskHub.RemotePc;

internal sealed class PairedPcHost
{
    public string HostId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Alias { get; set; } = "";
    public string LanIp { get; set; } = "";
    public int LanPort { get; set; } = 8765;
    public string Token { get; set; } = "";
    public bool SupportsWan { get; set; }
    public string PreferredMode { get; set; } = "auto"; // auto | lan | wan
    public string Quality { get; set; } = "ultra"; // smooth | balanced | ultra_eco | ultra | original
    public int Fps { get; set; } = 60;
    public string Codec { get; set; } = "auto"; // auto | hevc | h264 | jpeg
    public bool ShowCursor { get; set; } = true;
    public long PairedAt { get; set; }
    public long LastConnectedAt { get; set; }

    [JsonIgnore]
    internal string DisplayName => !string.IsNullOrWhiteSpace(Alias) ? Alias : (string.IsNullOrWhiteSpace(Name) ? HostId : Name);

    internal PairedPcHost Clone() => new()
    {
        HostId = HostId,
        Name = Name,
        Alias = Alias,
        LanIp = LanIp,
        LanPort = LanPort,
        Token = Token,
        SupportsWan = SupportsWan,
        PreferredMode = PreferredMode,
        Quality = Quality,
        Fps = Fps,
        Codec = Codec,
        ShowCursor = ShowCursor,
        PairedAt = PairedAt,
        LastConnectedAt = LastConnectedAt,
    };
}

internal sealed class RemotePcClientConfig
{
    public string ClientDeviceId { get; set; } = "";
    public List<PairedPcHost> Hosts { get; set; } = [];
}

internal sealed record DiscoveredLanPc(
    string HostId,
    string Name,
    string Ip,
    int Port,
    string Version,
    long LastSeenMs);

internal sealed record CloudOnlinePc(
    string HostId,
    string Name,
    int ActiveSessions,
    long ConnectedAtMs);

internal sealed record RemotePcEndpoint(
    string HostId,
    string HostName,
    string Token,
    string ClientDeviceId,
    string ClientDeviceName,
    string LanIp,
    int LanPort,
    string RelayUrl,
    string RelayToken,
    int RelayUdpPort,
    string PreferredMode, // auto | lan | wan
    string Quality,
    int Fps,
    string Codec,
    bool ShowCursor)
{
    internal bool HasLan => !string.IsNullOrWhiteSpace(LanIp) && LanPort > 0;
    internal bool HasWan => !string.IsNullOrWhiteSpace(RelayUrl) && !string.IsNullOrWhiteSpace(RelayToken) && !string.IsNullOrWhiteSpace(HostId);
}

[JsonSerializable(typeof(RemotePcClientConfig))]
[JsonSerializable(typeof(PairedPcHost))]
[JsonSerializable(typeof(List<PairedPcHost>))]
internal sealed partial class RemotePcJsonContext : JsonSerializerContext;

internal static class RemotePcStore
{
    const string StoreKey = "remote_pc_client";
    const string DpapiPrefix = "dpapi:";

    internal static RemotePcClientConfig Load(bool testing)
    {
        if (testing)
        {
            return new RemotePcClientConfig
            {
                ClientDeviceId = "pc-test-client",
                Hosts =
                [
                    new PairedPcHost
                    {
                        HostId = "demo-host-office",
                        Name = "WORKSTATION-PRO",
                        LanIp = "192.168.0.188",
                        LanPort = 8765,
                        Token = "test-token",
                        SupportsWan = true,
                        Quality = "ultra",
                        Fps = 60,
                        PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    }
                ]
            };
        }

        try
        {
            var (found, loaded, _) = DeskHubDb.Default.LoadOrMigrateJson(
                StoreKey,
                "",
                RemotePcJsonContext.Default.RemotePcClientConfig);
            if (found && loaded != null)
            {
                loaded.Hosts ??= [];
                if (string.IsNullOrWhiteSpace(loaded.ClientDeviceId))
                    loaded.ClientDeviceId = "pc-" + MobileHubStore.NewToken(8);
                foreach (var h in loaded.Hosts)
                    h.Token = UnprotectSecret(h.Token);
                return loaded;
            }
        }
        catch { }

        var fresh = new RemotePcClientConfig
        {
            ClientDeviceId = "pc-" + MobileHubStore.NewToken(8),
            Hosts = []
        };
        Save(fresh, testing: false);
        return fresh;
    }

    internal static void Save(RemotePcClientConfig cfg, bool testing)
    {
        if (testing) return;
        try
        {
            var copy = new RemotePcClientConfig
            {
                ClientDeviceId = cfg.ClientDeviceId,
                Hosts = cfg.Hosts.Select(h =>
                {
                    var c = h.Clone();
                    c.Token = ProtectSecret(c.Token);
                    return c;
                }).ToList()
            };
            DeskHubDb.Default.SaveJson(StoreKey, copy, RemotePcJsonContext.Default.RemotePcClientConfig);
        }
        catch { }
    }

    static string ProtectSecret(string plain)
    {
        if (string.IsNullOrEmpty(plain) || plain.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return plain;
        try
        {
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(enc);
        }
        catch { return plain; }
    }

    static string UnprotectSecret(string raw)
    {
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return raw;
        try
        {
            var bytes = Convert.FromBase64String(raw[DpapiPrefix.Length..]);
            var dec = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec);
        }
        catch { return ""; }
    }
}
