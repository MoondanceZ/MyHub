using System.Diagnostics;
using AwAUI.Controls;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using DeskHub.Clipboard;
using DeskHub.Mobile;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    const double ClipboardRowEstimate = 82;
    const double ClipboardBackTopThreshold = 180;
    const int MaxClipThumbMemory = 48;

    readonly ScrollController clipboardScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController clipFullTextScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController clipSettingsScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly Dictionary<string, (ImageSource? Source, AwAUI.Graphics.Bitmap? Bitmap)> clipThumbMemory = [];
    readonly LinkedList<string> clipThumbLru = [];
    readonly HashSet<string> clipThumbPending = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> clipThumbRetryAfter = new(StringComparer.OrdinalIgnoreCase);

    int clipFilter; // 0=all, 1=text, 2=image, 3=pinned, 4=phone
    string clipQuery = "";
    long clipCachedVersion = -1;
    ClipboardEntry[] clipCachedAll = [];
    int clipTextCount, clipImgCount, clipPinnedCount, clipPhoneCount;
    int clipFilteredFilter = -1;
    string clipFilteredQuery = "";
    ClipboardEntry[] clipCachedFiltered = [];
    bool showClipBackTop;

    // Modals
    bool showClipSettings;
    bool showClipClearConfirm;
    ClipboardSettings? clipDraftSettings;
    string clipDraftMaxItems = "";
    bool clipCapturingHotkey;

    internal sealed record ImagePreviewTarget(
        string Key,
        string Title,
        string FullPath,
        long SizeBytes,
        long Timestamp,
        int Width,
        int Height,
        string? ClipboardEntryId = null,
        string SourceKind = "photo");

    ImagePreviewTarget? clipImagePreview;
    ClipboardEntry? clipTextPreviewEntry;
    readonly ClipboardImageZoomState clipZoom = new();
    bool clipLightboxLoading;

    static SvgDocument? pinOutlineDocLight, pinOutlineDocDark, pinFilledDocWhite;
    static SvgDocument? copyDocLight, copyDocDark;
    static SvgDocument? arrowUpDocLight, arrowUpDocDark;

    internal static Svg CopyIcon(bool dark, int size = 13)
    {
        if (dark)
        {
            copyDocDark ??= SvgDocument.Parse(
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#c4c4cc' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'><rect width='14' height='14' x='8' y='8' rx='2' ry='2'/><path d='M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2'/></svg>");
            return new Svg(copyDocDark) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
        }
        copyDocLight ??= SvgDocument.Parse(
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#3d5882' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'><rect width='14' height='14' x='8' y='8' rx='2' ry='2'/><path d='M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2'/></svg>");
        return new Svg(copyDocLight) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
    }

    internal static Svg PinIcon(bool filled, bool dark, int size = 13)
    {
        if (filled)
        {
            pinFilledDocWhite ??= SvgDocument.Parse(
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='#ffffff' stroke='#ffffff' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><path d='M12 17v5'/><path d='M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z'/></svg>");
            return new Svg(pinFilledDocWhite) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
        }
        if (dark)
        {
            pinOutlineDocDark ??= SvgDocument.Parse(
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#c4c4cc' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'><path d='M12 17v5'/><path d='M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z'/></svg>");
            return new Svg(pinOutlineDocDark) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
        }
        pinOutlineDocLight ??= SvgDocument.Parse(
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#3d5882' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'><path d='M12 17v5'/><path d='M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z'/></svg>");
        return new Svg(pinOutlineDocLight) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
    }

    internal static Svg BackTopArrowIcon(bool dark, int size = 15)
    {
        if (dark)
        {
            arrowUpDocDark ??= SvgDocument.Parse(
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#60a5fa' stroke-width='2.4' stroke-linecap='round' stroke-linejoin='round'><path d='M12 19V5'/><path d='m5 12 7-7 7 7'/></svg>");
            return new Svg(arrowUpDocDark) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
        }
        arrowUpDocLight ??= SvgDocument.Parse(
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#125cec' stroke-width='2.4' stroke-linecap='round' stroke-linejoin='round'><path d='M12 19V5'/><path d='m5 12 7-7 7 7'/></svg>");
        return new Svg(arrowUpDocLight) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
    }

    bool HasClipboardModal => showClipSettings || showClipClearConfirm || clipImagePreview != null || clipTextPreviewEntry != null;

    void CloseClipboardModals()
    {
        showClipSettings = false;
        showClipClearConfirm = false;
        clipCapturingHotkey = false;
        clipDraftSettings = null;
        clipImagePreview = null;
        clipTextPreviewEntry = null;
        clipZoom.SetBitmap(null);
        clipLightboxLoading = false;
    }

    void ResetClipboardScroll()
    {
        showClipBackTop = false;
        clipboardScroll.JumpTo(0, 0);
    }

    void ScrollClipboardToTop()
    {
        showClipBackTop = false;
        _ = clipboardScroll.ScrollTo(0, 0, ScrollAnimation.Default);
        Invalidate();
    }

    void ShowClipboardToast(string text, ToastLevel level = ToastLevel.Info) => ShowToast(text, level);

    void OnClipboardScrolled(ScrollEvent e)
    {
        if (page != 10) return;
        bool shouldShowTop = e.Offset.Y > ClipboardBackTopThreshold;
        if (shouldShowTop != showClipBackTop)
        {
            showClipBackTop = shouldShowTop;
            Invalidate();
        }
    }

    ClipboardEntry[] GetCachedClipboardFiltered(out ClipboardEntry[] all)
    {
        long ver = clipboard.Version;
        if (ver != clipCachedVersion)
        {
            clipCachedAll = clipboard.Entries;
            int txt = 0, pin = 0, ph = 0;
            foreach (var x in clipCachedAll)
            {
                if (x.IsText) txt++;
                if (x.IsPinned) pin++;
                if (x.IsPhone) ph++;
            }
            clipTextCount = txt;
            clipImgCount = clipCachedAll.Length - txt;
            clipPinnedCount = pin;
            clipPhoneCount = ph;
            clipCachedVersion = ver;
            clipFilteredFilter = -1;
        }
        all = clipCachedAll;

        string q = clipQuery.Trim();
        if (clipFilteredFilter == clipFilter && string.Equals(clipFilteredQuery, q, StringComparison.Ordinal))
            return clipCachedFiltered;

        clipCachedFiltered = all.Where(x =>
            (clipFilter == 0 ||
             (clipFilter == 1 && x.IsText) ||
             (clipFilter == 2 && x.IsImage) ||
             (clipFilter == 3 && x.IsPinned) ||
             (clipFilter == 4 && x.IsPhone)) &&
            (q.Length == 0 ||
             x.Text.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             x.Preview.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             x.DeviceName.Contains(q, StringComparison.OrdinalIgnoreCase))).ToArray();
        clipFilteredFilter = clipFilter;
        clipFilteredQuery = q;
        return clipCachedFiltered;
    }

    void DisposeClipboardThumbs()
    {
        foreach (var entry in clipThumbMemory.Values)
            if (entry.Bitmap != null) { try { entry.Bitmap.Dispose(); } catch { } }
        clipThumbMemory.Clear();
        clipThumbLru.Clear();
        clipThumbPending.Clear();
    }

    void CacheClipThumb(string key, ImageSource? source, AwAUI.Graphics.Bitmap? bitmap)
    {
        if (clipThumbMemory.TryGetValue(key, out var prev))
        {
            if (prev.Bitmap != null && !ReferenceEquals(prev.Bitmap, bitmap))
                DeferDisposeBitmap(prev.Bitmap);
        }
        else
        {
            clipThumbLru.AddLast(key);
            while (clipThumbLru.Count > MaxClipThumbMemory)
            {
                var oldest = clipThumbLru.First!.Value;
                clipThumbLru.RemoveFirst();
                if (clipThumbMemory.Remove(oldest, out var evicted))
                    DeferDisposeBitmap(evicted.Bitmap);
            }
        }
        clipThumbMemory[key] = (source, bitmap);
    }

    ImageSource? TryGetClipThumb(ClipboardEntry entry)
    {
        if (!entry.IsImage) return null;
        string? fullPath = clipboard.ResolveEntryImagePath(entry);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return null;

        string key = "clip2_" + entry.Id;
        if (clipThumbMemory.TryGetValue(key, out var cached) && cached.Source != null) return cached.Source;
        if (clipThumbRetryAfter.TryGetValue(key, out var retryAt) && Environment.TickCount64 < retryAt) return null;

        if (clipThumbPending.Add(key))
        {
            ThumbnailCache.RequestFitAsync(key, fullPath, 360, 240, png =>
            {
                post(() =>
                {
                    clipThumbPending.Remove(key);
                    if (png == null)
                    {
                        clipThumbRetryAfter[key] = Environment.TickCount64 + 3000;
                        return;
                    }
                    try
                    {
                        var bmp = PngCodec.Decode(png);
                        var img = ImageSource.FromBitmap(bmp);
                        clipThumbRetryAfter.Remove(key);
                        CacheClipThumb(key, img, bmp);
                        Invalidate();
                    }
                    catch { clipThumbRetryAfter[key] = Environment.TickCount64 + 3000; }
                });
            });
        }
        return null;
    }

    internal void OpenClipboardPreview(ClipboardEntry entry)
    {
        if (entry.IsImage)
        {
            string fullPath = clipboard.ResolveEntryImagePath(entry) ?? "";
            OpenImagePreviewTarget(new ImagePreviewTarget(
                Key: "clip:" + entry.Id,
                Title: entry.Preview,
                FullPath: fullPath,
                SizeBytes: entry.SizeBytes,
                Timestamp: entry.LastSeenAt,
                Width: entry.ImageWidth,
                Height: entry.ImageHeight,
                ClipboardEntryId: entry.Id));
            return;
        }

        clipImagePreview = null;
        clipTextPreviewEntry = entry;
        clipZoom.SetBitmap(null);
        clipLightboxLoading = false;
        clipFullTextScroll.JumpTo(0, 0);
        Invalidate();
    }

    internal void OpenFileImagePreview(string fullPath, string displayName, long sizeBytes, long timestamp, string sourceKind = "photo")
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        OpenImagePreviewTarget(new ImagePreviewTarget(
            Key: "file:" + fullPath,
            Title: string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(fullPath) : displayName,
            FullPath: fullPath,
            SizeBytes: sizeBytes,
            Timestamp: timestamp,
            Width: 0,
            Height: 0,
            ClipboardEntryId: null,
            SourceKind: sourceKind));
    }

    void OpenImagePreviewTarget(ImagePreviewTarget target)
    {
        CloseTransferContextMenu();
        clipTextPreviewEntry = null;
        clipImagePreview = target;
        clipZoom.SetBitmap(null);
        clipLightboxLoading = false;

        if (!string.IsNullOrWhiteSpace(target.FullPath) && File.Exists(target.FullPath))
        {
            if (verify)
            {
                var bmp = ClipboardImageZoomState.LoadHighResBitmap(target.FullPath);
                if (bmp != null && (clipImagePreview.Width <= 0 || clipImagePreview.Height <= 0))
                    clipImagePreview = clipImagePreview with { Width = bmp.Width, Height = bmp.Height };
                clipZoom.SetBitmap(bmp);
            }
            else
            {
                clipLightboxLoading = true;
                string previewKey = target.Key;
                string path = target.FullPath;
                _ = Task.Run(() =>
                {
                    var bmp = ClipboardImageZoomState.LoadHighResBitmap(path);
                    post(() =>
                    {
                        if (clipImagePreview?.Key != previewKey)
                        {
                            bmp?.Dispose();
                            return;
                        }
                        clipLightboxLoading = false;
                        if (bmp != null && (clipImagePreview.Width <= 0 || clipImagePreview.Height <= 0))
                        {
                            clipImagePreview = clipImagePreview with { Width = bmp.Width, Height = bmp.Height };
                        }
                        clipZoom.SetBitmap(bmp);
                        Invalidate();
                    });
                });
            }
        }
        Invalidate();
    }

    void CopyPreviewImage(ImagePreviewTarget target)
    {
        bool ok;
        if (target.ClipboardEntryId != null)
        {
            ok = clipboard.CopyEntry(target.ClipboardEntryId);
        }
        else
        {
            var png = ClipboardImageZoomState.LoadPngBytesForClipboard(target.FullPath);
            ok = png != null && clipboard.CopyImageBytes(png, target.FullPath);
        }
        ShowClipboardToast(ok ? "已复制图片回系统剪贴板" : "图片文件不存在，无法复制",
            ok ? ToastLevel.Info : ToastLevel.Error);
    }

    void SendPreviewImageToPhone(ImagePreviewTarget target)
    {
        var online = mobile.OnlineDevices;
        if (online.Length == 0)
        {
            ShowClipboardToast("暂无在线手机，请先在手机端连接 DeskHub", ToastLevel.Warn);
            return;
        }
        if (string.IsNullOrWhiteSpace(target.FullPath) || !File.Exists(target.FullPath))
        {
            ShowClipboardToast("图片文件不存在，无法发送", ToastLevel.Error);
            return;
        }
        string kind = target.SourceKind == "screenshot" ? "screenshot" : "photo";
        mobile.OfferPcFiles([target.FullPath], kind, ActiveTargetDeviceIds());
        ShowClipboardToast(online.Length == 1 ? $"已发送图片到 {online[0].Name}" : $"已发送图片到 {online.Length} 台在线手机");
    }

    void CopyClipboardEntry(ClipboardEntry entry)
    {
        if (clipboard.CopyEntry(entry.Id))
        {
            if (entry.IsText) mobile.NotifyPcClipboardSynced(entry.Text);
            ShowClipboardToast(entry.IsImage ? "已复制图片回系统剪贴板" : "已复制文本回系统剪贴板");
        }
        else
        {
            ShowClipboardToast(entry.IsImage ? "图片文件不存在，无法复制" : "写入系统剪贴板失败", ToastLevel.Error);
        }
    }

    void SendClipboardEntryToPhone(ClipboardEntry entry)
    {
        var online = mobile.OnlineDevices;
        if (online.Length == 0)
        {
            ShowClipboardToast("暂无在线手机，请先在手机端连接 DeskHub", ToastLevel.Warn);
            return;
        }
        var targets = ActiveTargetDeviceIds();
        if (entry.IsImage)
        {
            string? fullPath = clipboard.ResolveEntryImagePath(entry);
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            {
                ShowClipboardToast("图片文件不存在，无法发送", ToastLevel.Error);
                return;
            }
            mobile.OfferPcFiles([fullPath], "photo", targets);
            ShowClipboardToast(online.Length == 1 ? $"已发送图片到 {online[0].Name}" : $"已发送图片到 {online.Length} 台在线手机");
        }
        else
        {
            mobile.SendTextToMobile(entry.Text, targets);
            ShowClipboardToast(online.Length == 1 ? $"已发送到 {online[0].Name}" : $"已发送到 {online.Length} 台在线手机");
        }
    }

    void OpenClipboardSettings()
    {
        var s = clipboard.CurrentSettings;
        clipDraftSettings = s;
        clipDraftMaxItems = s.MaxItems.ToString();
        clipCapturingHotkey = false;
        showClipSettings = true;
        if (!string.IsNullOrWhiteSpace(clipboard.HotkeyError))
            ShowClipboardToast(clipboard.HotkeyError, ToastLevel.Warn);
        else
            Invalidate();
    }

    void SaveClipboardSettings()
    {
        if (clipDraftSettings == null) return;
        if (!int.TryParse(clipDraftMaxItems.Trim(), out int maxItems) ||
            maxItems < ClipboardSettings.MinItems ||
            maxItems > ClipboardSettings.MaxItemsLimit)
        {
            ShowClipboardToast($"保存条数需为 {ClipboardSettings.MinItems}～{ClipboardSettings.MaxItemsLimit} 之间的整数", ToastLevel.Error);
            return;
        }
        clipDraftSettings.MaxItems = maxItems;
        var (ok, err) = clipboard.UpdateSettings(clipDraftSettings);
        if (!ok)
        {
            ShowClipboardToast(err ?? "保存失败", ToastLevel.Error);
            return;
        }
        showClipSettings = false;
        clipCapturingHotkey = false;
        clipDraftSettings = null;
        ShowClipboardToast(err != null ? $"设置已保存（{err}）" : "剪切板设置已保存",
            err != null ? ToastLevel.Warn : ToastLevel.Info);
    }

    async void BrowseClipboardDirectory()
    {
        if (clipDraftSettings == null || window.StorageProvider == null) return;
        try
        {
            var folder = await window.StorageProvider.OpenFolderAsync(new FilePickerOptions
            {
                Title = "选择剪切板历史存储目录"
            });
            if (folder != null && !string.IsNullOrWhiteSpace(folder.Path))
            {
                post(() =>
                {
                    if (clipDraftSettings != null)
                    {
                        clipDraftSettings.StorageDirectory = folder.Path;
                        Invalidate();
                    }
                });
            }
        }
        catch { }
    }

    void OpenClipboardFolder(string? dir = null, string? selectFile = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(selectFile) && File.Exists(selectFile))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selectFile}\"") { UseShellExecute = true });
                return;
            }
            string target = dir ?? clipboard.StorageDirectory;
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
        }
        catch { }
    }

    bool HandleClipboardHotkeyCapture(KeyEvent e)
    {
        if (!clipCapturingHotkey || clipDraftSettings == null) return false;
        e.PreventDefault();
        e.StopPropagation();
        if (e.Key == "Escape")
        {
            clipCapturingHotkey = false;
            Invalidate();
            return true;
        }
        List<string> parts = [];
        if (e.Modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (e.Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (e.Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (e.Modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        if (parts.Count == 0) return true;

        string keyPart = e.Key.Length == 1 && char.IsAsciiLetterOrDigit(e.Key[0])
            ? e.Key.ToUpperInvariant()
            : e.Key;
        string candidate = string.Join("+", [.. parts, keyPart]);
        if (ClipboardHotkey.Normalize(candidate) is { } normalized)
        {
            clipDraftSettings.Hotkey = normalized;
            clipCapturingHotkey = false;
            Invalidate();
        }
        return true;
    }

    static string FormatClipTime(long unixMs)
    {
        if (unixMs <= 0) return "—";
        var local = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
        if (local.Date == DateTime.Today) return "今天 " + local.ToString("HH:mm");
        if (local.Date == DateTime.Today.AddDays(-1)) return "昨天 " + local.ToString("HH:mm");
        return local.ToString("MM-dd HH:mm");
    }

    Div ClipboardView()
    {
        clipboardScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        clipboardScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        var filtered = GetCachedClipboardFiltered(out var all);
        var settings = clipboard.CurrentSettings;
        int textCount = clipTextCount;
        int imgCount = clipImgCount;
        int pinnedCount = clipPinnedCount;
        int phoneCount = clipPhoneCount;
        string q = clipQuery.Trim();

        string statusLabel = !settings.Enabled
            ? "已暂停记录"
            : settings.HotkeyEnabled && clipboard.HotkeyActive
                ? $"监听中 · {settings.Hotkey}"
                : settings.HotkeyEnabled && clipboard.HotkeyError != null
                    ? $"监听中 · 快捷键冲突"
                    : "监听中";

        var header = Box("row clipPageTop",
            T("剪切板", "h2"),
            Box("row center clipStatusPill" + (!settings.Enabled ? " paused" : ""),
                Dot(!settings.Enabled ? "#f59e0b" : Mint),
                T(statusLabel)),
            T($"共 {all.Length} 条 · 置顶 {pinnedCount} 条", "small dim"));

        header.Children.Add(Space());
        header.Children.Add(Click("center clipBtn", openQuickClipboard, T("呼出快选")));
        int unpinnedCount = all.Length - pinnedCount;
        header.Children.Add(unpinnedCount > 0
            ? Click("center clipDangerOutline", () => Change(() => showClipClearConfirm = true), T("清空非置顶"))
            : Box("center clipDangerOutline disabled", T("清空非置顶")));
        header.Children.Add(Click("center clipBtn", OpenClipboardSettings, T("设置")));

        var searchRow = Box("row clipSearchRow",
            new TextBox
            {
                Key = "clip-search",
                Text = clipQuery,
                Watermark = "搜索剪切板文本、链接或图片文件名…",
                TextChanged = v => Change(() => { clipQuery = v; ResetClipboardScroll(); }),
                Style = FieldStyle("flex:1;height:36px;font-size:14px;border-radius:10px")
            });
        if (q.Length > 0)
        {
            searchRow.Children.Add(Click("center clipBtn", () => Change(() => { clipQuery = ""; ResetClipboardScroll(); }), T("清空")));
        }

        Div FilterChip(int mode, string label) => Click(
            "row center filterChip" + (clipFilter == mode ? " active" : ""),
            () => Change(() => { clipFilter = mode; ResetClipboardScroll(); }),
            T(label));

        var filterRow = Box("row clipFilterBar",
            FilterChip(0, $"全部 ({all.Length})"),
            FilterChip(1, $"文本 ({textCount})"),
            FilterChip(2, $"图片 ({imgCount})"),
            FilterChip(3, $"已置顶 ({pinnedCount})"),
            FilterChip(4, $"来自手机 ({phoneCount})"),
            Space(),
            Click("row link", () =>
            {
                clipboard.SetEnabled(!settings.Enabled);
                ShowClipboardToast(settings.Enabled ? "已暂停记录系统剪贴板" : "已恢复记录系统剪贴板",
                    settings.Enabled ? ToastLevel.Warn : ToastLevel.Info);
            }, T(settings.Enabled ? "暂停记录" : "恢复记录", "small")));

        Node listArea;
        if (filtered.Length == 0)
        {
            listArea = Box("col center grow gap",
                Art("Clipboard", 34, DarkMode ? "#6c6c75" : "#9db4d4"),
                T(all.Length == 0 ? "暂无剪切板历史" : "没有匹配的剪切板记录", "h2"),
                T(all.Length == 0
                    ? "像平常一样复制文本或截图即可自动记录；按 Alt+C 可随时呼出独立快选浮窗。"
                    : "试试清空搜索关键词或切换上方分类筛选。", "dim small"));
        }
        else
        {
            var repeater = new ItemsRepeater
            {
                Key = "clip-repeater",
                Class = "vlist clipVList",
                ItemsSource = filtered,
                ItemKey = obj => ((ClipboardEntry)obj!).Id,
                ItemTemplate = obj => BuildClipboardCard((ClipboardEntry)obj!),
                ItemHeight = null,
                EstimatedItemHeight = ClipboardRowEstimate,
                RowGap = 8,
                Overscan = 5,
                ScrollController = clipboardScroll,
                Style = "flex:1;min-height:0;width:100%"
            };

            var host = Box("col grow clipListHost", repeater);
            if (showClipBackTop && !HasClipboardModal)
            {
                host.Children.Add(Click("row center clipBackTop", ScrollClipboardToTop,
                    BackTopArrowIcon(DarkMode, 15),
                    T("回到顶部")));
            }
            listArea = host;
        }

        return Box("col card pad grow clipMainCard", header, searchRow, filterRow, listArea);
    }

    Div BuildClipboardCard(ClipboardEntry entry)
    {
        var card = Box("row clipCard" + (entry.IsPinned ? " pinned" : ""));
        card.Key = "clip-" + entry.Id;
        card.OnDoubleTap = _ => CopyClipboardEntry(entry);

        if (entry.IsImage)
        {
            var thumb = TryGetClipThumb(entry);
            float dw = 78f, dh = 54f;
            if (entry.ImageWidth > 0 && entry.ImageHeight > 0)
            {
                float s = MathF.Min(76f / entry.ImageWidth, 52f / entry.ImageHeight);
                dw = MathF.Max(12f, MathF.Round(entry.ImageWidth * s));
                dh = MathF.Max(12f, MathF.Round(entry.ImageHeight * s));
            }
            Node thumbInner = thumb != null
                ? new Image { Source = thumb, Width = dw, Height = dh, Alt = entry.Preview }
                : Art("Clipboard", 22, DarkMode ? "#60a5fa" : Blue);
            var thumbBox = Click("center clipThumbBox", () => OpenClipboardPreview(entry), thumbInner);
            card.Children.Add(thumbBox);
        }

        var body = Box("col grow clipCardBody");
        body.Children.Add(T(entry.IsImage ? entry.Preview : entry.Preview, "clipCardText"));

        var meta = Box("row clipCardMeta");
        if (entry.IsPhone)
        {
            string dev = string.IsNullOrWhiteSpace(entry.DeviceName) ? "手机" : $"手机 · {entry.DeviceName}";
            meta.Children.Add(Box("center clipMetaTag phone", T(dev)));
        }
        if (entry.IsImage)
        {
            string dim = entry.ImageWidth > 0 && entry.ImageHeight > 0 ? $"图片 · {entry.ImageWidth}×{entry.ImageHeight}" : "图片";
            meta.Children.Add(Box("center clipMetaTag img", T(dim)));
            if (entry.SizeBytes > 0) meta.Children.Add(T(FormatTransferBytes(entry.SizeBytes), "note dim"));
        }
        else
        {
            if (entry.IsUrl) meta.Children.Add(Box("center clipMetaTag url", T("链接")));
            meta.Children.Add(T($"{entry.Text.Length} 字符", "note dim"));
        }
        meta.Children.Add(T("·", "note dim"));
        meta.Children.Add(T(FormatClipTime(entry.LastSeenAt), "note dim"));

        if (entry.IsText && (entry.Text.Length > 140 || entry.Text.Contains('\n')))
        {
            meta.Children.Add(T("·", "note dim"));
            meta.Children.Add(Click("clipFullLink", () => OpenClipboardPreview(entry), T("查看全文")));
        }
        body.Children.Add(meta);
        card.Children.Add(body);

        var actions = Box("row clipCardActions",
            Click("center clipActBtn", () => CopyClipboardEntry(entry), T("复制")),
            Click("center clipActBtn", () => SendClipboardEntryToPhone(entry), T("发手机")),
            Click("row center clipActBtn clipPinBtn" + (entry.IsPinned ? " active" : ""),
                () =>
                {
                    bool willPin = !entry.IsPinned;
                    clipboard.TogglePin(entry.Id);
                    ShowClipboardToast(willPin ? "已置顶（清空非置顶时保留）" : "已取消置顶");
                },
                PinIcon(entry.IsPinned, DarkMode, 13),
                T(entry.IsPinned ? "已置顶" : "置顶")),
            Click("center clipActBtn clipDelBtn",
                () =>
                {
                    clipboard.DeleteEntry(entry.Id);
                    ShowClipboardToast("已删除条目");
                },
                T("×")));

        card.Children.Add(actions);
        return card;
    }

    Div? ClipboardSettingsOverlay()
    {
        if (!showClipSettings || clipDraftSettings == null) return null;
        clipSettingsScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        clipSettingsScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        var draft = clipDraftSettings;

        Div PresetChip(int count) => Click(
            "center clipPresetChip" + (clipDraftMaxItems.Trim() == count.ToString() ? " active" : ""),
            () => Change(() => clipDraftMaxItems = count.ToString()),
            T(count.ToString()));

        var content = Box("col clipSettingsBody",
            Box("col clipSettingGroup",
                T("历史存储目录", "bold small"),
                Box("row clipSettingRow",
                    new TextBox
                    {
                        Key = "clip-set-dir",
                        Text = draft.StorageDirectory,
                        Watermark = ClipboardSettings.DefaultStorageDirectory,
                        TextChanged = v => draft.StorageDirectory = v,
                        Style = FieldStyle("flex:1;height:34px;font-size:13px;border-radius:8px")
                    },
                    Click("center clipBtn", BrowseClipboardDirectory, T("浏览")),
                    Click("center clipBtn", () => OpenClipboardFolder(draft.StorageDirectory), T("打开"))),
                T("修改目录保存后，自动将已有 images 缓存完整迁移至新目录；历史记录统一保存在本地 SQLite。", "note dim"),
                Box("row clipSettingRow",
                    Box("col grow", T("最大保存条数", "bold small"), T("超限时仅清理最早的非置顶记录，已置顶项永久保留。", "note dim")),
                    Box("row clipPresetRow",
                        PresetChip(100), PresetChip(300), PresetChip(500), PresetChip(1000),
                        new TextBox
                        {
                            Key = "clip-set-max",
                            Text = clipDraftMaxItems,
                            Watermark = "500",
                            TextChanged = v => clipDraftMaxItems = v,
                            Style = FieldStyle("width:68px;height:30px;font-size:13px;border-radius:8px")
                        })),
                Box("row clipSettingRow",
                    Box("col grow", T("保存剪切板图片", "bold small"), T("自动捕获截屏与图片（单图 ≤ 20 MB，支持 CF_DIB + 文件路径写回）。", "note dim")),
                    SwitchField(draft.SaveImages, v => draft.SaveImages = v))),

            Box("col clipSettingGroup",
                Box("row clipSettingRow",
                    Box("col grow", T("全局快选浮窗快捷键", "bold small"),
                        T(clipCapturingHotkey ? "请按 Ctrl / Alt / Shift / Win + 字母/数字/F1-F12，Esc 取消。" : "任意界面随时呼出紧凑快选窗，默认 Alt+C。", "note dim")),
                    Click("center button light clipHotkeyBtn",
                        () => Change(() => clipCapturingHotkey = !clipCapturingHotkey),
                        T(clipCapturingHotkey ? "录入组合键…" : draft.Hotkey)),
                    new ToggleSwitch
                    {
                        IsChecked = draft.HotkeyEnabled,
                        IsCheckedChanged = v => Change(() => draft.HotkeyEnabled = v)
                    })));

        var scroller = new ScrollViewer
        {
            Key = "clip-settings-scroll",
            VerticalScroll = true,
            HorizontalScroll = false,
            ScrollController = clipSettingsScroll,
            Style = "max-height:490px;width:100%",
            Content = content
        };

        var dialog = Box("col clipSettingsDialog",
            Box("row split",
                Box("col", T("剪切板设置", "h2"), T("调整存储目录、保存上限、图片捕获与全局快捷键", "note dim")),
                ModalCloseButton(() => Change(() => { showClipSettings = false; clipCapturingHotkey = false; }))),
            scroller,
            Box("row clipSettingsFoot",
                T("开机自启与托盘隐藏复用全局设置", "note dim"),
                Click("row link clipNoWrap", () => { showClipSettings = false; clipCapturingHotkey = false; Go(7); }, T("前往全局设置 →", "note")),
                Space(),
                Click("center clipBtn", () => Change(() => { showClipSettings = false; clipCapturingHotkey = false; }), T("取消")),
                Click("center sendPill", SaveClipboardSettings, T("保存"))));
        dialog.OnClick = e => e.StopPropagation();

        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(() => { showClipSettings = false; clipCapturingHotkey = false; });
        return backdrop;
    }

    Div? ClipboardPreviewOverlay()
    {
        if (clipImagePreview == null && clipTextPreviewEntry == null) return null;

        Div dialog;
        if (clipImagePreview is { } img)
        {
            string? fullPath = string.IsNullOrWhiteSpace(img.FullPath) ? null : img.FullPath;
            int dispW = img.Width > 0 ? img.Width : (clipZoom.Bitmap?.Width ?? 0);
            int dispH = img.Height > 0 ? img.Height : (clipZoom.Bitmap?.Height ?? 0);
            List<string> subParts = [];
            if (dispW > 0 && dispH > 0) subParts.Add($"{dispW} × {dispH}");
            if (img.SizeBytes > 0) subParts.Add(FormatTransferBytes(img.SizeBytes));
            if (img.Timestamp > 0) subParts.Add(FormatClipTime(img.Timestamp));
            subParts.Add("Alt + 滚轮缩放 · 拖拽平移 · 双击复位");
            string sub = string.Join(" · ", subParts);

            double stageW = Math.Clamp(ContentWidth * 0.92 - 44, 480, 796);
            double stageH = Math.Clamp(ContentHeight - 250, 280, 476);
            Node imgBody = clipZoom.Bitmap != null
                ? clipZoom.BuildCanvas(Invalidate, stageW, stageH, "col grow clipZoomCanvas")
                : Box("center grow", T(clipLightboxLoading ? "正在加载高清图片…" : "图片文件不存在或无法解码", "dim"));

            var zoomControls = Box("row clipZoomBar",
                Click("center clipBtn clipZoomBtn", () => { clipZoom.ZoomOut(); Invalidate(); }, T("−")),
                Box("center clipZoomPct", T(clipZoom.PercentText)),
                Click("center clipBtn clipZoomBtn", () => { clipZoom.ZoomIn(); Invalidate(); }, T("+")),
                Click("center clipBtn", () => { clipZoom.ResetZoom(); Invalidate(); }, T("复位")));

            dialog = Box("col clipLightboxDialog clipLightboxImageDialog",
                Box("row split clipLightboxHeader",
                    Box("col grow clipLightboxTitleCol",
                        Box("row clipLightboxTitleRow",
                            Box("center clipLightboxBadge", T("图片预览")),
                            T(img.Title, "clipLightboxTitle")),
                        T(sub, "clipLightboxSub dim")),
                    ModalCloseButton(() => Change(CloseClipboardModals))),
                Box("col clipLightboxStage", imgBody),
                Box("row clipSettingsFoot",
                    Click("center clipBtn", () => OpenClipboardFolder(selectFile: fullPath), T("在文件夹中显示")),
                    zoomControls,
                    Space(),
                    Click("center clipBtn", () => SendPreviewImageToPhone(img), T("发手机")),
                    Click("center sendPill", () => { CopyPreviewImage(img); CloseClipboardModals(); Invalidate(); }, T("复制图片"))));
        }
        else
        {
            var entry = clipTextPreviewEntry!;
            clipFullTextScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
            clipFullTextScroll.ScrollbarThumbColor = DarkMode
                ? AwAUI.Color.FromRgba(96, 130, 185, 135)
                : AwAUI.Color.FromRgba(140, 168, 210, 145);

            string srcLabel = entry.IsPhone
                ? (string.IsNullOrWhiteSpace(entry.DeviceName) ? "来源：手机" : $"来源：{entry.DeviceName}")
                : "来源：本机电脑";
            var textScroller = new ScrollViewer
            {
                Key = "clip-fulltext-scroll",
                VerticalScroll = true,
                HorizontalScroll = false,
                ScrollController = clipFullTextScroll,
                Style = "max-height:360px;width:100%",
                Content = Box("clipFullTextBox", T(entry.Text, "clipFullText selectable"))
            };

            dialog = Box("col clipLightboxDialog",
                Box("row split clipLightboxHeader",
                    Box("col grow clipLightboxTitleCol",
                        T("完整文本内容", "clipLightboxTitle"),
                        T($"{entry.Text.Length} 字符 · {FormatClipTime(entry.LastSeenAt)} · {srcLabel}", "clipLightboxSub dim")),
                    ModalCloseButton(() => Change(CloseClipboardModals))),
                textScroller,
                Box("row clipSettingsFoot",
                    Space(),
                    Click("center clipBtn", () => SendClipboardEntryToPhone(entry), T("发手机")),
                    Click("center sendPill", () => { CopyClipboardEntry(entry); CloseClipboardModals(); Invalidate(); }, T("复制全文"))));
        }

        dialog.OnClick = e => e.StopPropagation();
        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(CloseClipboardModals);
        return backdrop;
    }

    Div? ClipboardClearConfirmOverlay()
    {
        if (!showClipClearConfirm) return null;
        int total = clipboard.TotalCount;
        int pinned = clipboard.PinnedCount;
        int unpinned = Math.Max(0, total - pinned);

        var dialog = Box("col confirmDialog",
            T("清空非置顶历史？", "h2"),
            T($"将删除当前 {unpinned} 条非置顶记录及其缓存图片，已置顶的 {pinned} 条记录会安全保留。此操作无法撤销。", "confirmDesc"),
            Box("row pickerFooter",
                Space(),
                Click("center clipBtn", () => Change(() => showClipClearConfirm = false), T("取消")),
                Click("center dangerPill", () =>
                {
                    int removed = clipboard.ClearUnpinned();
                    showClipClearConfirm = false;
                    ResetClipboardScroll();
                    ShowClipboardToast($"已清空 {removed} 条非置顶记录");
                }, T("确认清空"))));
        dialog.OnClick = e => e.StopPropagation();

        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(() => showClipClearConfirm = false);
        return backdrop;
    }
}
