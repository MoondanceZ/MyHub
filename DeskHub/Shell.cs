using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using static DeskHub.Visuals;

namespace DeskHub;

internal enum ToastLevel
{
    Info,
    Warn,
    Error
}

internal sealed partial class Shell(Window window, Action quit, BridgeHost voice, Monitoring.Telemetry telemetry, Sessions.SessionMonitor sessions, Mobile.MobileHubServer mobile, RemotePc.RemotePcService remotePc, Clipboard.ClipboardService clipboard, Scheduling.ScheduleService schedules, Action openQuickClipboard, bool verify, Action<Action> post) : Component
{
    static readonly string AppVersion = typeof(Shell).Assembly.GetName().Version!.ToString(3);
    readonly Preview model = new();
    static readonly string[] Labels = ["概览", "AI 会话", "声音桥接", "设备管理", "通知中心", "系统监控", "扩展中心", "设置", "AI 助手", "跨端互传", "剪切板", "定时任务", "远程电脑"];
    static readonly string[] Icons = ["House", "MessageSquareMore", "AudioLines", "Monitor", "Bell", "Activity", "Blocks", "Settings", "Assistant", "Smartphone", "Clipboard", "Clock", "RemotePc"];
    static readonly string Css = Assets.Read("Cloud.css");
    protected override string? GlobalStyleSheet => Css;
    bool DarkMode => voice.Theme == "dark" || (voice.Theme == "system" && UiSupport.SystemUsesDarkTheme());
    string ThemeInk => DarkMode ? "#f3f3f5" : Ink;
    string ThemeBlue => DarkMode ? "#60a5fa" : Blue;
    string FieldStyle(string extra) => $"border:1px solid {(DarkMode ? "#303038" : "#c9daf7")};background:{(DarkMode ? "#101013" : "#ffffff")};color:{(DarkMode ? "#f3f3f5" : "#102543")};{extra}";
    Div BuildScrollablePromptBox(
        string key,
        string? value,
        string placeholder,
        Action<string> onChanged,
        ScrollController scrollController,
        bool compact = false)
    {
        scrollController.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        scrollController.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 165)
            : AwAUI.Color.FromRgba(124, 156, 204, 175);
        scrollController.OverscrollBehaviorY = OverscrollBehavior.Contain;

        int minHeight = compact ? 84 : 220;
        string raw = value ?? "";
        string normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        // Keep the invisible mirror one line taller than the wrapped text so TextArea's
        // ContentHeight always covers the full layout height and InputElement.ScrollY stays 0.
        string mirrorText = normalized.Length == 0 ? " " : normalized + "\n ";

        var mirror = new Div
        {
            Class = "schedPromptMirror",
            Style = $"min-height:{minHeight}px",
            Children = { new TextNode(mirrorText) }
        };

        var editor = new AwAUI.UI.TextArea
        {
            Key = key,
            Value = raw,
            Placeholder = placeholder,
            OnInput = e => onChanged(e.Value),
            OnKeyDown = e =>
            {
                if (!e.HasPrimaryModifier || e.PhysicalKey is not (PhysicalKey.Home or PhysicalKey.End) ||
                    e.Target is not InputElement input) return;
                int pos = e.PhysicalKey == PhysicalKey.Home ? 0 : input.Value.Length;
                input.SetSelectionRange((e.Modifiers & KeyModifiers.Shift) != 0 ? input.SelectionAnchor : pos, pos);
                scrollController.JumpTo(0, e.PhysicalKey == PhysicalKey.Home ? 0 : Math.Max(0, scrollController.MaxOffset.Y));
                e.PreventDefault();
            },
            Class = "schedPromptInput",
            Style = $"color:{(DarkMode ? "#f3f3f5" : "#102543")}"
        };

        var surface = new Div
        {
            Class = "schedPromptSurface",
            Style = $"min-height:{minHeight}px",
            Children = { mirror, editor }
        };

        return Box(compact ? "schedPromptBox compact" : "schedPromptBox",
            new AwAUI.Controls.ScrollViewer
            {
                Key = key + "-scroll",
                VerticalScroll = true,
                HorizontalScroll = false,
                ScrollController = scrollController,
                Style = "width:100%;height:100%;overscroll-behavior-y:contain",
                Content = surface
            });
    }
    Div ModalCloseButton(Action onClose) =>
        Click("center modalCloseBtn", onClose, Art("X", 15, DarkMode ? "#c4c4cc" : "#165fea"));
    int page;
    InputManager? boundInput;

    // Unified global top-center floating Toast (info / warn / error)
    string appToastText = "";
    ToastLevel appToastLevel = ToastLevel.Info;
    long appToastUntil;
    long appToastSeq;
    Timer? appToastTimer;

    internal void ShowToast(string text, ToastLevel level = ToastLevel.Info)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string trimmed = text.Trim();
        int durationMs = level switch
        {
            ToastLevel.Error => 4200,
            ToastLevel.Warn => 3400,
            _ => 2600
        };
        long seq = ++appToastSeq;
        appToastText = trimmed;
        appToastLevel = level;
        appToastUntil = Environment.TickCount64 + durationMs;
        appToastTimer?.Dispose();
        appToastTimer = null;
        if (!verify)
        {
            appToastTimer = new Timer(_ => post(() =>
            {
                if (appToastSeq == seq)
                {
                    appToastText = "";
                    Invalidate();
                }
            }), null, durationMs + 60, Timeout.Infinite);
        }
        Invalidate();
    }

    void DismissToast()
    {
        if (string.IsNullOrEmpty(appToastText)) return;
        appToastSeq++;
        appToastText = "";
        appToastTimer?.Dispose();
        appToastTimer = null;
        Invalidate();
    }

    static readonly Dictionary<string, SvgDocument> ToastIconCache = [];

    static Svg ToastLevelIcon(ToastLevel level, bool dark)
    {
        string color = level switch
        {
            ToastLevel.Error => dark ? "#f87171" : "#dc2626",
            ToastLevel.Warn => dark ? "#fbbf24" : "#d97706",
            _ => dark ? "#60a5fa" : "#125cec"
        };
        string key = $"{level}|{color}";
        if (!ToastIconCache.TryGetValue(key, out var doc))
        {
            string body = level switch
            {
                ToastLevel.Error => "<circle cx='12' cy='12' r='9'/><path d='m15 9-6 6'/><path d='m9 9 6 6'/>",
                ToastLevel.Warn => "<path d='M10.29 3.86 1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0Z'/><path d='M12 9v4'/><path d='M12 17h.01'/>",
                _ => "<circle cx='12' cy='12' r='9'/><path d='M12 16v-4'/><path d='M12 8h.01'/>"
            };
            doc = SvgDocument.Parse(
                $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='{color}' stroke-width='2.1' stroke-linecap='round' stroke-linejoin='round'>{body}</svg>");
            ToastIconCache[key] = doc;
        }
        return new Svg(doc) { Style = "width:15px;height:15px;flex-shrink:0" };
    }

    internal static Div BuildToastOverlay(string text, ToastLevel level, bool dark, Action onDismiss, bool compact = false)
    {
        string levelCss = level switch
        {
            ToastLevel.Error => "error",
            ToastLevel.Warn => "warn",
            _ => "info"
        };
        var pill = Click(
            $"row appToast {levelCss}" + (compact ? " compact" : ""),
            onDismiss,
            Box("center appToastIcon", ToastLevelIcon(level, dark)),
            T(text, "appToastText"),
            Box("center appToastClose", T("×")));
        return Box("row appToastHost" + (compact ? " compact" : ""), pill);
    }

    Div? GlobalToastOverlay()
    {
        if (string.IsNullOrEmpty(appToastText) || Environment.TickCount64 >= appToastUntil) return null;
        return BuildToastOverlay(appToastText, appToastLevel, DarkMode, DismissToast);
    }
    void EnsureInputHook()
    {
        var input = window.Host?.Root.Input;
        if (input == null || ReferenceEquals(boundInput, input)) return;
        if (boundInput != null) boundInput.PreviewKeyDown -= Keys;
        boundInput = input;
        boundInput.PreviewKeyDown += Keys;
    }
    void OnWindowOpened(Window _) => EnsureInputHook();
    internal void Go(int target)
    {
        if (target == 12) { deviceCategory = DevCatRemote; target = 3; }
        if (target != 3) ClearSecrets();
        if (target == 3) { syncSummary = null; warning = ""; }
        if (target == 8) LoadAssistant();
        else StopAssistant();
        contact = null;
        paused = false;
        page = target;
        showTransferHistory = false;
        if (target != 9) { pendingRightClickPaths = null; ClearPasteModal(); ResetTransferSelectionState(); }
        if (target == 9) ResetTransferScroll();
        CloseClipboardModals();
        if (target == 10) ResetClipboardScroll();
        CloseScheduleModals();
        CloseSessionActivityModal();
        CloseRemotePcModals();
        if (target == 11) ResetScheduleScroll();
        if (target == 3 && deviceCategory == DevCatRemote) _ = remotePc.RefreshDiscoveryAsync();
        sessionListScroll.JumpTo(0, 0);
        model.Cancel();
        Invalidate();
    }
    internal void NavigateFromNotification(string? payload)
    {
        string raw = (payload ?? "").Trim();
        if (raw.StartsWith("schedule:", StringComparison.OrdinalIgnoreCase))
        {
            string runId = raw["schedule:".Length..].Trim();
            if (runId.Length > 0) { OpenScheduleRun(runId); return; }
            Go(11);
            return;
        }
        string route = raw.ToLowerInvariant();
        switch (route)
        {
            case "schedule":
                Go(11);
                break;
            case "remote":
            case "device:remote":
                GoDeviceCategory(DevCatRemote);
                break;
            case "transfer":
                transferFilter = 0;
                transferQuery = "";
                transferDeviceFilter = "";
                ExitTransferSelectMode();
                Go(9);
                break;
            case "clipboard":
                clipFilter = 0;
                clipQuery = "";
                Go(10);
                break;
            case "device":
            case "device:esp32":
                GoDeviceCategory(DevCatEsp32);
                break;
            case "device:phone":
            case "device:access":
                GoDeviceCategory(DevCatAccess);
                break;
            case "device:cloud":
                GoDeviceCategory(DevCatCloud);
                break;
            case "bridge":
                Go(2);
                break;
            case "ai":
                filter = -1;
                sessionQuery = "";
                onlyActiveSessions = false;
                Go(1);
                break;
            case "monitor":
                Go(5);
                break;
            case "assistant":
                Go(8);
                break;
            case "settings":
                Go(7);
                break;
            case "overview":
                Go(0);
                break;
            default:
                Go(1);
                break;
        }
    }
    void Change(Action action) { action(); Invalidate(); }
    protected override void OnMount()
    {
        sessions.Changed += SessionsChanged;
        telemetry.Changed += TelemetryChanged;
        voice.Changed += RefreshBridge;
        mobile.Changed += RefreshBridge;
        remotePc.Changed += RefreshBridge;
        remotePc.Notified += OnRemotePcNotified;
        clipboard.Changed += RefreshBridge;
        schedules.Changed += OnSchedulesChanged;
        transferScroll.Scrolled += OnTransferScrolled;
        clipboardScroll.Scrolled += OnClipboardScrolled;
        window.Deactivated += CancelInput;
        window.StateChanged += WindowChanged;
        window.Opened += OnWindowOpened;
        EnsureInputHook();
    }
    void DeferDisposeBitmap(AwAUI.Graphics.Bitmap? bmp)
    {
        if (bmp == null) return;
        if (verify)
        {
            try { bmp.Dispose(); } catch { }
            return;
        }
        post(() => { try { bmp.Dispose(); } catch { } });
    }

    protected override void OnUnmount()
    {
        StopAssistant();
        StopScheduleLivePolling();
        animation?.Dispose();
        appToastTimer?.Dispose();
        clipZoom.Dispose();
        preview.Dispose();
        ClearPasteModal(immediate: true);
        DisposeTransferThumbs();
        DisposeClipboardThumbs();
        DisposeSessionAttachThumbs();
        if (boundInput != null)
        {
            boundInput.PreviewKeyDown -= Keys;
            boundInput = null;
        }
        sessions.Changed -= SessionsChanged;
        telemetry.Changed -= TelemetryChanged;
        voice.Changed -= RefreshBridge;
        mobile.Changed -= RefreshBridge;
        remotePc.Changed -= RefreshBridge;
        remotePc.Notified -= OnRemotePcNotified;
        clipboard.Changed -= RefreshBridge;
        schedules.Changed -= OnSchedulesChanged;
        transferScroll.Scrolled -= OnTransferScrolled;
        clipboardScroll.Scrolled -= OnClipboardScrolled;
        window.Deactivated -= CancelInput;
        window.StateChanged -= WindowChanged;
        window.Opened -= OnWindowOpened;
    }
    bool uiDirty;
    bool CanRenderUi => IsMounted && window.IsVisible && window.WindowState != WindowState.Minimized;

    void InvalidateIfVisible()
    {
        if (CanRenderUi)
        {
            uiDirty = false;
            Invalidate();
        }
        else
        {
            uiDirty = true;
        }
    }

    internal void NotifyWindowShown()
    {
        if (IsMounted && (uiDirty || page is 0 or 3 or 5))
        {
            uiDirty = false;
            Invalidate();
        }
    }

    void SessionsChanged()
    {
        if (sessionActivityKey is { } openKey && CanRenderUi) RefreshSessionActivityAsync(openKey, silent: true);
        InvalidateIfVisible();
    }
    void RefreshBridge()
    {
        if (voice.Talking) model.Cancel();
        InvalidateIfVisible();
    }
    void WindowChanged(Window _)
    {
        if (CanRenderUi)
        {
            uiDirty = false;
            Invalidate();
        }
    }
    void CancelInput(Window _)
    {
        if (contact?.Draft != null) Invalidate();
        contact = null;
        if (model.Capturing) Change(model.Cancel);
        if (clipCapturingHotkey) Change(() => clipCapturingHotkey = false);
        if (capturingVoice) Change(() => EndTrial(false));
    }
    protected override Node Build()
    {
        EnsureInputHook();
        if (!paused) { history = telemetry.History; current = history.LastOrDefault() ?? new(); }
        string footerSummary = mobile.RelayConnected
            ? $"ESP32 {voice.DisplayCount} · 手机 {mobile.ConnectedCount} · CloudHub 在线"
            : $"ESP32 {voice.DisplayCount} · 手机 {mobile.ConnectedCount}";
        var root = Box("app" + (DarkMode ? " dark" : ""), Caption(), Box("row workspace grow", Nav(),
            Box("col content grow", page switch { 0 => Overview(), 2 => Bridge(), 9 => TransferHubView(standalone: true), 10 => ClipboardView(), 11 => ScheduleView(), _ => Detail() })),
            Box("row footer", Status("声音桥接 · " + voice.Status, voice.Listening ? Mint : "#98a7b9"),
                Box("separator"), T(voice.Listening ? $"{voice.Address}:{voice.Port}" : "TCP    " + voice.Port, "selectable"), Box("separator"), T(footerSummary), Space(), page == 0 ? Box("row monitorTitle", QuickStats(), Click("row link", telemetry.Refresh, Art("RefreshCw", 16, ThemeBlue))) : T("DeskHub   " + AppVersion, "dim")));
        if (TransferContextMenuOverlay() is { } ctxMenu) root.Children.Add(ctxMenu);
        if (TransferDeleteConfirmOverlay() is { } delModal) root.Children.Add(delModal);
        if (ClipboardSettingsOverlay() is { } clipSettingsModal) root.Children.Add(clipSettingsModal);
        if (ClipboardPreviewOverlay() is { } clipPreviewModal) root.Children.Add(clipPreviewModal);
        if (ClipboardClearConfirmOverlay() is { } clipClearModal) root.Children.Add(clipClearModal);
        if (ScheduleDrawerOverlay() is { } schedDrawer) root.Children.Add(schedDrawer);
        if (ScheduleIconPickerOverlay() is { } schedIconPicker) root.Children.Add(schedIconPicker);
        if (ScheduleRunDetailOverlay() is { } schedDetail) root.Children.Add(schedDetail);
        if (ScheduleConfirmOverlay() is { } schedConfirm) root.Children.Add(schedConfirm);
        if (SessionActivityOverlay() is { } sessAct) root.Children.Add(sessAct);
        if (LaunchSessionOverlay() is { } launchSess) root.Children.Add(launchSess);
        if (RemotePcPairOverlay() is { } rpcPair) root.Children.Add(rpcPair);
        if (RemotePcDeleteConfirmOverlay() is { } rpcDel) root.Children.Add(rpcDel);
        if (GlobalToastOverlay() is { } globalToast) root.Children.Add(globalToast);

        return root;
    }
    Div Caption()
    {
        var drag = Box("row drag grow", Mark(), T("DeskHub", "brand"));
        drag.OnPointerDown = e => { if (e.Button == PointerButtons.Left) window.BeginDragMove(); };
        drag.OnDoubleTap = _ => window.ToggleMaximize();
        return Box("row caption", drag, Click("center win", () => window.Minimize(), Art("Minus", 17, ThemeInk)),
            Click("center win", () => window.ToggleMaximize(), Art(window.IsMaximized ? "Minimize2" : "Square", 14, ThemeInk)),
            Click("center win close", () => window.Close(), Art("X", 19, ThemeInk)));
    }
    Div Nav()
    {
        bool hasRunning = sessions.Rows.Any(s => s.State == Sessions.Session.Running);
        bool hasWaiting = sessions.Rows.Any(s => s.State == Sessions.Session.Waiting);
        var panel = ActivePanel;
        Node? Badge(int i) => i switch
        {
            1 when hasRunning || hasWaiting => Box("row navDots",
                hasRunning ? Dot(Mint) : Box(""),
                hasWaiting ? Dot("#f7950a") : Box("")),
            3 when remotePc.ActiveSessionCount > 0 => Box("center navBat", T($"{remotePc.ActiveSessionCount}路远控")),
            3 when panel is { HasBattery: true } => Box("center navBat" + (!panel.BatteryCharging && panel.BatteryPercent <= 10 ? " critical" : !panel.BatteryCharging && panel.BatteryPercent <= 20 ? " low" : ""),
                T((panel.BatteryCharging ? "⚡" : "") + panel.BatteryPercent + "%")),
            3 when voice.DisplayCount > 0 => Dot(Mint),
            11 when schedules.StorageError != null => Dot("#ef4444"),
            11 when schedules.RunningCount > 0 => Dot(Mint),
            9 when mobile.ConnectedCount > 0 => Box("center navBat", T($"{mobile.ConnectedCount}台在线")),
            _ => null
        };
        Div Item(int i)
        {
            var badge = Badge(i);
            return Click("row navItem" + (page == i ? " selected" : ""), () => Go(i),
                badge == null
                    ? [Art(Icons[i], 22, page == i ? ThemeBlue : ThemeInk), T(Labels[i])]
                    : [Art(Icons[i], 22, page == i ? ThemeBlue : ThemeInk), T(Labels[i]), Space(), badge]);
        }
        return Box("col sidebar", Item(0), Item(1), Item(8), Item(2), Item(3), Item(11), Item(5), Item(9), Item(10), Space(), Box("divider"), Item(7));
    }
    internal void LayoutChanged() => Invalidate();
    double ContentWidth => window.ClientSize.Width / (window.Host?.ContentScale ?? 1);
    double ContentHeight => window.ClientSize.Height / (window.Host?.ContentScale ?? 1);
    Div Metrics() => Box("row metrics", [.. Preview.MetricOrder.Select(Metric)]);
    Div Metric(int i)
    {
        string icon = i switch { 0 => "Cpu", 1 => "Gpu", _ => "MemoryStick" };
        return Click("row card metric grow" + (page == 5 && selected == i ? " picked" : ""), () => SelectMetric(i),
            Box("center tile tile" + i, Art(icon, 32, Preview.Colors[i])),
            Box("col numbers", T(Preview.Metrics[i], "bold"), T(Pct(current.Value(i)), "percent")),
            Box("grow chart", Trace(history.TakeLast(30).ToArray(), i, Preview.Colors[i], 100, "width:100%;height:54px", dark: DarkMode)));
    }
    readonly PanelImage preview = new(verify);
    const byte DemoPercent = 73;
    // Only simulate a disconnected preview. Older connected displays may never send a battery frame.
    bool DemoPower => voice.DisplayCount == 0 && voice.Panels.Length == 0;
    byte PreviewBattery(PanelLink? panel) => panel?.Battery ?? (DemoPower ? (byte)(128 | DemoPercent) : (byte)255);

    Div Watch()
    {
        preview.Weather.SetLocation(voice.WeatherProvince, voice.WeatherCity, voice.WeatherCounty);
        var notice = ShowingNotice;
        var panel = ActivePanel;
        if (panel != null && chosenDevice != panel.Id) SelectDevice(panel);
        if (panel == null && chosenDevice != 0)
        {
            ClearSecrets();
            preview.ResetMenu();
            if (voice.Panels.Length == 0) SelectDevice(null);
        }
        preview.Render(notice ? -1 : model.DeviceMetric, notice ? sessions.LastNotice! : sessions.Screen, history, voice.DisplayCount > 0,
            contact?.Draft ?? panel?.Settings ?? demo, panel?.ClockReady ?? true, voice.SyncSessionTitles, PreviewBattery(panel), panel?.Theme ?? demoTheme);
        var size = page == 3 ? 222 : (int)Math.Clamp(Math.Min(
            ContentWidth * .31 - 108, ContentHeight - 460), 224, 392);
        var dial = Box("center dial", new DrawingSurface
        {
            Ref = dialSurface,
            Style = $"width:{size}px;height:{size}px",
            Draw = ctx =>
            {
                float scale = ctx.Scale > 0f ? ctx.Scale : 1f;
                var box = ctx.ContentBox;
                int dstW = Math.Max(1, (int)MathF.Round(box.Width * scale));
                int dstH = Math.Max(1, (int)MathF.Round(box.Height * scale));
                int targetPx = Math.Clamp(Math.Min(dstW, dstH), 64, 480);
                var bmp = preview.Frame(targetPx);
                if (bmp.Width == dstW && bmp.Height == dstH)
                {
                    float snapX = MathF.Round(box.Left * scale) / scale;
                    float snapY = MathF.Round(box.Top * scale) / scale;
                    ctx.DrawingContext.DrawImage(bmp, new AwAUI.Rect(snapX, snapY, dstW / scale, dstH / scale),
                        AwAUI.Graphics.ImageSampling.Nearest, 1f);
                }
                else
                {
                    ctx.DrawingContext.DrawImage(bmp, box, AwAUI.Graphics.ImageSampling.Linear, 1f);
                }
                if (!verify && Visible is Preview.Listening or Preview.Dictating && animation == null)
                    animation = HostWindow?.Host?.Root.Clock?.Schedule(TimeSpan.FromMilliseconds(50), Animate);
            }
        });
        WatchInput(dial, panel?.Id ?? 0);
        int corner = preview.Theme == 3 ? size / 2 : (int)Math.Round(size * 69.0 / 480.0);
        dial.Style = $"width:{size+8}px;height:{size+8}px;border-radius:{corner+4}px";
        return dial;
    }
    Div BatteryCard(PanelLink panel)
    {
        int pct = panel.BatteryPercent;
        string level = !panel.BatteryCharging && pct <= 10 ? " critical" : !panel.BatteryCharging && pct <= 20 ? " low" : "";
        var fill = Box("batFill" + level);
        fill.Style = $"width:{pct}%";
        return Box("col batCard",
            Box("row", T(panel.BatteryCharging ? $"⚡ 充电中 · {pct}%" : $"设备电量 · {pct}%", "bold small"), Space(), T(panel.Address, "note dim")),
            Box("batBar", fill));
    }
    Div Device()
    {
        var panel = ActivePanel;
        return Box("card col pad device",
            Box("col center grow watchGroup", Watch(), panel is { HasBattery: true } ? BatteryCard(panel) : T(DisplayStatus, "deviceLabel")),
            Click("center button light manage", () => GoDeviceCategory(DevCatEsp32), T("管理设备")));
    }
    Div Overview() => Box("col grow gap", Metrics(), Box("row grow stretch gap",
        Box("col gap grow", Tasks(), Click("row card pad audioStrip", () => Go(2),
            Box("center tile tile0", Art("Mic", 31, ThemeBlue)), Box("col route", T("声音桥接", "h2"),
                Box("row small", T(voice.Source), Art("ArrowRight", 18, ThemeInk), T(voice.Output))),
            Box("grow stripWave", voice.Talking ? new Meter(voice) : Wave(false, mini: true, dark: DarkMode)),
            Click("center button light", () => Change(() => { model.Cancel(); voice.ChangeKey(voice.Shortcut, !voice.UseKeys); }), T(voice.KeyText)))),
        Device()));
}
