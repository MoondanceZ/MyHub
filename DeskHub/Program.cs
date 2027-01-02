using DeskHub.Scheduling;
using DeskHub.Sessions;
using DeskHub.Storage;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;

namespace DeskHub;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if (Mobile.PrivilegedRemoteService.TryHandleCliArgs(args, out int rdExitCode))
                return rdExitCode;
            bool isolated = args.Contains("--verify");
            var sendPaths = ExtractSendPaths(args);
            bool hasSend = !isolated && sendPaths.Length > 0 && DesktopSendQueue.Enqueue(sendPaths);
            using var instance = new DesktopInstance(isolated, args.Contains("--startup"), hasSend);
            if (!instance.IsFirst) return 0;
            if (!isolated)
            {
                EnsureNotificationIdentity();
                ShellContextMenu.EnsureRegistered();
            }
            var platform = new AwAUI.Win32.Win32Platform();
            using var gateway = new Net.UnifiedPortGateway(Net.UnifiedPortGateway.DefaultPort, args.Contains("--verify"));
            using var sessions = new SessionMonitor(action => platform.Dispatcher.Post(action), args.Contains("--verify"));
            using var voice = new BridgeHost(action => platform.Dispatcher.Post(action), args.Contains("--verify"), gateway);
            using var telemetry = new Monitoring.Telemetry(action => platform.Dispatcher.Post(action), voice.Sync);
            using var clipboard = new Clipboard.ClipboardService(action => platform.Dispatcher.Post(action), args.Contains("--verify"));
            using var mobile = new Mobile.MobileHubServer(voice, telemetry, sessions, action => platform.Dispatcher.Post(action), args.Contains("--verify"), gateway, clipboard);
            using var remotePc = new RemotePc.RemotePcService(mobile, action => platform.Dispatcher.Post(action), args.Contains("--verify"));
            using var schedules = ScheduleService.CreateDefault(sessions, action => platform.Dispatcher.Post(action), args.Contains("--verify"));
            voice.PairUriFactory = mobile.BuildPairingUri;
            voice.RefreshCode();
            voice.Sync(sessions.Screen);
            sessions.Changed += () => voice.Sync(sessions.Screen);
            EventHandler cleanup = (_, _) => { remotePc.Dispose(); schedules.Dispose(); mobile.Dispose(); clipboard.Dispose(); voice.Dispose(); gateway.Dispose(); if (!isolated) DeskHubDb.Default.Dispose(); };
            AppDomain.CurrentDomain.ProcessExit += cleanup;
            var result = AwAppBuilder.Create().UsePlatform(platform)
                .UseSoftwareRenderer().UseDefaultTextEngine()
                .ConfigureHost(host => host.UseFluentTheme())
                .RunApplication(new DeskApp(platform, args, voice, instance, telemetry, sessions, mobile, remotePc, clipboard, schedules), args);
            AppDomain.CurrentDomain.ProcessExit -= cleanup;
            return Environment.ExitCode == 0 ? result : Environment.ExitCode;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "DeskHub-startup.log"), e.ToString());
            return 1;
        }
    }
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    internal const string AppUserModelId = "DeskHub";

    static string[] ExtractSendPaths(string[] args)
    {
        List<string> paths = [];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--send")
            {
                for (int j = i + 1; j < args.Length && !args[j].StartsWith("--", StringComparison.Ordinal); j++)
                    paths.Add(args[j]);
                break;
            }
        }
        return [.. paths];
    }

    static void EnsureNotificationIdentity()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub");
            Directory.CreateDirectory(dir);
            string iconPath = Path.Combine(dir, "DeskHub.png");
            byte[] png = Assets.Bytes("Assets.DeskHub.png");
            if (!File.Exists(iconPath) || new FileInfo(iconPath).Length != png.Length)
                File.WriteAllBytes(iconPath, png);
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
            key?.SetValue("DisplayName", "DeskHub", Microsoft.Win32.RegistryValueKind.String);
            key?.SetValue("IconUri", iconPath, Microsoft.Win32.RegistryValueKind.String);
            key?.SetValue("IconBackgroundColor", "0", Microsoft.Win32.RegistryValueKind.String);
        }
        catch { }
    }
}

internal sealed class DeskApp(PlatformBackend platform, string[] args, BridgeHost voice, DesktopInstance instance, Monitoring.Telemetry telemetry, SessionMonitor sessions, Mobile.MobileHubServer mobile, RemotePc.RemotePcService remotePc, Clipboard.ClipboardService clipboard, ScheduleService schedules) : Application
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool MessageBeep(uint type);
    TrayIcon? tray;
    Clipboard.ClipboardQuickWindow? quickClipboard;
    bool exiting;
    public override void OnFrameworkInitializationCompleted()
    {
        var desktop = (DesktopApplicationLifetime)Lifetime!;
        var icon = PngCodec.Decode(Assets.Bytes("Assets.DeskHub.png"));
        var screen = platform.Screens!.Primary!;
        double width = Math.Clamp(screen.WorkingArea.Width - 48, 850, 1200);
        double height = Math.Clamp(screen.WorkingArea.Height - 48, 590, 800);
        if (args.Contains("--verify")) { width = 1200; height = 800; }
        if (args.Contains("--small")) { width = 850; height = 590; }
        if (args.Contains("--verify") && args.Contains("--wide")) { width = 1920; height = 1032; }
        tray = platform.GetService<TrayIconProvider>()?.Create();
        bool startup = args.Contains("--startup") && tray != null;
        bool hideOnOpen = startup;
        var window = new Window(new WindowOptions
        {
            Title = "DeskHub",
            ShowActivated = !startup,
            State = startup ? WindowState.Minimized : WindowState.Normal,
            Size = new Size((float)width, (float)height),
            MinWidth = 850,
            MinHeight = 590,
            StartupLocation = WindowStartupLocation.CenterScreen,
            Icon = icon,
            Decorations = WindowDecorations.ExtendClientArea
        });
        Shell? shell = null;
        void Restore()
        {
            if (exiting) return;
            hideOnOpen = false;
            if (!window.IsVisible) window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.BringToFront();
            window.Activate();
            if (window.TryGetPlatformHandle() is { IsValid: true } handle)
                UiSupport.EnsureForeground(handle.Handle);
            else
                UiSupport.EnsureForeground();
            shell?.NotifyWindowShown();
        }
        void Exit()
        {
            exiting = true;
            remotePc.Dispose();
            quickClipboard?.Dispose();
            quickClipboard = null;
            DesktopToast.Shutdown();
            tray?.Dispose();
            tray = null;
            desktop.Shutdown(0);
        }
        void OpenQuickClipboard()
        {
            if (exiting || args.Contains("--verify")) return;
            quickClipboard?.Toggle();
        }
        shell = new Shell(window, Exit, voice, telemetry, sessions, mobile, remotePc, clipboard, schedules, OpenQuickClipboard, args.Contains("--verify"), action => platform.Dispatcher.Post(action));
        if (!args.Contains("--verify"))
        {
            quickClipboard = new Clipboard.ClipboardQuickWindow(
                platform,
                icon,
                voice,
                mobile,
                clipboard,
                openMainClipboard: () =>
                {
                    shell.Go(10);
                    Restore();
                },
                post: action => platform.Dispatcher.Post(action));
            clipboard.HotkeyTriggered += () =>
            {
                if (!exiting) quickClipboard?.Toggle();
            };
        }
        if (!args.Contains("--verify"))
        {
            void ActivateNotification(string? payload) => platform.Dispatcher.Post(() =>
            {
                if (exiting) return;
                shell.NavigateFromNotification(payload);
                Restore();
            });
            DesktopToast.Initialize();
            DesktopToast.Activated += ActivateNotification;

            async Task ShowDesktopNotification(string id, string title, string body, string payload, string group)
            {
                if (exiting) return;
                if (DesktopToast.Show(id, title, body, payload, group)) return;
                try
                {
                    if (window.Notifications is { } svc)
                        await svc.ShowAsync(new NotificationRequest { Id = id, Title = title, Body = body, Payload = payload });
                    else if (!exiting)
                        MessageBeep(0x40);
                }
                catch (Exception e)
                {
                    System.Diagnostics.Debug.WriteLine(e);
                    if (!exiting) MessageBeep(0x40);
                }
            }

            sessions.Alerted += async batch =>
            {
                if (exiting) return;
                int waiting = batch.Count(s => s.State == Session.Waiting);
                var title = batch.Length == 1 ? $"{batch[0].Label} · {batch[0].State}" :
                    waiting == 0 ? $"{batch.Length} 个 AI 会话已结束" :
                    waiting == batch.Length ? $"{waiting} 个 AI 会话待确认" :
                    $"{waiting} 个待确认 · {batch.Length - waiting} 个已结束";
                if (batch.Length == 1 && batch[0].Questions > 0) title += $"（{batch[0].Questions} 个问题）";
                var body = string.Join("、", batch.Take(3).Select(s => s.Title));
                await ShowDesktopNotification(Guid.NewGuid().ToString("N")[..16], title, body, "sessions", "sessions");
            };
            var batteryLowSent = new HashSet<long>();
            var batteryFullSent = new HashSet<long>();
            voice.Changed += async () =>
            {
                if (exiting || !voice.BatteryAlert) return;
                foreach (var p in voice.Panels)
                {
                    if (!p.HasBattery) continue;
                    int pct = p.BatteryPercent;
                    bool charging = p.BatteryCharging;
                    if (!charging && pct <= 15 && batteryLowSent.Add(p.Id))
                    {
                        await ShowDesktopNotification("bat-low-" + p.Id, $"设备电量偏低 · {pct}%", $"设备 {p.Address} 请及时充电。", "device", "device");
                    }
                    else if (charging || pct >= 25) batteryLowSent.Remove(p.Id);
                    if (charging && pct >= 100 && batteryFullSent.Add(p.Id))
                    {
                        await ShowDesktopNotification("bat-full-" + p.Id, "设备已充满 · 100%", $"设备 {p.Address} 已完成充电。", "device", "device");
                    }
                    else if (!charging || pct <= 95) batteryFullSent.Remove(p.Id);
                }
            };
            mobile.TransferNotified += async (title, body, completed) =>
            {
                if (exiting || !completed) return;
                await ShowDesktopNotification("mh-xfer-" + Guid.NewGuid().ToString("N")[..10], title, body, "transfer", "transfer");
            };
            schedules.Notified += async notice =>
            {
                if (exiting) return;
                string tag = "sched-" + (notice.RunId.Length >= 10 ? notice.RunId[..10] : notice.RunId);
                await ShowDesktopNotification(tag, notice.Title, notice.Body, notice.Payload, "schedule");
            };
            window.Opened += _ =>
            {
                if (window.Notifications is { } notifications)
                    notifications.Activated += e => ActivateNotification(e.Payload);
            };
        }
        if (tray != null)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            tray.Icon = icon;
            tray.ToolTip = "DeskHub · 声音桥接";
            tray.Menu = new NativeMenu();
            tray.Menu.Items.Add(new NativeMenuItem("打开 DeskHub", Restore));
            tray.Menu.Items.Add(new NativeMenuItem("AI 会话", () => { shell.Go(1); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("AI 助手", () => { shell.Go(8); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("定时任务", () => { shell.Go(11); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("远程电脑", () => { shell.GoDeviceCategory(Shell.DevCatRemote); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("声音桥接", () => { shell.Go(2); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("跨端互传", () => { shell.Go(9); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("剪切板", () => { shell.Go(10); Restore(); }));
            tray.Menu.Items.Add(new NativeMenuItem("剪切板快选", OpenQuickClipboard));
            var toggle = new NativeMenuItem("停止监听", voice.Toggle);
            tray.Menu.Items.Add(toggle);
            void UpdateTray()
            {
                if (tray == null || exiting) return;
                tray.ToolTip = $"DeskHub · {voice.Status} · AI 工作中 {sessions.Rows.Count(s => s.Active)}";
                toggle.Text = voice.WantsListening ? "停止监听" : "开始监听";
            }
            UpdateTray();
            voice.Changed += UpdateTray;
            sessions.Changed += UpdateTray;
            tray.Menu.Items.Add(NativeMenuItem.Separator());
            tray.Menu.Items.Add(new NativeMenuItem("退出 DeskHub", Exit));
            tray.ClickBehavior = TrayIconClickBehavior.ClickOpensActionRightClickOpensMenu;
            tray.Clicked += Restore;
            tray.IsVisible = true;
            window.ClosingRequested += e =>
            {
                if (!exiting && e.Reason != WindowCloseReason.ApplicationShutdown) { e.Cancel = true; shell.EndTrial(); window.Hide(); }
            };
        }
        window.Content = shell;
        window.Opened += _ =>
        {
            if (hideOnOpen) platform.Dispatcher.Post(() =>
            {
                if (hideOnOpen && !exiting) { hideOnOpen = false; window.Hide(); }
            });
            var host = window.Host!;
            var lastSize = host.Window.ClientSize;
            void Fit()
            {
                var size = host.Window.ClientSize;
                var scale = Math.Min(1, Math.Min(size.Width / 1160d, size.Height / 780d));
                if (scale > 0 && Math.Abs(host.ContentScale - scale) > 0.005) host.SetContentScale(scale);
                if (size != lastSize) { lastSize = size; shell.LayoutChanged(); }
            }
            host.FrameCompleted += _ => Fit();
            Fit();
        };
        if (args.Contains("--bridge") || (!voice.Listening && !args.Contains("--verify"))) shell.Go(2);
        if (args.Contains("--monitor")) shell.Go(5);
        if (args.Contains("--ai")) shell.Go(1);
        if (args.Contains("--assistant")) shell.Go(8);
        if (args.Contains("--clipboard")) shell.Go(10);
        if (args.Contains("--schedule")) shell.Go(11);
        if (args.Contains("--remote")) shell.GoDeviceCategory(Shell.DevCatRemote);
        if (args.Contains("--verify"))
            window.Opened += _ => platform.Dispatcher.Post(() =>
            {
                try
                {
                    if (startup && window.IsVisible) throw new InvalidOperationException("Startup did not hide window");
                    shell.Verify(tray, Restore, args.Contains("--small"), args.Contains("--notify-test"), args.Contains("--wide"));
                }
                catch (Exception e)
                {
                    Environment.ExitCode = 2;
                    File.WriteAllText("obj/verification/failure.log", e.ToString());
                }
                finally { Exit(); }
            });
        int sendDrainScheduled = 0;
        void ScheduleDrainSendQueue()
        {
            if (args.Contains("--verify") || exiting) return;
            if (Interlocked.Exchange(ref sendDrainScheduled, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(240);
                    Interlocked.Exchange(ref sendDrainScheduled, 0);
                    var queued = DesktopSendQueue.Drain();
                    if (queued.Length == 0 || exiting) return;
                    if (mobile.OnlineDevices.Length >= 2)
                    {
                        platform.Dispatcher.Post(() =>
                        {
                            if (exiting) return;
                            shell.PromptSendToPhones(queued);
                            Restore();
                        });
                    }
                    else
                    {
                        bool allImages = queued.All(p => Mobile.ThumbnailCache.IsImageFile(p));
                        mobile.OfferPcFiles(queued, allImages ? "photo" : "file");
                        platform.Dispatcher.Post(() =>
                        {
                            if (exiting) return;
                            shell.Go(9);
                            Restore();
                        });
                    }
                }
                catch
                {
                    Interlocked.Exchange(ref sendDrainScheduled, 0);
                }
            });
        }
        if (args.Contains("--send") && !args.Contains("--verify"))
        {
            shell.Go(9);
            window.Opened += _ => ScheduleDrainSendQueue();
        }
        instance.Listen(() => platform.Dispatcher.Post(Restore));
        instance.ListenSend(ScheduleDrainSendQueue);
        desktop.MainWindow = window;
    }
}

internal static class Assets
{
    public static byte[] Bytes(string name)
    {
        using var s = typeof(Assets).Assembly.GetManifestResourceStream("DeskHub." + name)
            ?? throw new FileNotFoundException(name);
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
    public static string Read(string name) => System.Text.Encoding.UTF8.GetString(Bytes(name));
}
