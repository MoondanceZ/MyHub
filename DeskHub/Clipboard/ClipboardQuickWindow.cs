using AwAUI;
using AwAUI.Controls;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using DeskHub.Mobile;
using static DeskHub.Visuals;

namespace DeskHub.Clipboard;

internal sealed class ClipboardQuickWindow : IDisposable
{
    const float PopupWidth = 496f;
    const float PopupHeight = 760f;
    const float MinPopupHeight = 520f;

    readonly PlatformBackend platform;
    readonly Bitmap appIcon;
    readonly BridgeHost voice;
    readonly MobileHubServer mobile;
    readonly ClipboardService clipboard;
    readonly Action openMainClipboard;
    readonly Action<Action> post;

    Window? popup;
    ClipboardQuickView? view;
    ClipboardQuickPreviewWindow? previewWindow;
    Screen? lastPopupScreen;
    float popupHeight = PopupHeight;
    IntPtr previousForegroundHwnd;
    long lastShownTick;
    bool openingPreview;
    bool disposing;

    internal ClipboardQuickWindow(
        PlatformBackend platform,
        Bitmap appIcon,
        BridgeHost voice,
        MobileHubServer mobile,
        ClipboardService clipboard,
        Action openMainClipboard,
        Action<Action> post)
    {
        this.platform = platform;
        this.appIcon = appIcon;
        this.voice = voice;
        this.mobile = mobile;
        this.clipboard = clipboard;
        this.openMainClipboard = openMainClipboard;
        this.post = post;
    }

    internal bool IsVisible => popup is { IsClosed: false, IsVisible: true };
    bool IsPreviewVisible => previewWindow?.IsVisible == true;

    internal void Toggle()
    {
        if (disposing) return;
        if (IsVisible || IsPreviewVisible)
        {
            Hide(restoreFocus: true);
            return;
        }
        ShowPopup();
    }

    internal void ShowPopup()
    {
        if (disposing) return;
        IntPtr fg = ClipboardNativeHost.CaptureForegroundWindow();
        if ((popup?.TryGetPlatformHandle() is { IsValid: true } ownHandle && fg == ownHandle.Handle) ||
            (previewWindow is { Handle: var prevHandle } && prevHandle != IntPtr.Zero && fg == prevHandle))
        {
            // Keep previously captured external window if already focused.
        }
        else if (fg != IntPtr.Zero)
        {
            previousForegroundHwnd = fg;
        }

        EnsureWindow();
        if (popup == null || view == null) return;

        PositionNearCursor(popup);
        view.ResetOnOpen();
        lastShownTick = Environment.TickCount64;

        if (!popup.IsVisible) popup.Show();
        if (popup.WindowState == WindowState.Minimized) popup.WindowState = WindowState.Normal;
        popup.BringToFront();
        popup.Activate();
        if (popup.TryGetPlatformHandle() is { IsValid: true } handle)
            UiSupport.EnsureForeground(handle.Handle);

        post(() => view?.FocusSearch());
    }

    internal void Hide(bool restoreFocus = false)
    {
        previewWindow?.Hide(returnFocusToQuick: false);
        if (popup == null || popup.IsClosed || !popup.IsVisible) return;
        popup.Hide();
        if (restoreFocus && previousForegroundHwnd != IntPtr.Zero)
        {
            IntPtr target = previousForegroundHwnd;
            previousForegroundHwnd = IntPtr.Zero;
            UiSupport.RestoreForegroundWindow(target);
        }
    }

    void OpenImagePreview(ClipboardEntry entry)
    {
        if (disposing || !entry.IsImage) return;
        previewWindow ??= new ClipboardQuickPreviewWindow(
            platform,
            appIcon,
            voice,
            mobile,
            clipboard,
            onClosed: returnFocusToQuick =>
            {
                if (!returnFocusToQuick || disposing || popup == null || popup.IsClosed || !popup.IsVisible) return;
                lastShownTick = Environment.TickCount64;
                popup.BringToFront();
                popup.Activate();
                if (popup.TryGetPlatformHandle() is { IsValid: true } handle)
                    UiSupport.EnsureForeground(handle.Handle);
            },
            onCopyImage: copiedEntry =>
            {
                if (disposing) return;
                bool ok = clipboard.CopyEntry(copiedEntry.Id);
                if (!ok)
                {
                    if (popup != null && !popup.IsClosed && popup.IsVisible)
                    {
                        lastShownTick = Environment.TickCount64;
                        popup.BringToFront();
                        popup.Activate();
                    }
                    view?.NotifyCopyResult("图片文件缺失", ToastLevel.Error);
                    return;
                }
                if (view?.IsWindowPinned == true)
                {
                    if (popup != null && !popup.IsClosed && popup.IsVisible)
                    {
                        lastShownTick = Environment.TickCount64;
                        popup.BringToFront();
                        popup.Activate();
                    }
                    view.NotifyCopyResult("图片已复制（浮窗保持打开）");
                }
                else
                {
                    Hide(restoreFocus: true);
                }
            },
            post: post);

        openingPreview = true;
        try
        {
            previewWindow.ShowEntry(entry, lastPopupScreen ?? platform.Screens?.Primary);
        }
        finally
        {
            openingPreview = false;
        }
    }

    void EnsureWindow()
    {
        if (popup != null && !popup.IsClosed) return;

        popupHeight = ResolvePopupHeight(platform.Screens?.Primary);
        popup = new Window(new WindowOptions
        {
            Title = "DeskHub 剪切板快选",
            Size = new Size(PopupWidth, popupHeight),
            Resizable = false,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = true,
            StartupLocation = WindowStartupLocation.Manual,
            Icon = appIcon,
            Decorations = WindowDecorations.None
        });

        view = new ClipboardQuickView(
            popup,
            voice,
            mobile,
            clipboard,
            onRequestHide: restore => Hide(restore),
            onOpenMain: () =>
            {
                Hide(restoreFocus: false);
                openMainClipboard();
            },
            onPreviewImage: OpenImagePreview,
            post: post);

        popup.Content = view;
        popup.ClosingRequested += e =>
        {
            if (!disposing && e.Reason != WindowCloseReason.ApplicationShutdown)
            {
                e.Cancel = true;
                Hide(restoreFocus: false);
            }
        };
        popup.Deactivated += _ =>
        {
            if (disposing || view == null || view.IsWindowPinned || openingPreview || IsPreviewVisible) return;
            long now = Environment.TickCount64;
            if (now - lastShownTick < 220) return;
            Hide(restoreFocus: false);
        };
    }

    void PositionNearCursor(Window win)
    {
        try
        {
            var screens = platform.Screens;
            if (screens == null) return;
            var (cx, cy) = ClipboardNativeHost.GetCursorPhysicalPoint();
            var screen = ResolveScreenForCursor(screens, cx, cy);
            if (screen == null) return;
            lastPopupScreen = screen;

            double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var work = screen.WorkingArea;
            // Convert physical cursor coordinates into DIPs when WorkingArea is DIP-scaled.
            double lx = cx / scale;
            double ly = cy / scale;
            if (lx < work.X - 40 || lx > work.X + work.Width + 40 || ly < work.Y - 40 || ly > work.Y + work.Height + 40)
            {
                lx = cx;
                ly = cy;
            }

            const double margin = 12;
            double minX = work.X + margin;
            double minY = work.Y + margin;
            double maxX = Math.Max(minX, work.X + work.Width - PopupWidth - margin);
            double maxY = Math.Max(minY, work.Y + work.Height - popupHeight - margin);

            double x = Math.Clamp(lx - 40, minX, maxX);
            double y = Math.Clamp(ly + 16, minY, maxY);
            win.Position = new Point((float)x, (float)y);
            win.EnsureOnScreen(screen);
        }
        catch { }
    }

    static float ResolvePopupHeight(Screen? screen)
    {
        if (screen == null || screen.WorkingArea.Height <= 0) return PopupHeight;
        return (float)Math.Clamp(screen.WorkingArea.Height - 48, MinPopupHeight, PopupHeight);
    }

    static Screen? ResolveScreenForCursor(Screens screens, int cx, int cy)
    {
        foreach (var s in screens.All)
        {
            double scale = s.Scaling > 0 ? s.Scaling : 1.0;
            double sx = s.Bounds.X * scale;
            double sy = s.Bounds.Y * scale;
            double sw = s.Bounds.Width * scale;
            double sh = s.Bounds.Height * scale;
            if (cx >= sx && cx < sx + sw && cy >= sy && cy < sy + sh)
                return s;
        }
        foreach (var s in screens.All)
        {
            if (cx >= s.Bounds.X && cx < s.Bounds.X + s.Bounds.Width &&
                cy >= s.Bounds.Y && cy < s.Bounds.Y + s.Bounds.Height)
                return s;
        }
        return screens.Primary;
    }

    public void Dispose()
    {
        if (disposing) return;
        disposing = true;
        try
        {
            previewWindow?.Dispose();
            if (popup != null && !popup.IsClosed) popup.Close();
        }
        catch { }
        previewWindow = null;
        popup = null;
        view = null;
    }
}

internal sealed class ClipboardQuickView(
    Window owner,
    BridgeHost voice,
    MobileHubServer mobile,
    ClipboardService clipboard,
    Action<bool> onRequestHide,
    Action onOpenMain,
    Action<ClipboardEntry> onPreviewImage,
    Action<Action> post) : Component
{
    const double QuickRowEstimate = 74;
    const double QuickBackTopThreshold = 140;
    const int MaxThumbCache = 36;

    sealed record QuickItemRow(int Index, ClipboardEntry Entry);

    static readonly string Css = Assets.Read("Cloud.css");
    protected override string? GlobalStyleSheet => Css;

    readonly ScrollController quickScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly Ref<Element> searchBoxHost = new();
    readonly Dictionary<string, (ImageSource? Src, Bitmap? Bmp, int W, int H)> thumbCache = [];
    readonly LinkedList<string> thumbLru = [];
    readonly HashSet<string> thumbPending = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> thumbRetryAfter = new(StringComparer.OrdinalIgnoreCase);

    string query = "";
    int filter; // 0=all, 1=text, 2=image, 3=pinned
    int selectedIndex;
    bool isWindowPinned;
    bool showBackTop;
    long cachedVersion = -1;
    int cachedFilter = -1;
    string cachedQuery = "";
    QuickItemRow[] cachedRows = [];
    string feedbackText = "";
    ToastLevel feedbackLevel = ToastLevel.Info;
    long feedbackUntil;
    long feedbackSeq;
    Timer? feedbackTimer;
    InputManager? boundInput;

    internal bool IsWindowPinned => isWindowPinned;
    internal void NotifyCopyResult(string msg, ToastLevel level = ToastLevel.Info) => SetFeedback(msg, level);

    bool DarkMode => voice.Theme == "dark" || (voice.Theme == "system" && UiSupport.SystemUsesDarkTheme());
    string FieldStyle(string extra) => $"border:1.5px solid {(DarkMode ? "#3b82f6" : "#8cb6fe")};background:{(DarkMode ? "#101013" : "#ffffff")};color:{(DarkMode ? "#f3f3f5" : "#102543")};{extra}";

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
        clipboard.Changed += OnSourceChanged;
        voice.Changed += OnSourceChanged;
        quickScroll.Scrolled += OnQuickScrolled;
        owner.Opened += OnOwnerOpened;
        EnsureInputHook();
    }

    protected override void OnUnmount()
    {
        feedbackTimer?.Dispose();
        feedbackTimer = null;
        foreach (var item in thumbCache.Values)
            if (item.Bmp != null) { try { item.Bmp.Dispose(); } catch { } }
        thumbCache.Clear();
        thumbLru.Clear();
        thumbPending.Clear();
        if (boundInput != null)
        {
            boundInput.PreviewKeyDown -= OnKeyDown;
            boundInput = null;
        }
        owner.Opened -= OnOwnerOpened;
        clipboard.Changed -= OnSourceChanged;
        voice.Changed -= OnSourceChanged;
        quickScroll.Scrolled -= OnQuickScrolled;
    }

    void OnSourceChanged()
    {
        if (owner.IsVisible) Invalidate();
    }

    internal void ResetOnOpen()
    {
        query = "";
        selectedIndex = 0;
        showBackTop = false;
        feedbackSeq++;
        feedbackText = "";
        feedbackTimer?.Dispose();
        feedbackTimer = null;
        quickScroll.JumpTo(0, 0);
        Invalidate();
    }

    internal void FocusSearch()
    {
        var el = searchBoxHost.Current;
        if (el == null) return;
        TryFocusDescendant(el);
    }

    static bool TryFocusDescendant(Element node)
    {
        if (node.IsFocusable && node.Tag != "div")
        {
            return node.Focus();
        }
        foreach (var child in node.ElementChildren)
        {
            if (TryFocusDescendant(child)) return true;
        }
        return false;
    }

    void OnQuickScrolled(ScrollEvent e)
    {
        bool shouldShow = e.Offset.Y > QuickBackTopThreshold;
        if (shouldShow != showBackTop)
        {
            showBackTop = shouldShow;
            Invalidate();
        }
    }

    void SetFeedback(string msg, ToastLevel level = ToastLevel.Info)
    {
        if (string.IsNullOrWhiteSpace(msg)) return;
        int durationMs = level switch
        {
            ToastLevel.Error => 3800,
            ToastLevel.Warn => 3000,
            _ => 2200
        };
        long seq = ++feedbackSeq;
        feedbackText = msg.Trim();
        feedbackLevel = level;
        feedbackUntil = Environment.TickCount64 + durationMs;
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

    QuickItemRow[] GetFilteredRows()
    {
        long ver = clipboard.Version;
        string q = query.Trim();
        if (ver == cachedVersion && filter == cachedFilter && string.Equals(q, cachedQuery, StringComparison.Ordinal))
            return cachedRows;

        var all = clipboard.Entries;
        var list = new List<QuickItemRow>(all.Length);
        for (int i = 0; i < all.Length; i++)
        {
            var x = all[i];
            bool matchTab = filter == 0 ||
                (filter == 1 && x.IsText) ||
                (filter == 2 && x.IsImage) ||
                (filter == 3 && x.IsPinned);
            if (!matchTab) continue;
            if (q.Length > 0 &&
                !x.Text.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !x.Preview.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !x.DeviceName.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(new QuickItemRow(list.Count, x));
        }

        cachedVersion = ver;
        cachedFilter = filter;
        cachedQuery = q;
        cachedRows = list.ToArray();
        return cachedRows;
    }

    void CopyAndMaybeHide(ClipboardEntry entry)
    {
        bool ok = clipboard.CopyEntry(entry.Id);
        if (ok && entry.IsText) mobile.NotifyPcClipboardSynced(entry.Text);

        if (!ok)
        {
            SetFeedback(entry.IsImage ? "图片文件缺失" : "复制失败", ToastLevel.Error);
            return;
        }

        if (isWindowPinned)
        {
            SetFeedback(entry.IsImage ? "图片已复制（浮窗保持打开）" : "已复制（浮窗保持打开）");
        }
        else
        {
            onRequestHide(true);
        }
    }

    void SendToPhone(ClipboardEntry entry)
    {
        var online = mobile.OnlineDevices;
        if (online.Length == 0)
        {
            SetFeedback("暂无在线手机", ToastLevel.Warn);
            return;
        }
        if (entry.IsImage)
        {
            string? path = clipboard.ResolveEntryImagePath(entry);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                SetFeedback("图片文件缺失", ToastLevel.Error);
                return;
            }
            mobile.OfferPcFiles([path], "photo");
            SetFeedback("图片已发手机");
        }
        else
        {
            mobile.SendTextToMobile(entry.Text);
            SetFeedback("已发手机");
        }
    }

    void ScrollBackToTop()
    {
        showBackTop = false;
        selectedIndex = 0;
        _ = quickScroll.ScrollTo(0, 0, ScrollAnimation.Default);
        Invalidate();
    }

    void EnsureSelectedVisible(int count)
    {
        if (count <= 0) return;
        double stride = QuickRowEstimate + 6;
        double topY = selectedIndex * stride;
        double viewH = quickScroll.ViewportSize.Height > 40 ? quickScroll.ViewportSize.Height : 580;
        if (topY < quickScroll.OffsetY)
            quickScroll.JumpTo(0, topY);
        else if (topY + stride > quickScroll.OffsetY + viewH)
            quickScroll.JumpTo(0, Math.Max(0, topY + stride - viewH));
    }

    void OnKeyDown(KeyEvent e)
    {
        var list = GetFilteredRows();
        if (e.Key == "Escape" || e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            if (!string.IsNullOrEmpty(query))
            {
                query = "";
                selectedIndex = 0;
                quickScroll.JumpTo(0, 0);
                Invalidate();
            }
            else
            {
                onRequestHide(true);
            }
            return;
        }

        if (e.Key == "ArrowDown")
        {
            e.PreventDefault();
            e.StopPropagation();
            if (list.Length > 0)
            {
                selectedIndex = (selectedIndex + 1) % list.Length;
                EnsureSelectedVisible(list.Length);
                Invalidate();
            }
            return;
        }

        if (e.Key == "ArrowUp")
        {
            e.PreventDefault();
            e.StopPropagation();
            if (list.Length > 0)
            {
                selectedIndex = (selectedIndex - 1 + list.Length) % list.Length;
                EnsureSelectedVisible(list.Length);
                Invalidate();
            }
            return;
        }

        if (e.Key == "Enter")
        {
            e.PreventDefault();
            e.StopPropagation();
            if (list.Length > 0)
            {
                int idx = Math.Clamp(selectedIndex, 0, list.Length - 1);
                CopyAndMaybeHide(list[idx].Entry);
            }
            return;
        }

        if (e.Modifiers.HasFlag(KeyModifiers.Control) && string.Equals(e.Key, "p", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            e.StopPropagation();
            if (list.Length > 0)
            {
                int idx = Math.Clamp(selectedIndex, 0, list.Length - 1);
                var item = list[idx].Entry;
                bool willPin = !item.IsPinned;
                clipboard.TogglePin(item.Id);
                SetFeedback(willPin ? "已置顶条目" : "已取消置顶");
            }
        }
    }

    (ImageSource? Src, int W, int H) TryGetQuickThumb(ClipboardEntry entry)
    {
        if (!entry.IsImage) return (null, 0, 0);
        string? fullPath = clipboard.ResolveEntryImagePath(entry);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return (null, 0, 0);
        string key = "qclip3_" + entry.Id;
        if (thumbCache.TryGetValue(key, out var cached) && cached.Src != null) return (cached.Src, cached.W, cached.H);
        if (thumbRetryAfter.TryGetValue(key, out var retryAt) && Environment.TickCount64 < retryAt) return (null, 0, 0);
        if (thumbPending.Add(key))
        {
            ThumbnailCache.RequestFitAsync(key, fullPath, 480, 240, png =>
            {
                post(() =>
                {
                    thumbPending.Remove(key);
                    ImageSource? src = null;
                    Bitmap? bmp = null;
                    int bw = 0, bh = 0;
                    if (png != null)
                    {
                        try
                        {
                            bmp = PngCodec.Decode(png);
                            bw = bmp.Width;
                            bh = bmp.Height;
                            src = ImageSource.FromBitmap(bmp);
                        }
                        catch
                        {
                            try { bmp?.Dispose(); } catch { }
                            bmp = null;
                        }
                    }
                    if (src == null || bmp == null)
                    {
                        thumbRetryAfter[key] = Environment.TickCount64 + 3000;
                        return;
                    }
                    thumbRetryAfter.Remove(key);
                    if (thumbCache.TryGetValue(key, out var prev))
                    {
                        if (prev.Bmp != null && !ReferenceEquals(prev.Bmp, bmp))
                        {
                            var oldBmp = prev.Bmp;
                            post(() => { try { oldBmp.Dispose(); } catch { } });
                        }
                    }
                    else
                    {
                        thumbLru.AddLast(key);
                        while (thumbLru.Count > MaxThumbCache)
                        {
                            var oldest = thumbLru.First!.Value;
                            thumbLru.RemoveFirst();
                            if (thumbCache.Remove(oldest, out var evicted) && evicted.Bmp != null)
                            {
                                var oldBmp = evicted.Bmp;
                                post(() => { try { oldBmp.Dispose(); } catch { } });
                            }
                        }
                    }
                    thumbCache[key] = (src, bmp, bw, bh);
                    if (owner.IsVisible) Invalidate();
                });
            });
        }
        return (null, 0, 0);
    }

    static (float W, float H) FitThumbSize(int srcW, int srcH, float maxW, float maxH)
    {
        if (srcW <= 0 || srcH <= 0) return (maxW, maxH);
        float scale = MathF.Min(maxW / srcW, maxH / srcH);
        return (MathF.Max(10f, MathF.Round(srcW * scale)), MathF.Max(10f, MathF.Round(srcH * scale)));
    }

    static string BuildQuickTextPreview(ClipboardEntry entry)
    {
        if (entry.IsImage)
        {
            string p = (entry.Preview ?? "").Trim();
            // Replace auto-generated timestamp filenames (e.g. 20261224-202346-178-b57a.png) with cleaner label
            if (p.Length == 0 || (p.Length >= 15 && char.IsDigit(p[0]) && p[8] == '-'))
                return entry.IsPhone ? "来自手机的图片" : "剪贴板图片";
            return p;
        }
        string raw = (entry.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (raw.Length == 0) return entry.Preview;
        var lines = raw.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(3)
            .ToArray();
        string joined = lines.Length > 1 ? string.Join("\n", lines) : raw;
        return joined.Length <= 140 ? joined : joined[..140] + "…";
    }

    static string FormatCompactTime(long unixMs)
    {
        if (unixMs <= 0) return "";
        var local = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
        return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("MM-dd HH:mm");
    }

    protected override Node Build()
    {
        EnsureInputHook();
        quickScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        quickScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        var settings = clipboard.CurrentSettings;
        var filtered = GetFilteredRows();
        if (selectedIndex >= filtered.Length) selectedIndex = Math.Max(0, filtered.Length - 1);

        var drag = Box("row quickDrag grow", Mark(), T("剪切板快选", "quickTitle"), Box("center quickKbd", T(settings.Hotkey)));
        drag.OnPointerDown = e => { if (e.Button == PointerButtons.Left) owner.BeginDragMove(); };

        var header = Box("row quickHeader",
            drag,
            Click("row center quickPinBtn" + (isWindowPinned ? " pinned" : ""),
                () =>
                {
                    isWindowPinned = !isWindowPinned;
                    SetFeedback(isWindowPinned ? "常驻置顶中" : "选完自动隐藏");
                },
                Shell.PinIcon(isWindowPinned, DarkMode, 12),
                T(isWindowPinned ? "已钉住" : "钉住")),
            Click("center quickOpenMain", onOpenMain, T("完整管理 ↗")),
            Click("center quickClose", () => onRequestHide(true), T("×")));

        var searchWrap = new Div
        {
            Ref = searchBoxHost,
            Class = "row",
            Children =
            [
                new TextBox
                {
                    Key = "quick-clip-search",
                    Text = query,
                    Watermark = "输入关键词筛选，↑↓ 选择，Enter 复制…",
                    TextChanged = v =>
                    {
                        query = v;
                        selectedIndex = 0;
                        showBackTop = false;
                        quickScroll.JumpTo(0, 0);
                        Invalidate();
                    },
                    Style = FieldStyle("flex:1;height:34px;font-size:13px;border-radius:9px")
                }
            ]
        };

        Div TabChip(int mode, string label) => Click(
            "center quickTab" + (filter == mode ? " active" : ""),
            () =>
            {
                filter = mode;
                selectedIndex = 0;
                showBackTop = false;
                quickScroll.JumpTo(0, 0);
                Invalidate();
            },
            T(label));

        var searchArea = Box("col quickSearchArea",
            searchWrap,
            Box("row quickTabs", TabChip(0, "全部"), TabChip(1, "文本"), TabChip(2, "图片"), TabChip(3, "已置顶")));

        Node listHost;
        if (filtered.Length == 0)
        {
            listHost = Box("col center grow gap",
                T(clipboard.TotalCount == 0 ? "暂无剪切板记录" : "无匹配条目", "bold"),
                T("复制文本或截图后会实时出现在这里", "note dim"));
        }
        else
        {
            bool dark = DarkMode;
            string phoneIconColor = dark ? "#c4c4cc" : "#3d5882";
            int activeSelected = selectedIndex;

            var repeater = new ItemsRepeater
            {
                Key = "quick-clip-repeater",
                Class = "vlist quickVList",
                ItemsSource = filtered,
                ItemKey = obj => ((QuickItemRow)obj!).Entry.Id,
                ItemHeight = null,
                EstimatedItemHeight = QuickRowEstimate,
                RowGap = 6,
                Overscan = 5,
                ScrollController = quickScroll,
                Style = "flex:1;min-height:0;width:100%",
                ItemTemplate = obj =>
                {
                    var row = (QuickItemRow)obj!;
                    int idx = row.Index;
                    var entry = row.Entry;
                    bool isActive = idx == activeSelected;

                    var item = Box("row quickItem" + (entry.IsPinned ? " pinned" : "") + (isActive ? " active" : ""));

                    var meta = Box("row quickMeta");
                    if (entry.IsPhone)
                        meta.Children.Add(Box("center clipMetaTag phone", T(string.IsNullOrWhiteSpace(entry.DeviceName) ? "手机" : entry.DeviceName)));
                    if (entry.IsImage)
                        meta.Children.Add(Box("center clipMetaTag img", T(entry.ImageWidth > 0 ? $"{entry.ImageWidth}×{entry.ImageHeight}" : "图片")));
                    else
                        meta.Children.Add(T($"{entry.Text.Length} 字符"));
                    meta.Children.Add(T("·"));
                    meta.Children.Add(T(FormatCompactTime(entry.LastSeenAt)));

                    item.Children.Add(Box("center quickIdx", T((idx + 1).ToString())));

                    if (entry.IsImage)
                    {
                        var (thumb, bw, bh) = TryGetQuickThumb(entry);
                        int srcW = entry.ImageWidth > 0 ? entry.ImageWidth : bw;
                        int srcH = entry.ImageHeight > 0 ? entry.ImageHeight : bh;
                        var (dispW, dispH) = FitThumbSize(srcW, srcH, 86, 50);
                        Node imgNode = thumb != null
                            ? new Image { Source = thumb, Width = dispW, Height = dispH, Alt = entry.Preview }
                            : Art("Clipboard", 18, dark ? "#60a5fa" : Blue);
                        item.Children.Add(Click("center quickThumb", () =>
                        {
                            selectedIndex = idx;
                            onPreviewImage(entry);
                        }, imgNode));
                    }

                    var mainClick = Click("col grow quickItemMain", () =>
                    {
                        selectedIndex = idx;
                        CopyAndMaybeHide(entry);
                    }, T(BuildQuickTextPreview(entry), entry.IsImage ? "quickImgTitle" : "quickText"), meta);
                    item.Children.Add(mainClick);

                    // Unified action order matching main Clipboard panel: Copy -> Send to Phone -> Pin -> Delete
                    var miniActs = Box("row quickMiniActs",
                        Click("center quickMiniBtn",
                            () =>
                            {
                                selectedIndex = idx;
                                CopyAndMaybeHide(entry);
                            },
                            Shell.CopyIcon(dark, 13)),
                        Click("center quickMiniBtn",
                            () => SendToPhone(entry),
                            Art("Smartphone", 13, phoneIconColor)),
                        Click("center quickMiniBtn" + (entry.IsPinned ? " pinned" : ""),
                            () =>
                            {
                                bool willPin = !entry.IsPinned;
                                clipboard.TogglePin(entry.Id);
                                SetFeedback(willPin ? "已置顶条目" : "已取消置顶");
                            },
                            Shell.PinIcon(entry.IsPinned, dark, 12)),
                        Click("center quickMiniBtn danger",
                            () =>
                            {
                                clipboard.DeleteEntry(entry.Id);
                                SetFeedback("已删除条目");
                            },
                            T("×")));
                    item.Children.Add(miniActs);

                    return item;
                }
            };

            var host = Box("col grow clipListHost", repeater);
            if (showBackTop)
            {
                host.Children.Add(Click("center quickBackTop", ScrollBackToTop, Shell.BackTopArrowIcon(dark, 16)));
            }
            listHost = host;
        }

        string rightStatus = isWindowPinned ? "常驻置顶中" : "Esc 关闭";

        var foot = Box("row quickFoot",
            T(isWindowPinned ? "Ctrl+P 置顶 · 单击复制不关闭" : "↑↓ 选择 · 单击/Enter 复制并隐藏"),
            Space(),
            T(rightStatus, isWindowPinned ? "quickStatusOk" : ""));

        var root = Box("quickApp" + (DarkMode ? " dark" : ""), header);
        if (isWindowPinned)
        {
            root.Children.Add(Box("row quickPinBanner",
                T("浮窗已钉住：点击其他软件或复制条目不会自动隐藏"),
                Space(),
                Click("clipFullLink", () => { isWindowPinned = false; SetFeedback("已取消钉住"); }, T("取消钉住"))));
        }
        root.Children.Add(searchArea);
        root.Children.Add(listHost);
        root.Children.Add(foot);
        if (!string.IsNullOrEmpty(feedbackText) && Environment.TickCount64 < feedbackUntil)
            root.Children.Add(Shell.BuildToastOverlay(feedbackText, feedbackLevel, DarkMode, DismissFeedback, compact: true));
        return root;
    }
}
