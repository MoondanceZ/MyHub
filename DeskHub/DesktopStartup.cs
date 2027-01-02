using Microsoft.Win32;

namespace DeskHub;

internal static class DesktopStartup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "DeskHub";
    static string Command => $"\"{Environment.ProcessPath}\" --startup";

    internal static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static void Set(bool enabled)
    {
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), "DeskHub.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请从 DeskHub.exe 设置开机启动");
        using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
        if (enabled) key.SetValue(Name, Command, RegistryValueKind.String);
        else if (Enabled) key.DeleteValue(Name, false);
        if (Enabled != enabled) throw new IOException("无法更新当前用户的登录启动项");
    }
}

internal static class ShellContextMenu
{
    const string MenuKey = @"Software\Classes\*\shell\DeskHubSend";
    const string CommandKey = @"Software\Classes\*\shell\DeskHubSend\command";

    internal static void EnsureRegistered()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !string.Equals(Path.GetFileName(exe), "DeskHub.exe", StringComparison.OrdinalIgnoreCase))
                return;
            using var key = Registry.CurrentUser.CreateSubKey(MenuKey, writable: true);
            key?.SetValue("", "使用 DeskHub 发送到手机", RegistryValueKind.String);
            key?.SetValue("Icon", $"\"{exe}\",0", RegistryValueKind.String);
            key?.SetValue("MultiSelectModel", "Player", RegistryValueKind.String);
            using var cmd = Registry.CurrentUser.CreateSubKey(CommandKey, writable: true);
            cmd?.SetValue("", $"\"{exe}\" --send \"%1\"", RegistryValueKind.String);
        }
        catch { }
    }
}

internal static class DesktopSendQueue
{
    static readonly string QueueDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "send_queue");

    internal static bool Enqueue(IEnumerable<string> paths)
    {
        List<string> valid = [];
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                string full = Path.GetFullPath(raw.Trim('"'));
                if (File.Exists(full)) valid.Add(full);
            }
            catch { }
        }
        if (valid.Count == 0) return false;
        try
        {
            Directory.CreateDirectory(QueueDir);
            string tmp = Path.Combine(QueueDir, Guid.NewGuid().ToString("N") + ".tmp");
            string dst = Path.ChangeExtension(tmp, ".txt");
            File.WriteAllLines(tmp, valid);
            File.Move(tmp, dst, true);
            return true;
        }
        catch { return false; }
    }

    internal static string[] Drain()
    {
        if (!Directory.Exists(QueueDir)) return [];
        List<string> results = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var files = new DirectoryInfo(QueueDir).GetFiles("*.txt").OrderBy(f => f.CreationTimeUtc).ToArray();
            foreach (var f in files)
            {
                try
                {
                    foreach (var line in File.ReadAllLines(f.FullName))
                    {
                        string p = line.Trim();
                        if (p.Length > 0 && File.Exists(p) && seen.Add(p))
                            results.Add(p);
                    }
                    f.Delete();
                }
                catch { }
            }
        }
        catch { }
        return [.. results];
    }
}

// A second manual launch signals the tray instance before attempting to bind TCP.
// Right-click "Send with DeskHub" writes paths into LocalAppData\DeskHub\send_queue and signals Send.
internal sealed class DesktopInstance : IDisposable
{
    readonly EventWaitHandle activate;
    readonly EventWaitHandle sendSignal;
    RegisteredWaitHandle? waitActivate;
    RegisteredWaitHandle? waitSend;
    internal bool IsFirst { get; }
    internal DesktopInstance(bool isolated, bool background, bool hasSendPayload = false)
    {
        activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            isolated ? null : @"Local\DeskHub.Cloud.Desktop.Activate", out var first);
        sendSignal = new EventWaitHandle(false, EventResetMode.AutoReset,
            isolated ? null : @"Local\DeskHub.Cloud.Desktop.Send");
        IsFirst = first || isolated;
        if (!IsFirst)
        {
            if (hasSendPayload) sendSignal.Set();
            else if (!background) activate.Set();
        }
    }
    internal void Listen(Action restore) =>
        waitActivate = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => restore(), null, Timeout.Infinite, false);
    internal void ListenSend(Action onSend) =>
        waitSend = ThreadPool.RegisterWaitForSingleObject(sendSignal, (_, _) => onSend(), null, Timeout.Infinite, false);
    public void Dispose()
    {
        waitActivate?.Unregister(null);
        waitSend?.Unregister(null);
        activate.Dispose();
        sendSignal.Dispose();
    }
}
