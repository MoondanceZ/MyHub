using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskHub.Storage;

namespace DeskHub.Mobile;

internal sealed class TrustedMobileDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Token { get; set; } = "";
    public long PairedAt { get; set; }
}

internal sealed class MobileMacro
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Action { get; set; } = "";
    public string Payload { get; set; } = "";
}

internal sealed class MobileTransferItem
{
    public string Id { get; set; } = "";
    public string Direction { get; set; } = "phone_to_pc"; // phone_to_pc | pc_to_phone
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Mime { get; set; } = "application/octet-stream";
    public string LocalPath { get; set; } = "";
    public long Timestamp { get; set; }
    public string Source { get; set; } = "file"; // file | photo | scan | screenshot
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
}

internal sealed class MobileHubConfig
{
    public string HostId { get; set; } = "";
    public int Port { get; set; } = 8765;
    public string DownloadDir { get; set; } = "";
    public bool AllowRemoteControl { get; set; } = true;
    public bool LanDiscoveryEnabled { get; set; } = false;
    public bool AutoAcceptFiles { get; set; } = true;
    // Phase 2 WAN relay / internet access (CloudHub signaling + STUN + fallback relay)
    public bool RelayEnabled { get; set; } = false;
    public string RelayUrl { get; set; } = "";
    public string RelayToken { get; set; } = "";
    public int RelayUdpPort { get; set; } = 8096;
    public List<TrustedMobileDevice> TrustedDevices { get; set; } = [];
    public List<MobileMacro> Macros { get; set; } = [];
}

internal sealed class MobileClipboardItem
{
    public string Source { get; set; } = "pc"; // pc | phone
    public string Text { get; set; } = "";
    public long Timestamp { get; set; }
    public string DeviceName { get; set; } = "";
}

[JsonSerializable(typeof(MobileHubConfig))]
[JsonSerializable(typeof(TrustedMobileDevice))]
[JsonSerializable(typeof(MobileMacro))]
[JsonSerializable(typeof(MobileTransferItem))]
[JsonSerializable(typeof(List<MobileTransferItem>))]
[JsonSerializable(typeof(MobileClipboardItem))]
[JsonSerializable(typeof(List<MobileClipboardItem>))]
internal partial class MobileHubJsonContext : JsonSerializerContext { }

internal static class MobileHubStore
{
    const string ConfigKey = "mobile_hub_config";
    const string TransfersKey = "mobile_transfers";
    const string ClipboardKey = "mobile_clipboard";

    static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "mobile_hub.json");

    static readonly string TransfersPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "mobile_transfers.json");

    static readonly string ClipboardPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "mobile_clipboard.json");

    internal static List<MobileClipboardItem> LoadClipboard(bool testing)
    {
        if (testing) return [];
        try
        {
            var (found, list, _) = DeskHubDb.Default.LoadOrMigrateJson(
                ClipboardKey,
                ClipboardPath,
                MobileHubJsonContext.Default.ListMobileClipboardItem);
            return found ? list?.Where(c => !string.IsNullOrWhiteSpace(c.Text)).Take(5).ToList() ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static void SaveClipboard(List<MobileClipboardItem> items)
    {
        try
        {
            DeskHubDb.Default.SaveJson(ClipboardKey, items, MobileHubJsonContext.Default.ListMobileClipboardItem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static List<MobileTransferItem> LoadTransfers(bool testing)
    {
        if (testing) return [];
        try
        {
            var (found, list, _) = DeskHubDb.Default.LoadOrMigrateJson(
                TransfersKey,
                TransfersPath,
                MobileHubJsonContext.Default.ListMobileTransferItem);
            return found ? list?.Take(100).ToList() ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static void SaveTransfers(List<MobileTransferItem> items)
    {
        try
        {
            DeskHubDb.Default.SaveJson(TransfersKey, items, MobileHubJsonContext.Default.ListMobileTransferItem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string DefaultDownloadDir()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, "Downloads", "DeskHub");
    }

    internal static List<MobileMacro> DefaultMacros() =>
    [
        new() { Id = "lock", Label = "锁屏", Action = "lock", Payload = "" },
        new() { Id = "screen_off", Label = "息屏", Action = "screen_off", Payload = "" },
        new() { Id = "mute", Label = "一键静音", Action = "mute", Payload = "" },
        new() { Id = "display_mode", Label = "屏幕复制", Action = "display_mode", Payload = "" },
        new() { Id = "desktop", Label = "显示桌面", Action = "hotkey", Payload = "Win+D" },
        new() { Id = "sleep", Label = "睡眠", Action = "sleep", Payload = "" },
        new() { Id = "restart", Label = "重启", Action = "restart", Payload = "" },
        new() { Id = "shutdown", Label = "关机", Action = "shutdown", Payload = "" }
    ];

    internal static MobileHubConfig Load(bool testing)
    {
        MobileHubConfig cfg = new();
        if (!testing)
        {
            try
            {
                var (found, loaded, _) = DeskHubDb.Default.LoadOrMigrateJson(
                    ConfigKey,
                    ConfigPath,
                    MobileHubJsonContext.Default.MobileHubConfig);
                if (found && loaded != null) cfg = loaded;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                cfg = new();
            }
        }
        bool changed = false;
        if (string.IsNullOrWhiteSpace(cfg.HostId))
        {
            cfg.HostId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            changed = true;
        }
        if (cfg.Port is < 1024 or > 65535)
        {
            cfg.Port = 8765;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(cfg.DownloadDir))
        {
            cfg.DownloadDir = DefaultDownloadDir();
            changed = true;
        }
        if (cfg.Macros.Count == 0)
        {
            cfg.Macros = DefaultMacros();
            changed = true;
        }
        else if (!cfg.Macros.Any(m => m.Action is "sleep" or "restart" or "shutdown"))
        {
            cfg.Macros.RemoveAll(m => m.Id == "switch_win");
            cfg.Macros.Add(new() { Id = "sleep", Label = "睡眠", Action = "sleep", Payload = "" });
            cfg.Macros.Add(new() { Id = "restart", Label = "重启", Action = "restart", Payload = "" });
            cfg.Macros.Add(new() { Id = "shutdown", Label = "关机", Action = "shutdown", Payload = "" });
            changed = true;
        }
        int screenshotIdx = cfg.Macros.FindIndex(m => m.Id == "screenshot" || m.Action == "screenshot");
        if (screenshotIdx >= 0 && !cfg.Macros.Any(m => m.Action == "display_mode"))
        {
            cfg.Macros[screenshotIdx] = new() { Id = "display_mode", Label = "屏幕复制", Action = "display_mode", Payload = "" };
            changed = true;
        }
        if (!testing && changed) Save(cfg);
        return cfg;
    }

    internal static void Save(MobileHubConfig cfg)
    {
        try
        {
            DeskHubDb.Default.SaveJson(ConfigKey, cfg, MobileHubJsonContext.Default.MobileHubConfig);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string NewToken(int bytes = 24) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    internal static string NewPin()
    {
        int value = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return value.ToString("D6");
    }
}
