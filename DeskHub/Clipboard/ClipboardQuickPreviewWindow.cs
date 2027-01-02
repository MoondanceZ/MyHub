using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using DeskHub.Mobile;
using static DeskHub.Visuals;

namespace DeskHub.Clipboard;

// Independent topmost image preview lightbox spawned from ClipboardQuickWindow
// so previewing images never hides the quick-picker or pops up the main window.
internal sealed class ClipboardQuickPreviewWindow : IDisposable
{
    const float DefaultWidth = 860f;
    const float DefaultHeight = 640f;
    const float MinWidth = 580f;
    const float MinHeight = 460f;

    readonly PlatformBackend platform;
    readonly Bitmap appIcon;
    readonly BridgeHost voice;
    readonly MobileHubServer mobile;
    readonly ClipboardService clipboard;
    readonly Action<bool> onClosed;
    readonly Action<ClipboardEntry> onCopyImage;
    readonly Action<Action> post;

    Window? popup;
    ClipboardQuickPreviewView? view;
    float popupWidth = DefaultWidth;
    float popupHeight = DefaultHeight;
    bool disposing;

    internal ClipboardQuickPreviewWindow(
        PlatformBackend platform,
        Bitmap appIcon,
        BridgeHost voice,
        MobileHubServer mobile,
        ClipboardService clipboard,
        Action<bool> onClosed,
        Action<ClipboardEntry> onCopyImage,
        Action<Action> post)
    {
        this.platform = platform;
        this.appIcon = appIcon;
        this.voice = voice;
        this.mobile = mobile;
        this.clipboard = clipboard;
        this.onClosed = onClosed;
        this.onCopyImage = onCopyImage;
        this.post = post;
    }

    internal bool IsVisible => popup is { IsClosed: false, IsVisible: true };

    internal IntPtr Handle => popup?.TryGetPlatformHandle() is { IsValid: true } h ? h.Handle : IntPtr.Zero;

    internal void ShowEntry(ClipboardEntry entry, Screen? preferredScreen)
    {
        if (disposing || !entry.IsImage) return;
        EnsureWindow(preferredScreen);
        if (popup == null || view == null) return;

        bool wasVisible = popup.IsVisible;
        view.LoadEntry(entry);

        if (!wasVisible)
        {
            PositionCentered(popup, preferredScreen);
            popup.Show();
        }
        if (popup.WindowState == WindowState.Minimized) popup.WindowState = WindowState.Normal;
        popup.BringToFront();
        popup.Activate();
        if (popup.TryGetPlatformHandle() is { IsValid: true } handle)
            UiSupport.EnsureForeground(handle.Handle);
    }

    internal void Hide(bool returnFocusToQuick = false)
    {
        if (popup == null || popup.IsClosed || !popup.IsVisible) return;
        view?.ClearLoadedBitmap();
        popup.Hide();
        if (!disposing) onClosed(returnFocusToQuick);
    }

    void EnsureWindow(Screen? preferredScreen)
    {
        if (popup != null && !popup.IsClosed) return;

        var screen = preferredScreen ?? platform.Screens?.Primary;
        ResolveSize(screen, out popupWidth, out popupHeight);

        popup = new Window(new WindowOptions
        {
            Title = "DeskHub 图片预览",
            Size = new Size(popupWidth, popupHeight),
            Resizable = false,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = true,
            StartupLocation = WindowStartupLocation.Manual,
            Icon = appIcon,
            Decorations = WindowDecorations.None
        });

        view = new ClipboardQuickPreviewView(
            popup,
            voice,
            mobile,
            clipboard,
            popupWidth,
            popupHeight,
            onRequestClose: () => Hide(returnFocusToQuick: true),
            onCopyAndClose: entry =>
            {
                view?.ClearLoadedBitmap();
                if (popup != null && !popup.IsClosed && popup.IsVisible)
                    popup.Hide();
                onCopyImage(entry);
            },
            post: post);

        popup.Content = view;
        popup.ClosingRequested += e =>
        {
            if (!disposing && e.Reason != WindowCloseReason.ApplicationShutdown)
            {
                e.Cancel = true;
                Hide(returnFocusToQuick: true);
            }
        };
    }

    static void ResolveSize(Screen? screen, out float width, out float height)
    {
        if (screen == null || screen.WorkingArea.Width <= 0 || screen.WorkingArea.Height <= 0)
        {
            width = DefaultWidth;
            height = DefaultHeight;
            return;
        }
        width = (float)Math.Clamp(screen.WorkingArea.Width - 64, MinWidth, DefaultWidth);
        height = (float)Math.Clamp(screen.WorkingArea.Height - 64, MinHeight, DefaultHeight);
    }

    void PositionCentered(Window win, Screen? preferredScreen)
    {
        try
        {
            var screen = preferredScreen ?? platform.Screens?.Primary;
            if (screen == null) return;
            var work = screen.WorkingArea;
            double x = work.X + Math.Max(0, (work.Width - popupWidth) * 0.5);
            double y = work.Y + Math.Max(0, (work.Height - popupHeight) * 0.5);
            win.Position = new Point((float)x, (float)y);
            win.EnsureOnScreen(screen);
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposing) return;
        disposing = true;
        try
        {
            view?.DisposeResources();
            if (popup != null && !popup.IsClosed) popup.Close();
        }
        catch { }
        popup = null;
        view = null;
    }
}

internal sealed class ClipboardQuickPreviewView(
    Window owner,
    BridgeHost voice,
    MobileHubServer mobile,
    ClipboardService clipboard,
    float windowWidth,
    float windowHeight,
    Action onRequestClose,
    Action<ClipboardEntry> onCopyAndClose,
    Action<Action> post) : Component
{
    static readonly string Css = Assets.Read("Cloud.css");
    protected override string? GlobalStyleSheet => Css;

    readonly ClipboardImageZoomState zoom = new();
    ClipboardEntry? currentEntry;
    string currentFullPath = "";
    int currentWidth;
    int currentHeight;
    bool loading;
    long loadSeq;
    string feedbackText = "";
    ToastLevel feedbackLevel = ToastLevel.Info;
    long feedbackSeq;
    Timer? feedbackTimer;
    InputManager? boundInput;

    bool DarkMode => voice.Theme == "dark" || (voice.Theme == "system" && UiSupport.SystemUsesDarkTheme());

    void EnsureInputHook()
    {
        var input = owner.Host?.Root.Input;
        if (input == null || ReferenceEquals(boundInput, input)) return;
        if (boundInput != null) boundInput.PreviewKeyDown -= OnKeyDown;
        boundInput = input;
        boundInput.PreviewKeyDown += OnKeyDown;
    }

    void OnOwnerOpened(Window _) => EnsureInputHook();

    protected override void OnMount()
    {
        voice.Changed += OnThemeChanged;
        owner.Opened += OnOwnerOpened;
        EnsureInputHook();
    }

    protected override void OnUnmount()
    {
        DisposeResources();
        if (boundInput != null)
        {
            boundInput.PreviewKeyDown -= OnKeyDown;
            boundInput = null;
        }
        owner.Opened -= OnOwnerOpened;
        voice.Changed -= OnThemeChanged;
    }

    internal void DisposeResources()
    {
        feedbackTimer?.Dispose();
        feedbackTimer = null;
        zoom.Dispose();
    }

    void OnThemeChanged() => Invalidate();

    internal void ClearLoadedBitmap()
    {
        loadSeq++;
        loading = false;
        zoom.SetBitmap(null);
        DismissFeedback();
    }

    internal void LoadEntry(ClipboardEntry entry)
    {
        long seq = ++loadSeq;
        currentEntry = entry;
        currentFullPath = clipboard.ResolveEntryImagePath(entry) ?? "";
        currentWidth = entry.ImageWidth;
        currentHeight = entry.ImageHeight;
        zoom.SetBitmap(null);
        DismissFeedback();

        if (!string.IsNullOrWhiteSpace(currentFullPath) && File.Exists(currentFullPath))
        {
            loading = true;
            string path = currentFullPath;
            _ = Task.Run(() =>
            {
                var bmp = ClipboardImageZoomState.LoadHighResBitmap(path);
                post(() =>
                {
                    if (loadSeq != seq)
                    {
                        bmp?.Dispose();
                        return;
                    }
                    loading = false;
                    if (bmp != null && (currentWidth <= 0 || currentHeight <= 0))
                    {
                        currentWidth = bmp.Width;
                        currentHeight = bmp.Height;
                    }
                    zoom.SetBitmap(bmp);
                    Invalidate();
                });
            });
        }
        else
        {
            loading = false;
        }
        Invalidate();
    }

    void SetFeedback(string msg, ToastLevel level = ToastLevel.Info)
    {
        if (string.IsNullOrWhiteSpace(msg)) return;
        int durationMs = level switch
        {
            ToastLevel.Error => 3600,
            ToastLevel.Warn => 2800,
            _ => 2200
        };
        long seq = ++feedbackSeq;
        feedbackText = msg.Trim();
        feedbackLevel = level;
        feedbackTimer?.Dispose();
        feedbackTimer = new Timer(_ => post(() =>
        {
            if (feedbackSeq == seq)
            {
                feedbackText = "";
                Invalidate();
            }
        }), null, durationMs + 60, Timeout.Infinite);
        Invalidate();
    }

    void DismissFeedback()
    {
        if (string.IsNullOrEmpty(feedbackText)) return;
        feedbackSeq++;
        feedbackText = "";
        feedbackTimer?.Dispose();
        feedbackTimer = null;
        Invalidate();
    }

    void OnKeyDown(KeyEvent e)
    {
        if (e.Key == "Escape" || e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            onRequestClose();
            return;
        }
        if (e.Key is "+" or "=" || e.PhysicalKey is PhysicalKey.Equal or PhysicalKey.NumpadAdd)
        {
            e.PreventDefault();
            e.StopPropagation();
            zoom.ZoomIn();
            Invalidate();
            return;
        }
        if (e.Key == "-" || e.PhysicalKey is PhysicalKey.Minus or PhysicalKey.NumpadSubtract)
        {
            e.PreventDefault();
            e.StopPropagation();
            zoom.ZoomOut();
            Invalidate();
            return;
        }
        if (e.Key == "0" || e.PhysicalKey is PhysicalKey.Digit0 or PhysicalKey.Numpad0)
        {
            e.PreventDefault();
            e.StopPropagation();
            zoom.ResetZoom();
            Invalidate();
        }
    }

    void OpenInExplorer()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(currentFullPath) && File.Exists(currentFullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{currentFullPath}\"") { UseShellExecute = true });
                return;
            }
            Directory.CreateDirectory(clipboard.StorageDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", clipboard.StorageDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    void SendToPhone()
    {
        var online = mobile.OnlineDevices;
        if (online.Length == 0)
        {
            SetFeedback("暂无在线手机", ToastLevel.Warn);
            return;
        }
        if (string.IsNullOrWhiteSpace(currentFullPath) || !File.Exists(currentFullPath))
        {
            SetFeedback("图片文件不存在", ToastLevel.Error);
            return;
        }
        mobile.OfferPcFiles([currentFullPath], "photo");
        SetFeedback("图片已发手机");
    }

    static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }

    static string FormatTime(long unixMs)
    {
        if (unixMs <= 0) return "";
        var local = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
        return local.Date == DateTime.Today ? $"今天 {local:HH:mm}" : local.ToString("MM-dd HH:mm");
    }

    protected override Node Build()
    {
        EnsureInputHook();
        var entry = currentEntry;
        int dispW = currentWidth > 0 ? currentWidth : (zoom.Bitmap?.Width ?? 0);
        int dispH = currentHeight > 0 ? currentHeight : (zoom.Bitmap?.Height ?? 0);

        List<string> subParts = [];
        if (dispW > 0 && dispH > 0) subParts.Add($"{dispW} × {dispH}");
        if (entry is { SizeBytes: > 0 }) subParts.Add(FormatBytes(entry.SizeBytes));
        if (entry is { LastSeenAt: > 0 }) subParts.Add(FormatTime(entry.LastSeenAt));
        subParts.Add("Alt + 滚轮缩放 · 拖拽平移 · 双击复位");
        string sub = string.Join(" · ", subParts);

        double stageW = Math.Max(420, windowWidth - 40);
        double stageH = Math.Max(260, windowHeight - 144);
        Node imgBody = zoom.Bitmap != null
            ? zoom.BuildCanvas(Invalidate, stageW, stageH, "col grow clipZoomCanvas")
            : Box("center grow", T(loading ? "正在加载高清图片…" : "图片文件不存在或无法解码", "dim"));

        var dragTitle = Box("col grow clipLightboxTitleCol",
            Box("row clipLightboxTitleRow",
                Box("center clipLightboxBadge", T("图片预览")),
                T(entry?.Preview ?? "图片", "clipLightboxTitle")),
            T(sub, "clipLightboxSub dim"));
        dragTitle.OnPointerDown = e => { if (e.Button == PointerButtons.Left) owner.BeginDragMove(); };

        var header = Box("row split clipLightboxHeader",
            dragTitle,
            Click("center modalCloseBtn", onRequestClose, Art("X", 15, DarkMode ? "#c4c4cc" : "#165fea")));

        var zoomControls = Box("row clipZoomBar",
            Click("center clipBtn clipZoomBtn", () => { zoom.ZoomOut(); Invalidate(); }, T("−")),
            Box("center clipZoomPct", T(zoom.PercentText)),
            Click("center clipBtn clipZoomBtn", () => { zoom.ZoomIn(); Invalidate(); }, T("+")),
            Click("center clipBtn", () => { zoom.ResetZoom(); Invalidate(); }, T("复位")));

        var footer = Box("row clipSettingsFoot",
            Click("center clipBtn", OpenInExplorer, T("在文件夹中显示")),
            zoomControls,
            Space(),
            Click("center clipBtn", SendToPhone, T("发手机")),
            Click("center sendPill", () =>
            {
                if (entry != null) onCopyAndClose(entry);
            }, T("复制图片")));

        var root = Box("app quickApp quickPreviewApp" + (DarkMode ? " dark" : ""),
            header,
            Box("col quickPreviewStage", imgBody),
            footer);

        if (!string.IsNullOrEmpty(feedbackText))
            root.Children.Add(Shell.BuildToastOverlay(feedbackText, feedbackLevel, DarkMode, DismissFeedback, compact: true));

        return root;
    }
}
