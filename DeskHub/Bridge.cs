using AwAUI.UI;
using AwAUI.Platform;
using AwAUI.Controls;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    void Keys(KeyEvent e)
    {
        bool isEsc = e.Key == "Escape" || e.PhysicalKey == PhysicalKey.Escape;
        if (HandleClipboardHotkeyCapture(e)) return;
        if (!model.Capturing)
        {
            if (HasRemotePcModal)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(CloseRemotePcModals); return; }
                if (showRemotePcPairModal && (e.Key == "Enter" || e.PhysicalKey == PhysicalKey.Enter))
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    SubmitRemotePcPair();
                    return;
                }
                return;
            }
            if (HasLaunchSessionModal)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(CloseLaunchSessionModal); return; }
                return;
            }
            if (HasSessionActivityModal)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(CloseSessionActivityModal); return; }
                return;
            }
            if (HasScheduleModal)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(CloseTopScheduleModal); return; }
                return;
            }
            if (HasClipboardModal)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(CloseClipboardModals); return; }
                if (clipImagePreview != null)
                {
                    if (e.Key is "+" or "=" || e.PhysicalKey is PhysicalKey.Equal or PhysicalKey.NumpadAdd) { e.PreventDefault(); e.StopPropagation(); clipZoom.ZoomIn(); Invalidate(); return; }
                    if (e.Key == "-" || e.PhysicalKey is PhysicalKey.Minus or PhysicalKey.NumpadSubtract) { e.PreventDefault(); e.StopPropagation(); clipZoom.ZoomOut(); Invalidate(); return; }
                    if (e.Key == "0" || e.PhysicalKey is PhysicalKey.Digit0 or PhysicalKey.Numpad0) { e.PreventDefault(); e.StopPropagation(); clipZoom.ResetZoom(); Invalidate(); return; }
                }
                return;
            }
            if (pendingDeleteTransferIds != null)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(() => pendingDeleteTransferIds = null); return; }
                return;
            }
            if (transferContextMenuId != null && isEsc)
            {
                e.PreventDefault(); e.StopPropagation(); Change(CloseTransferContextMenu); return;
            }
            if (transferSelectMode && isEsc)
            {
                e.PreventDefault(); e.StopPropagation(); Change(ExitTransferSelectMode); return;
            }
            if (HasPasteModal)
            {
                if (isEsc) { e.PreventDefault(); e.StopPropagation(); Change(ClearPasteModal); return; }
                if (e.Key == "Enter" || e.PhysicalKey == PhysicalKey.Enter) { e.PreventDefault(); e.StopPropagation(); ConfirmPasteSend(); return; }
            }
            if ((page == 9 || showTransferHistory) &&
                e.Modifiers.HasFlag(KeyModifiers.Control) &&
                !e.Modifiers.HasFlag(KeyModifiers.Alt) &&
                string.Equals(e.Key, "v", StringComparison.OrdinalIgnoreCase))
            {
                if (TryOpenPasteModal())
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    return;
                }
            }
            if (isEsc && pendingRightClickPaths != null) { e.PreventDefault(); e.StopPropagation(); Change(() => pendingRightClickPaths = null); return; }
            if (isEsc && page != 0) { e.PreventDefault(); e.StopPropagation(); Go(0); }
            return;
        }
        e.PreventDefault();
        e.StopPropagation();
        if (isEsc) { Change(model.Cancel); return; }
        if (e.Key.Length != 1 || !char.IsAsciiLetterOrDigit(e.Key[0])) return;
        List<string> keys = [];
        if (e.Modifiers.HasFlag(KeyModifiers.Control)) keys.Add("Ctrl");
        if (e.Modifiers.HasFlag(KeyModifiers.Alt)) keys.Add("Alt");
        if (e.Modifiers.HasFlag(KeyModifiers.Shift)) keys.Add("Shift");
        if (keys.Count == 0) return;
        keys.Add(e.Key.ToUpperInvariant());
        voice.ChangeKey(string.Join("+", keys), true);
        Change(model.Cancel);
    }
    Div Hotkey() => Click("center button light", () =>
    {
        if (!voice.Talking) Change(() => model.Capturing = !model.Capturing);
    }, T(model.Capturing ? "录入组合键…" : voice.KeyText, "bold"));

    Div Channel(string icon, string label, string sub) => Box("row center channel grow", Art(icon, 29, ThemeInk),
        Box("col tasktext", T(label, "taskName selectable"), T(sub, "small dim")));
    Div Audio()
    {
        var state = voice.State;
        var active = state.Active != null;
        var text = voice.Recovering ? "正在自动恢复监听" : !voice.Listening ? "监听已停止" : active ? voice.AppRecording ? "应用正在使用设备麦克风" : "正在接收语音" : voice.AutoMic ? voice.MicHint : state.Count > 0 ? "在发送端按住说话" : "等待设备连接";
        return Box("card pad col bridgeTop split", Box("row", T("音频通道", "h2"), Space(),
            Click("row link", () => Change(() => { model.Cancel(); voice.Toggle(); }),
                Art(voice.WantsListening ? "Pause" : "Play", 17, ThemeBlue), T(voice.WantsListening ? "停止监听" : "开始监听"))),
            Box("row gap", Channel("Mic", state.Active ?? (state.Count == 1 ? state.Peer : null) ?? "网络音频", active ? "正在发言" : $"端口 {voice.Port} · {state.Count} 台在线"),
                Art("ArrowRight", 26, ThemeInk), Channel("Cable", string.IsNullOrEmpty(voice.Output) ? "未找到设备" : voice.Output, "VB-Audio CABLE")),
            Box("row", T("输入电平"), Space(), T(active ? "PCM16 · 16 kHz" : state.Count > 0 ? "等待按键" : "无音频", "dim small")),
            active ? new Meter(voice) : Wave(false, dark: DarkMode),
            Box("row center receiver " + (active ? "live" : voice.Listening ? "" : "off"),
                Art(active ? "AudioLines" : "Radio", 23, active ? "#ffffff" : ThemeBlue), T(text, "bold")));
    }
    Div VoiceSourcesCard()
    {
        var sources = voice.VoiceSources;
        var error = voice.Error;
        var list = Box("col grow voiceSourceList");
        if (sources.Length == 0)
        {
            list.Children.Add(Box("col center grow voiceEmpty",
                Art("Mic", 26, DarkMode ? "#6c6c75" : "#a3b6cf"),
                T("等待语音终端接入", "bold small dim"),
                T("ESP32 桌面屏或 MobileHub 连接后即可在此显示实时语音输入状态。", "note dim voiceEmptyHint")));
        }
        else
        {
            foreach (var src in sources.Take(4))
            {
                string icon = src.IsWebSocket ? "Smartphone" : "Monitor";
                string iconColor = src.Active ? Mint : ThemeBlue;
                list.Children.Add(Box("row voiceSourceRow" + (src.Active ? " live" : ""),
                    Box("center voiceSourceIcon" + (src.Active ? " live" : ""), Art(icon, 18, iconColor)),
                    Box("col grow tasktext",
                        T(src.Label, "bold small voiceSourceName"),
                        T(src.Detail, "note dim")),
                    Box("center voicePill" + (src.Active ? " live" : ""), T(src.Active ? "发言中" : "待命"))));
            }
        }

        var panel = Box("card col pad grow voiceSourcesCard",
            Box("row", T("语音输入源", "h2"), Space(), Status(voice.Status, voice.Listening ? Mint : "#9ca7bc")),
            list);

        if (error != null) panel.Children.Add(T(error, "note error bridgeIssue"));
        panel.Children.Add(Box("divider"));
        panel.Children.Add(Box("row voiceFoot",
            T("配对请到设备管理", "note dim grow"),
            Click("row link", () => GoDeviceCategory(DevCatAccess), T("管理设备"), Art("ChevronRight", 15, ThemeBlue))));
        return panel;
    }
    Div Entry(string name, Node field, bool ruled = true) => Box("row entry" + (ruled ? " ruled" : ""), T(name), Space(), field);
    Div SwitchField(bool enabled, Action<bool> update) => Box("row startupControl",
        T(enabled ? "已开启" : "已关闭", "small dim"),
        new ToggleSwitch { IsChecked = enabled, IsCheckedChanged = value => Change(() => update(value)) });
    Node OutputPicker()
    {
        var choices = voice.Outputs;
        if (choices.Length == 0) return T("未找到 VB-CABLE", "dim");
        if (voice.Talking) return T(voice.Output, "bold");
        return new ComboBox
        {
            ItemsSource = choices,
            SelectedIndex = Array.IndexOf(choices, voice.Output),
            Style = FieldStyle("width:189px;height:36px;font-size:15px;border-radius:10px"),
            SelectedIndexChanged = i => { if (i >= 0 && i < choices.Length && choices[i] != voice.Output) Change(() => voice.Choose(choices[i])); }
        };
    }
    Div Settings() => Box("card col pad grow", T("桥接设置", "h2"),
        Entry("桥接输出", OutputPicker()),
        Entry("输出音量", Box("row volume", new Slider
        {
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            Value = voice.Volume,
            Style = "width:156px",
            ValueChanged = v => Change(() => voice.SetVolume((int)Math.Round(v)))
        }, T(voice.Volume + "%", "volumeValue"))),
        Entry("按住说话快捷键", Hotkey()),
        Entry("联动输入法", SwitchField(voice.UseKeys, enabled =>
        {
            model.Cancel();
            voice.ChangeKey(voice.Shortcut, enabled);
        })),
        Entry("应用自动收音", SwitchField(voice.AutoMic, voice.SetAutoMic), false),
        T(model.Capturing ? "按 Ctrl、Alt 或 Shift 加字母或数字，Esc 取消。" :
            "开启后，任何使用 CABLE Output 的应用都能让已配对设备收音。", "note dim"));
    bool showTransferHistory;
    bool showClipDrawer;
    int transferFilter; // 0=all, 1=image, 2=file, 3=text
    string transferQuery = "";
    string transferDraft = "";
    string transferDeviceFilter = ""; // "" = all devices
    bool transferSelectMode;
    readonly HashSet<string> selectedTransferIds = new(StringComparer.OrdinalIgnoreCase);
    string? transferContextMenuId;
    double transferContextMenuX;
    double transferContextMenuY;
    string[]? pendingDeleteTransferIds;

    void CloseTransferContextMenu() => transferContextMenuId = null;

    void ExitTransferSelectMode()
    {
        transferSelectMode = false;
        selectedTransferIds.Clear();
        transferContextMenuId = null;
        pendingDeleteTransferIds = null;
    }

    void ResetTransferSelectionState() => ExitTransferSelectMode();

    void ShowTransferToast(string text, ToastLevel level = ToastLevel.Info) => ShowToast(text, level);

    void CopyTransferFileToClipboard(string localPath, string fileName, string source)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            ShowTransferToast("本地文件不存在，无法复制", ToastLevel.Warn);
            return;
        }
        bool isImage = Mobile.ThumbnailCache.IsImageFile(fileName, source);
        if (isImage)
        {
            _ = Task.Run(() =>
            {
                bool copiedAsImage = false;
                var png = Clipboard.ClipboardImageZoomState.LoadPngBytesForClipboard(localPath);
                if (png != null)
                {
                    copiedAsImage = clipboard.CopyImageBytes(png, localPath) ||
                                    Mobile.PcControlService.WriteClipboardImage(png, localPath);
                }
                bool ok = copiedAsImage || Mobile.PcControlService.WriteClipboardFiles([localPath]);
                post(() => ShowTransferToast(
                    ok ? (copiedAsImage ? "已复制图片到系统剪贴板" : "已复制文件到系统剪贴板") : "写入系统剪贴板失败",
                    ok ? ToastLevel.Info : ToastLevel.Error));
            });
            return;
        }
        bool fileOk = Mobile.PcControlService.WriteClipboardFiles([localPath]);
        ShowTransferToast(
            fileOk ? "已复制文件到系统剪贴板" : "写入系统剪贴板失败",
            fileOk ? ToastLevel.Info : ToastLevel.Error);
    }

    void OpenTransferContextMenu(string id, double x, double y)
    {
        transferContextMenuId = id;
        transferContextMenuX = x;
        transferContextMenuY = y;
        pendingDeleteTransferIds = null;
        Invalidate();
    }

    void ToggleTransferSelected(string id)
    {
        if (!selectedTransferIds.Add(id))
            selectedTransferIds.Remove(id);
    }

    void PromptDeleteTransfersWithFiles(string[] ids)
    {
        if (ids.Length == 0) return;
        transferContextMenuId = null;
        pendingDeleteTransferIds = ids;
        Invalidate();
    }

    void ExecuteTransferDelete(string[] ids, bool deleteLocalFiles)
    {
        if (ids.Length == 0) return;
        var res = mobile.DeleteTransfers(ids, deleteLocalFiles);
        foreach (var id in ids) selectedTransferIds.Remove(id);
        transferContextMenuId = null;
        pendingDeleteTransferIds = null;
        if (transferSelectMode)
        {
            transferSelectMode = false;
            selectedTransferIds.Clear();
        }
        string msg;
        if (deleteLocalFiles)
        {
            msg = res.FailedFiles > 0
                ? $"已删 {res.RemovedRecords} 条记录、{res.DeletedFiles} 个文件（{res.FailedFiles} 个删除失败）"
                : res.DeletedFiles > 0
                    ? $"已删 {res.RemovedRecords} 条记录和 {res.DeletedFiles} 个本地文件"
                    : $"已删 {res.RemovedRecords} 条记录";
        }
        else
        {
            msg = $"已删 {res.RemovedRecords} 条记录";
        }
        ShowTransferToast(msg, deleteLocalFiles && res.FailedFiles > 0 ? ToastLevel.Warn : ToastLevel.Info);
    }

    static bool HasExistingLocalFile(Mobile.MobileTransferItem item) =>
        !string.Equals(item.Source, "text", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(item.LocalPath) &&
        File.Exists(item.LocalPath);

    int CountDistinctLocalFiles(IEnumerable<Mobile.MobileTransferItem> items)
    {
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (HasExistingLocalFile(item)) paths.Add(item.LocalPath);
        }
        return paths.Count;
    }

    Div? TransferContextMenuOverlay()
    {
        if (string.IsNullOrEmpty(transferContextMenuId) || (page != 9 && !showTransferHistory))
            return null;

        var all = mobile.RecentTransfers;
        var target = all.FirstOrDefault(x => string.Equals(x.Id, transferContextMenuId, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            transferContextMenuId = null;
            return null;
        }

        List<Node> menuNodes = [];
        int rowCount = 0;

        Div MenuBtn(string label, Action onClick, bool danger = false)
        {
            rowCount++;
            var btn = Click("row ctxItem" + (danger ? " danger" : ""), onClick, T(label));
            btn.OnPointerDown = e => e.StopPropagation();
            return btn;
        }

        if (!transferSelectMode)
        {
            string targetId = target.Id;
            bool isText = string.Equals(target.Source, "text", StringComparison.OrdinalIgnoreCase);
            bool hasLocal = HasExistingLocalFile(target);
            if (isText)
            {
                string copyText = target.Name;
                menuNodes.Add(MenuBtn("复制", () =>
                {
                    transferContextMenuId = null;
                    mobile.CopyTextToPcClipboard(copyText);
                    ShowTransferToast("已复制到系统剪贴板");
                }));
            }
            else if (hasLocal)
            {
                string copyPath = target.LocalPath;
                string copyName = target.Name;
                string copySrc = target.Source;
                menuNodes.Add(MenuBtn("复制", () =>
                {
                    transferContextMenuId = null;
                    CopyTransferFileToClipboard(copyPath, copyName, copySrc);
                }));
            }
            menuNodes.Add(MenuBtn("多选", () => Change(() =>
            {
                transferSelectMode = true;
                selectedTransferIds.Clear();
                selectedTransferIds.Add(targetId);
                transferContextMenuId = null;
            })));
            menuNodes.Add(Box("ctxSep"));
            menuNodes.Add(MenuBtn("仅删除记录", () => ExecuteTransferDelete([targetId], deleteLocalFiles: false)));
            if (hasLocal)
                menuNodes.Add(MenuBtn("删除记录和本地文件", () => PromptDeleteTransfersWithFiles([targetId]), danger: true));
        }
        else
        {
            string targetId = target.Id;
            bool isChecked = selectedTransferIds.Contains(targetId);
            menuNodes.Add(MenuBtn(isChecked ? "取消勾选此条" : "勾选此条", () => Change(() =>
            {
                ToggleTransferSelected(targetId);
                transferContextMenuId = null;
            })));
            var selectedItems = all.Where(x => selectedTransferIds.Contains(x.Id)).ToArray();
            if (selectedItems.Length > 0)
            {
                string[] selIds = [.. selectedItems.Select(x => x.Id)];
                int localCount = CountDistinctLocalFiles(selectedItems);
                if (localCount > 0)
                {
                    string[] localPaths = [.. selectedItems.Where(HasExistingLocalFile).Select(x => x.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase)];
                    menuNodes.Add(MenuBtn($"复制已选文件 ({localPaths.Length} 个)", () =>
                    {
                        transferContextMenuId = null;
                        bool ok = Mobile.PcControlService.WriteClipboardFiles(localPaths);
                        ShowTransferToast(
                            ok ? $"已复制 {localPaths.Length} 个文件到系统剪贴板" : "写入系统剪贴板失败",
                            ok ? ToastLevel.Info : ToastLevel.Error);
                    }));
                }
                menuNodes.Add(Box("ctxSep"));
                menuNodes.Add(MenuBtn($"仅删除已选记录 ({selIds.Length} 条)", () => ExecuteTransferDelete(selIds, deleteLocalFiles: false)));
                if (localCount > 0)
                    menuNodes.Add(MenuBtn($"删除已选记录和文件 ({localCount} 个)", () => PromptDeleteTransfersWithFiles(selIds), danger: true));
            }
            menuNodes.Add(Box("ctxSep"));
            menuNodes.Add(MenuBtn("退出多选", () => Change(ExitTransferSelectMode)));
        }

        double menuW = 216;
        double menuH = rowCount * 36 + 22;
        double maxLeft = Math.Max(8, ContentWidth - menuW - 8);
        double maxTop = Math.Max(54, ContentHeight - menuH - 8);
        double left = Math.Clamp(transferContextMenuX, 8, maxLeft);
        double top = Math.Clamp(transferContextMenuY, 54, maxTop);

        var menu = new Div
        {
            Class = "col ctxMenu",
            Style = $"left:{(int)Math.Round(left)}px;top:{(int)Math.Round(top)}px;width:{(int)menuW}px",
            Children = [.. menuNodes],
            OnPointerDown = e => e.StopPropagation()
        };
        var backdrop = new Div
        {
            Class = "ctxBackdrop",
            Children = [menu],
            OnPointerDown = e => { e.StopPropagation(); Change(CloseTransferContextMenu); }
        };
        return backdrop;
    }

    Div? TransferDeleteConfirmOverlay()
    {
        if (pendingDeleteTransferIds is not { Length: > 0 } ids || (page != 9 && !showTransferHistory))
            return null;

        var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var targets = mobile.RecentTransfers.Where(x => idSet.Contains(x.Id)).ToArray();
        if (targets.Length == 0)
        {
            pendingDeleteTransferIds = null;
            return null;
        }

        HashSet<string> uniquePaths = new(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        string firstFileName = "";
        foreach (var t in targets)
        {
            if (HasExistingLocalFile(t) && uniquePaths.Add(t.LocalPath))
            {
                if (string.IsNullOrEmpty(firstFileName)) firstFileName = t.Name;
                try { totalBytes += new FileInfo(t.LocalPath).Length; } catch { totalBytes += t.Size; }
            }
        }

        string desc = targets.Length == 1 && uniquePaths.Count == 1
            ? $"将从电脑永久删除「{firstFileName}」（{FormatTransferBytes(totalBytes)}），同时移除该条传输记录。此操作不可恢复，不会影响手机上的文件。"
            : $"将从电脑永久删除 {uniquePaths.Count} 个本地文件（共 {FormatTransferBytes(totalBytes)}），同时移除所选 {targets.Length} 条传输记录。此操作不可恢复，不会影响手机上的文件。";

        string[] confirmIds = [.. targets.Select(x => x.Id)];
        var dialog = Box("col confirmDialog",
            T("删除记录和本地文件？", "h2"),
            T(desc, "confirmDesc"),
            Box("row pickerFooter",
                Click("center clipBtn", () => ExecuteTransferDelete(confirmIds, deleteLocalFiles: false), T("仅删除记录")),
                Space(),
                Click("center clipBtn", () => Change(() => pendingDeleteTransferIds = null), T("取消")),
                Click("center dangerPill", () => ExecuteTransferDelete(confirmIds, deleteLocalFiles: true), T(uniquePaths.Count > 1 ? $"删除文件 ({uniquePaths.Count})" : "删除文件和记录"))));
        dialog.OnPointerDown = e => e.StopPropagation();

        return new Div
        {
            Class = "center modalBackdrop",
            Children = [dialog],
            OnPointerDown = e => { e.StopPropagation(); Change(() => pendingDeleteTransferIds = null); }
        };
    }
    readonly HashSet<string> selectedTargetDeviceIds = new(StringComparer.OrdinalIgnoreCase);
    string lastSelectedTargetId = "";
    string[]? pendingRightClickPaths;
    readonly HashSet<string> modalSelectedDeviceIds = new(StringComparer.OrdinalIgnoreCase);

    List<string>? pendingPasteFiles;
    byte[]? pendingPastePng;
    string pendingPastePngName = "";
    int pendingPastePngW;
    int pendingPastePngH;
    AwAUI.UI.ImageSource? pendingPastePreview;
    AwAUI.Graphics.Bitmap? pendingPastePreviewBitmap;
    readonly HashSet<string> pasteSelectedDeviceIds = new(StringComparer.OrdinalIgnoreCase);

    bool HasPasteModal => pendingPastePng != null || pendingPasteFiles is { Count: > 0 };

    void ClearPasteModal() => ClearPasteModal(immediate: false);

    void ClearPasteModal(bool immediate)
    {
        pendingPasteFiles = null;
        pendingPastePng = null;
        pendingPastePngName = "";
        pendingPastePngW = 0;
        pendingPastePngH = 0;
        pendingPastePreview = null;
        var oldBmp = pendingPastePreviewBitmap;
        pendingPastePreviewBitmap = null;
        if (oldBmp != null)
        {
            if (immediate) { try { oldBmp.Dispose(); } catch { } }
            else DeferDisposeBitmap(oldBmp);
        }
    }

    static (AwAUI.UI.ImageSource? Source, AwAUI.Graphics.Bitmap? Bitmap) TryDecodePreviewPng(byte[]? png)
    {
        if (png == null || png.Length == 0) return (null, null);
        try
        {
            var bmp = AwAUI.Imaging.PngCodec.Decode(png);
            return (AwAUI.UI.ImageSource.FromBitmap(bmp), bmp);
        }
        catch { return (null, null); }
    }

    bool TryOpenPasteModal()
    {
        var (files, png, w, h) = Mobile.PcControlService.ReadClipboardMedia();
        if (files.Length == 0 && png == null) return false;
        ClearPasteModal();
        var online = mobile.OnlineDevices;
        SyncTargetSelection(online);
        pasteSelectedDeviceIds.Clear();
        foreach (var id in selectedTargetDeviceIds) pasteSelectedDeviceIds.Add(id);
        if (pasteSelectedDeviceIds.Count == 0 && online.Length > 0) pasteSelectedDeviceIds.Add(online[0].Id);

        if (files.Length > 0)
        {
            pendingPasteFiles = [.. files];
            if (files.Length == 1 && Mobile.ThumbnailCache.IsImageFile(files[0]))
            {
                var thumbBytes = Mobile.ThumbnailCache.GetOrCreateSync("paste_" + files[0].GetHashCode(), files[0]);
                (pendingPastePreview, pendingPastePreviewBitmap) = TryDecodePreviewPng(thumbBytes);
            }
        }
        else if (png != null)
        {
            pendingPastePng = png;
            pendingPastePngName = $"剪贴板截图_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            pendingPastePngW = w;
            pendingPastePngH = h;
            (pendingPastePreview, pendingPastePreviewBitmap) = TryDecodePreviewPng(png);
        }
        Invalidate();
        return true;
    }

    void ConfirmPasteSend()
    {
        if (!HasPasteModal) return;
        var online = mobile.OnlineDevices;
        string[]? targets = online.Length >= 2
            ? online.Where(d => pasteSelectedDeviceIds.Contains(d.Id)).Select(d => d.Id).ToArray()
            : ActiveTargetDeviceIds();
        if (online.Length >= 2 && (targets == null || targets.Length == 0)) return;
        if (targets is { Length: 1 }) lastSelectedTargetId = targets[0];

        var png = pendingPastePng;
        var pngName = pendingPastePngName;
        var files = pendingPasteFiles?.Where(File.Exists).ToArray();
        ClearPasteModal();
        transferNeedStickBottom = true;
        if (png != null)
        {
            mobile.OfferClipboardPngToMobile(png, pngName, targets, "photo");
        }
        else if (files is { Length: > 0 })
        {
            bool allImages = files.All(p => Mobile.ThumbnailCache.IsImageFile(p));
            mobile.OfferPcFiles(files, allImages ? "photo" : "file", targets);
        }
        Invalidate();
    }

    void SyncTargetSelection(Mobile.MobileHubServer.MobileDeviceInfo[] online)
    {
        var onlineIds = new HashSet<string>(online.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
        selectedTargetDeviceIds.RemoveWhere(id => !onlineIds.Contains(id));
        if (selectedTargetDeviceIds.Count == 0 && online.Length > 0)
        {
            if (!string.IsNullOrEmpty(lastSelectedTargetId) && onlineIds.Contains(lastSelectedTargetId))
                selectedTargetDeviceIds.Add(lastSelectedTargetId);
            else
                selectedTargetDeviceIds.Add(online[0].Id);
        }
    }

    string[]? ActiveTargetDeviceIds()
    {
        var online = mobile.OnlineDevices;
        SyncTargetSelection(online);
        if (online.Length == 0) return null;
        return selectedTargetDeviceIds.Count > 0 ? [.. selectedTargetDeviceIds] : [online[0].Id];
    }

    internal void PromptSendToPhones(string[] paths)
    {
        var valid = paths.Where(File.Exists).ToArray();
        if (valid.Length == 0) return;
        var online = mobile.OnlineDevices;
        if (online.Length < 2)
        {
            bool allImages = valid.All(p => Mobile.ThumbnailCache.IsImageFile(p));
            mobile.OfferPcFiles(valid, allImages ? "photo" : "file");
            Go(9);
            return;
        }
        modalSelectedDeviceIds.Clear();
        if (!string.IsNullOrEmpty(lastSelectedTargetId) && online.Any(d => d.Id.Equals(lastSelectedTargetId, StringComparison.OrdinalIgnoreCase)))
            modalSelectedDeviceIds.Add(lastSelectedTargetId);
        else
            modalSelectedDeviceIds.Add(online[0].Id);
        pendingRightClickPaths = valid;
        Go(9);
    }

    const double TransferRowEstimate = 84.0;
    readonly ScrollController transferScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin, ScrollAnchoring = true };
    bool transferNeedStickBottom = true;
    bool transferStickScheduled;
    string transferLastTopId = "";

    void ResetTransferScroll()
    {
        transferNeedStickBottom = true;
        transferStickScheduled = false;
    }

    void OnTransferScrolled(ScrollEvent e)
    {
        if (transferContextMenuId != null)
        {
            transferContextMenuId = null;
            Invalidate();
        }
    }

    static readonly Dictionary<string, AwAUI.Svg.SvgDocument> FileSvgCache = [];
    const int MaxThumbMemory = 48;
    readonly Dictionary<string, (AwAUI.UI.ImageSource? Source, AwAUI.Graphics.Bitmap? Bitmap)> thumbMemory = [];
    readonly LinkedList<string> thumbLru = [];
    readonly HashSet<string> thumbPending = new(StringComparer.OrdinalIgnoreCase);

    void DisposeTransferThumbs()
    {
        foreach (var entry in thumbMemory.Values)
            if (entry.Bitmap != null) { try { entry.Bitmap.Dispose(); } catch { } }
        thumbMemory.Clear();
        thumbLru.Clear();
        thumbPending.Clear();
    }

    void CacheThumb(string id, AwAUI.UI.ImageSource? source, AwAUI.Graphics.Bitmap? bitmap)
    {
        if (thumbMemory.TryGetValue(id, out var prev))
        {
            if (prev.Bitmap != null && !ReferenceEquals(prev.Bitmap, bitmap))
                DeferDisposeBitmap(prev.Bitmap);
        }
        else
        {
            thumbLru.AddLast(id);
            while (thumbLru.Count > MaxThumbMemory)
            {
                var oldest = thumbLru.First!.Value;
                thumbLru.RemoveFirst();
                if (thumbMemory.Remove(oldest, out var evicted))
                    DeferDisposeBitmap(evicted.Bitmap);
            }
        }
        thumbMemory[id] = (source, bitmap);
    }

    AwAUI.UI.ImageSource? TryGetThumb(string? id, string? localPath, string fileName, string source)
    {
        if (verify || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(localPath)) return null;
        if (!Mobile.ThumbnailCache.IsImageFile(fileName, source)) return null;
        if (thumbMemory.TryGetValue(id, out var existing)) return existing.Source;

        var cachedBytes = Mobile.ThumbnailCache.TryReadCached(id);
        if (cachedBytes != null)
        {
            try
            {
                var bmp = AwAUI.Imaging.PngCodec.Decode(cachedBytes);
                var img = AwAUI.UI.ImageSource.FromBitmap(bmp);
                CacheThumb(id, img, bmp);
                return img;
            }
            catch { CacheThumb(id, null, null); return null; }
        }

        if (thumbPending.Add(id))
        {
            Mobile.ThumbnailCache.RequestAsync(id, localPath, png =>
            {
                post(() =>
                {
                    thumbPending.Remove(id);
                    if (png == null)
                    {
                        CacheThumb(id, null, null);
                        return;
                    }
                    try
                    {
                        var bmp = AwAUI.Imaging.PngCodec.Decode(png);
                        var img = AwAUI.UI.ImageSource.FromBitmap(bmp);
                        CacheThumb(id, img, bmp);
                        Invalidate();
                    }
                    catch { CacheThumb(id, null, null); }
                });
            });
        }
        return null;
    }

    static (string Tag, string BgLight, string BgDark, string FgLight, string FgDark, string SvgPath) ResolveFileType(string fileName, string source = "file")
    {
        if (source == "text")
            return ("消息", "#e4efff", "#222228", "#1a60fa", "#60a5fa",
                "<path d='M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>");
        string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (source is "photo" or "screenshot" || ext is "png" or "jpg" or "jpeg" or "webp" or "gif" or "bmp" or "heic" or "heif" or "svg")
            return ("图片", "#f1eaff", "#241d38", "#6d28d9", "#c4b5fd",
                "<rect x='3' y='3' width='18' height='18' rx='3' fill='none' stroke='COLOR' stroke-width='2'/><circle cx='8.5' cy='8.5' r='1.7' fill='COLOR'/><path d='M21 16l-5-5-6 6-2-2-5 5' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>");
        if (ext is "mp4" or "mov" or "mkv" or "avi" or "webm" or "flv" or "m4v")
            return ("视频", "#ffe4ec", "#321923", "#e11d48", "#fb7185",
                "<rect x='2.5' y='4.5' width='14' height='15' rx='2.5' fill='none' stroke='COLOR' stroke-width='2'/><path d='M16.5 10l5-3v10l-5-3z' fill='none' stroke='COLOR' stroke-width='2' stroke-linejoin='round'/>");
        if (ext is "mp3" or "wav" or "flac" or "aac" or "m4a" or "ogg" or "opus")
            return ("音频", "#e0e7ff", "#221f36", "#4f46e5", "#818cf8",
                "<path d='M9 18V5l12-2v13' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/><circle cx='6' cy='18' r='3' fill='none' stroke='COLOR' stroke-width='2'/><circle cx='18' cy='16' r='3' fill='none' stroke='COLOR' stroke-width='2'/>");
        if (ext == "pdf")
            return ("PDF", "#fee2e2", "#301616", "#dc2626", "#f87171",
                "<path d='M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z' fill='none' stroke='COLOR' stroke-width='2'/><polyline points='14 2 14 8 20 8' fill='none' stroke='COLOR' stroke-width='2'/><path d='M8 15h8M8 12h4' stroke='COLOR' stroke-width='2' stroke-linecap='round'/>");
        if (ext is "doc" or "docx" or "rtf" or "wps")
            return ("文档", "#e4efff", "#222228", "#1a60fa", "#60a5fa",
                "<path d='M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z' fill='none' stroke='COLOR' stroke-width='2'/><path d='M8 13h8M8 17h6M14 2v6h6' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round'/>");
        if (ext is "xls" or "xlsx" or "csv" or "et")
            return ("表格", "#e1f8f6", "#0e2920", "#009e81", "#10b981",
                "<rect x='3' y='3' width='18' height='18' rx='2.5' fill='none' stroke='COLOR' stroke-width='2'/><path d='M3 9h18M3 15h18M9 3v18' stroke='COLOR' stroke-width='2'/>");
        if (ext is "ppt" or "pptx" or "dps")
            return ("演示", "#ffedd5", "#332112", "#ea580c", "#fb923c",
                "<rect x='2.5' y='3.5' width='19' height='13' rx='2' fill='none' stroke='COLOR' stroke-width='2'/><path d='M12 16.5V21M8 21h8' stroke='COLOR' stroke-width='2' stroke-linecap='round'/>");
        if (ext is "zip" or "rar" or "7z" or "tar" or "gz" or "bz2" or "xz")
            return ("压缩包", "#fef3c7", "#2b220e", "#d97706", "#fbbf24",
                "<path d='M21 8v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8' fill='none' stroke='COLOR' stroke-width='2'/><rect x='2' y='3' width='20' height='5' rx='1.5' fill='none' stroke='COLOR' stroke-width='2'/><path d='M10 12h4' stroke='COLOR' stroke-width='2' stroke-linecap='round'/>");
        if (ext is "apk" or "exe" or "msi" or "dmg" or "deb" or "ipa")
            return ("安装包", "#ccfbf1", "#112c2e", "#0d9488", "#2dd4bf",
                "<path d='M12 2L3 7v10l9 5 9-5V7z' fill='none' stroke='COLOR' stroke-width='2' stroke-linejoin='round'/><path d='M3 7l9 5 9-5M12 12v10' fill='none' stroke='COLOR' stroke-width='2'/>");
        if (ext is "txt" or "md" or "json" or "yaml" or "yml" or "xml" or "log" or "cs" or "dart" or "py" or "js" or "ts" or "html" or "css" or "kt" or "java" or "sh" or "ps1")
            return ("文本", "#e2e8f0", "#232329", "#334155", "#a1a1aa",
                "<polyline points='8 8 3 12 8 16' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/><polyline points='16 8 21 12 16 16' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/><line x1='14' y1='5' x2='10' y2='19' stroke='COLOR' stroke-width='2' stroke-linecap='round'/>");
        return ("文件", "#e4efff", "#222228", "#1a60fa", "#60a5fa",
            "<path d='M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z' fill='none' stroke='COLOR' stroke-width='2'/><polyline points='14 2 14 8 20 8' fill='none' stroke='COLOR' stroke-width='2'/>");
    }

    Div FileBadge(string fileName, string source, int boxSize, string? itemId = null, string? localPath = null)
    {
        var spec = ResolveFileType(fileName, source);
        string bg = DarkMode ? spec.BgDark : spec.BgLight;
        string fg = DarkMode ? spec.FgDark : spec.FgLight;
        int radius = Math.Max(6, boxSize * 28 / 100);
        if (TryGetThumb(itemId, localPath, fileName, source) is { } thumb)
        {
            return new Div
            {
                Class = "center",
                Style = $"width:{boxSize}px;height:{boxSize}px;border-radius:{radius}px;overflow:hidden;background:{bg};flex-shrink:0",
                Children = [new Image { Source = thumb, Width = boxSize, Height = boxSize, Alt = fileName }]
            };
        }
        string key = $"{spec.Tag}:{fg}";
        if (!FileSvgCache.TryGetValue(key, out var doc))
        {
            string raw = $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24'>{spec.SvgPath.Replace("COLOR", fg)}</svg>";
            FileSvgCache[key] = doc = AwAUI.Svg.SvgDocument.Parse(raw);
        }
        int iconSize = Math.Max(13, boxSize * 58 / 100);
        return new Div
        {
            Class = "center",
            Style = $"width:{boxSize}px;height:{boxSize}px;border-radius:{radius}px;background:{bg};flex-shrink:0",
            Children = [new Svg(doc) { Style = $"width:{iconSize}px;height:{iconSize}px" }]
        };
    }

    static string FormatTransferBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    void OpenTransferDirectory()
    {
        try
        {
            Directory.CreateDirectory(mobile.DownloadDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", mobile.DownloadDir) { UseShellExecute = true });
        }
        catch { }
    }

    void PickAndSendFilesToMobile()
    {
        var targets = ActiveTargetDeviceIds();
        _ = Task.Run(() =>
        {
            var files = Mobile.PcControlService.PickMultipleFiles();
            if (files.Length > 0) mobile.OfferPcFiles(files, "file", targets);
        });
    }

    void PickAndSendImagesToMobile()
    {
        var targets = ActiveTargetDeviceIds();
        _ = Task.Run(() =>
        {
            var files = Mobile.PcControlService.PickMultipleImages();
            if (files.Length > 0) mobile.OfferPcFiles(files, "photo", targets);
        });
    }

    void SendScreenshotToMobile()
    {
        var targets = ActiveTargetDeviceIds();
        _ = Task.Run(() => mobile.CaptureAndSendScreenToMobile(targets));
    }

    void SendQuickTextToMobile()
    {
        string text = transferDraft.Trim();
        if (string.IsNullOrEmpty(text)) return;
        var targets = ActiveTargetDeviceIds();
        transferDraft = "";
        transferNeedStickBottom = true;
        mobile.SendTextToMobile(text, targets);
        Invalidate();
    }

    Div DockSvgIcon(string svgPath, string color, int size = 20)
    {
        string key = $"dock:{svgPath}:{color}";
        if (!FileSvgCache.TryGetValue(key, out var doc))
        {
            string raw = $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24'>{svgPath.Replace("COLOR", color)}</svg>";
            FileSvgCache[key] = doc = AwAUI.Svg.SvgDocument.Parse(raw);
        }
        return new Div { Class = "center", Style = $"width:{size}px;height:{size}px", Children = [new Svg(doc) { Style = $"width:{size}px;height:{size}px" }] };
    }

    readonly record struct TransferPreview(string Id, string Name, string Direction, string Source,
        long Size, long Timestamp, string LocalPath, string DeviceId, string DeviceName, Mobile.MobileHubServer.ActiveTransfer? Progress);

    static IEnumerable<TransferPreview> TransferRows(Mobile.MobileTransferItem[] history, Mobile.MobileHubServer.ActiveTransfer[] active)
    {
        // Pin live progress, cancellations, and temporary failures. Waiting offers already have a place in history.
        var live = active.Where(a => a.Status is "transferring" or "failed" or "canceled")
            .OrderBy(a => a.Status != "transferring")
            .Select(a => new TransferPreview(a.Id, a.Name, a.Direction, a.Source, a.Size, 0, a.LocalPath, a.DeviceId, a.DeviceName, a));
        var recent = history.Select(item => new TransferPreview(item.Id, item.Name, item.Direction, item.Source,
            item.Size, item.Timestamp, item.LocalPath, item.DeviceId, item.DeviceName, active.FirstOrDefault(a => a.Id == item.Id && a.Status == "waiting")));
        return live.Concat(recent).DistinctBy(row => row.Id);
    }

    static string TransferTime(long timestamp, bool compact = false)
    {
        if (timestamp <= 0 || timestamp > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return "—";
        var local = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).LocalDateTime;
        if (!compact) return local.ToString("MM/dd HH:mm");
        return local.ToString(local.Date == DateTime.Today ? "HH:mm" : "MM/dd");
    }

    Div TransferHubView(bool standalone)
    {
        var all = mobile.RecentTransfers;
        var merged = TransferRows(all, mobile.ActiveTransfers).ToArray();
        if (selectedTransferIds.Count > 0)
        {
            var validIds = new HashSet<string>(merged.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            selectedTransferIds.RemoveWhere(id => !validIds.Contains(id));
        }
        var clipHistory = clipboard.Entries
            .OrderByDescending(e => e.LastSeenAt)
            .Take(5)
            .ToArray();
        var latestClip = clipHistory.Length > 0 ? clipHistory[0] : null;
        var known = mobile.KnownDevices;
        var online = mobile.OnlineDevices;
        SyncTargetSelection(online);
        if (!string.IsNullOrEmpty(transferDeviceFilter) && !known.Any(d => d.Id.Equals(transferDeviceFilter, StringComparison.OrdinalIgnoreCase)))
            transferDeviceFilter = "";

        var deviceScoped = string.IsNullOrEmpty(transferDeviceFilter)
            ? merged
            : merged.Where(x => string.Equals(x.DeviceId, transferDeviceFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        int imgCount = deviceScoped.Count(x => x.Source != "text" && Mobile.ThumbnailCache.IsImageFile(x.Name, x.Source));
        int textCount = deviceScoped.Count(x => x.Source == "text");
        int fileCount = deviceScoped.Length - imgCount - textCount;

        var filtered = deviceScoped.Where(x =>
            (transferFilter == 0 ||
             (transferFilter == 1 && x.Source != "text" && Mobile.ThumbnailCache.IsImageFile(x.Name, x.Source)) ||
             (transferFilter == 2 && x.Source != "text" && !Mobile.ThumbnailCache.IsImageFile(x.Name, x.Source)) ||
             (transferFilter == 3 && x.Source == "text")) &&
            (string.IsNullOrWhiteSpace(transferQuery) || x.Name.Contains(transferQuery.Trim(), StringComparison.OrdinalIgnoreCase))).ToArray();

        string topId = filtered.Length > 0 ? filtered[0].Id : "";
        if (topId != transferLastTopId)
        {
            bool nearBottom = transferLastTopId == "" || (transferScroll.MaxOffset.Y - transferScroll.OffsetY < 100);
            transferLastTopId = topId;
            if (nearBottom) transferNeedStickBottom = true;
        }

        // 1. Single-line Clipboard Capsule Card (unified with ClipboardService)
        string clipTagText = latestClip == null
            ? "跨端剪贴板"
            : latestClip.IsPhone
                ? (string.IsNullOrWhiteSpace(latestClip.DeviceName) ? "手机剪贴板" : $"{latestClip.DeviceName} 剪贴板")
                : latestClip.IsImage ? "电脑图片" : "电脑剪贴板";
        string FormatCapsulePreview(Clipboard.ClipboardEntry e) => e.IsImage
            ? (e.ImageWidth > 0 && e.ImageHeight > 0 ? $"[图片 {e.ImageWidth}×{e.ImageHeight}] {e.Preview}" : $"[图片] {e.Preview}")
            : e.Preview;
        string clipPreviewText = latestClip == null
            ? "复制文字、截图或手机推送后，这里会实时同步最近 5 条剪贴板"
            : FormatCapsulePreview(latestClip);
        int selectedCount = selectedTargetDeviceIds.Count;
        string clipPushLabel = online.Length >= 2 && selectedCount > 1 ? $"推送 ({selectedCount}台)" : "推送";
        Div? MiniClipThumb(Clipboard.ClipboardEntry entry)
        {
            if (!entry.IsImage) return null;
            var thumb = TryGetClipThumb(entry);
            Node inner = thumb != null
                ? new Image { Source = thumb, Width = 38, Height = 26, Alt = entry.Preview }
                : Art("Clipboard", 14, DarkMode ? "#60a5fa" : Blue);
            return Click("center clipMiniThumb", () => OpenClipboardPreview(entry), inner);
        }

        var clipRow = Box("row clipRow",
            Box("center clipTag" + (latestClip?.IsPhone == true ? " phone" : ""), T(clipTagText)));
        if (latestClip != null && MiniClipThumb(latestClip) is { } latestThumb)
            clipRow.Children.Add(latestThumb);
        clipRow.Children.Add(Click("row grow", () => Change(() => showClipDrawer = !showClipDrawer),
            T(clipPreviewText, "grow clipPreview" + (latestClip == null ? " dim" : ""))));
        if (clipHistory.Length > 1 || clipboard.TotalCount > 1)
            clipRow.Children.Add(Click("center clipBtn", () => Change(() => showClipDrawer = !showClipDrawer), T(showClipDrawer ? "收起" : $"历史 {clipHistory.Length}")));
        if (latestClip != null)
            clipRow.Children.Add(Click("center clipBtn", () => CopyClipboardEntry(latestClip), T("复制")));
        clipRow.Children.Add(Click("center sendPill", () =>
        {
            if (latestClip != null) SendClipboardEntryToPhone(latestClip);
            else mobile.PushPcClipboardToMobile(ActiveTargetDeviceIds());
        }, T(clipPushLabel)));
        var clipCard = Box("card col clipCapsule", clipRow);
        if (showClipDrawer && clipHistory.Length > 0)
        {
            var drawer = Box("col clipDrawer");
            foreach (var cItem in clipHistory)
            {
                string oneLine = FormatCapsulePreview(cItem);
                string srcTag = cItem.IsPhone
                    ? (string.IsNullOrWhiteSpace(cItem.DeviceName) ? "手机" : cItem.DeviceName)
                    : cItem.IsImage ? "电脑·图片" : "电脑";
                var itemRow = Box("row clipItem",
                    Box("center clipTag" + (cItem.IsPhone ? " phone" : ""), T(srcTag)));
                if (MiniClipThumb(cItem) is { } miniThumb)
                    itemRow.Children.Add(miniThumb);
                itemRow.Children.Add(T(oneLine, "grow clipPreview"));
                itemRow.Children.Add(Click("center copyChip", () => CopyClipboardEntry(cItem), T("复制")));
                itemRow.Children.Add(Click("center copyChip", () => SendClipboardEntryToPhone(cItem), T("发手机")));
                drawer.Children.Add(itemRow);
            }
            drawer.Children.Add(Box("row clipDrawerFoot",
                T($"共 {clipboard.TotalCount} 条本地剪切板记录", "note dim"),
                Space(),
                Click("row link", () => Go(10), T("打开剪切板管理 →", "note"))));
            clipCard.Children.Add(drawer);
        }

        // 2. Action Dock (4 tiles) + Multi-Phone Target Row + Quick Text/URL Input Card
        string purpleFg = DarkMode ? "#c4b5fd" : "#6d28d9";
        string blueFg = DarkMode ? "#60a5fa" : "#1a60fa";
        string mintFg = DarkMode ? "#2dd4bf" : "#009e81";
        string amberFg = DarkMode ? "#fbbf24" : "#d97706";
        var dock = Box("row transferDock",
            Click("col center dockTile", PickAndSendImagesToMobile,
                DockSvgIcon("<rect x='3' y='3' width='18' height='18' rx='3' fill='none' stroke='COLOR' stroke-width='2'/><circle cx='8.5' cy='8.5' r='1.7' fill='COLOR'/><path d='M21 16l-5-5-6 6-2-2-5 5' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>", purpleFg),
                T("发图片")),
            Click("col center dockTile", PickAndSendFilesToMobile,
                DockSvgIcon("<path d='M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>", blueFg),
                T("发文件")),
            Click("col center dockTile", SendScreenshotToMobile,
                DockSvgIcon("<path d='M23 19a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4l2-3h6l2 3h4a2 2 0 0 1 2 2z' fill='none' stroke='COLOR' stroke-width='2'/><circle cx='12' cy='13' r='4' fill='none' stroke='COLOR' stroke-width='2'/>", mintFg),
                T("发截图")),
            Click("col center dockTile", OpenTransferDirectory,
                DockSvgIcon("<path d='M3 7v10a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-6l-2-2H5a2 2 0 0 0-2 2z' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/><path d='M12 11v5M9.5 13.5L12 16l2.5-2.5' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>", amberFg),
                T("接收目录")));

        string composePlaceholder = "快捷发文本 / 链接到手机…";
        if (online.Length >= 2)
        {
            if (selectedCount >= online.Length) composePlaceholder = $"快捷发文本 / 链接到全部在线手机 ({online.Length}台)…";
            else if (selectedCount == 1)
            {
                var single = online.FirstOrDefault(d => selectedTargetDeviceIds.Contains(d.Id));
                composePlaceholder = $"快捷发文本 / 链接到 {single?.Name ?? "已选手机"}…";
            }
            else if (selectedCount > 1) composePlaceholder = $"快捷发文本 / 链接到已选 {selectedCount} 台手机…";
        }

        var composeInput = new TextBox
        {
            Key = "transfer-compose",
            Text = transferDraft,
            Watermark = composePlaceholder,
            TextChanged = v => transferDraft = v,
            Style = FieldStyle("flex:1;height:36px;font-size:14px;border-radius:10px")
        };
        var composerRow = Box("row composerRow",
            composeInput,
            Click("center sendPill", SendQuickTextToMobile, T(online.Length >= 2 && selectedCount > 1 ? $"发送 ({selectedCount})" : "发送")));
        composerRow.OnKeyDownCapture = e =>
        {
            if (e.Key == "Enter") { e.PreventDefault(); SendQuickTextToMobile(); }
        };
        var composerCard = Box("card col transferComposer");
        if (online.Length >= 2)
        {
            var targetRow = Box("row targetRow", T("发送目标：", "small dim"));
            foreach (var dev in online)
            {
                bool activeTarget = selectedTargetDeviceIds.Contains(dev.Id);
                string devId = dev.Id;
                targetRow.Children.Add(Click("row center targetChip" + (activeTarget ? " active" : ""), () => Change(() =>
                {
                    if (selectedTargetDeviceIds.Contains(devId))
                    {
                        if (selectedTargetDeviceIds.Count > 1) selectedTargetDeviceIds.Remove(devId);
                    }
                    else
                    {
                        selectedTargetDeviceIds.Add(devId);
                    }
                    if (selectedTargetDeviceIds.Count == 1) lastSelectedTargetId = selectedTargetDeviceIds.First();
                }), T((activeTarget ? "✓ " : "") + dev.Name)));
            }
            bool allSelected = selectedTargetDeviceIds.Count == online.Length;
            targetRow.Children.Add(Click("row center targetChip" + (allSelected ? " allActive" : ""), () => Change(() =>
            {
                selectedTargetDeviceIds.Clear();
                foreach (var d in online) selectedTargetDeviceIds.Add(d.Id);
            }), T($"全部在线 ({online.Length}台)")));
            composerCard.Children.Add(targetRow);
        }
        composerCard.Children.Add(dock);
        composerCard.Children.Add(composerRow);

        // 3. Bidirectional Virtual Scrolling Chat Stream Card (方案 A · 无分页，向上滚动加载更早记录)
        var streamCard = Box("col card pad grow chatStreamCard");
        var headerRow = Box("row sectionTitle");
        if (!standalone)
        {
            headerRow.Children.Add(Click("row link", () => Change(() => showTransferHistory = false), Art("ArrowLeft", 16, ThemeBlue), T("返回声音桥接")));
            headerRow.Children.Add(new Div { Style = "width:10px" });
        }
        headerRow.Children.Add(T("跨端传输助手", "h2"));
        headerRow.Children.Add(new Div { Style = "width:8px" });
        headerRow.Children.Add(T($"{all.Length}/100 · 手机 {mobile.ConnectedCount} 台在线", "small dim"));
        headerRow.Children.Add(Space());
        if (merged.Length > 0 || transferSelectMode)
        {
            headerRow.Children.Add(Click("center clipBtn", () => Change(() =>
            {
                if (transferSelectMode) ExitTransferSelectMode();
                else { transferSelectMode = true; transferContextMenuId = null; }
            }), T(transferSelectMode ? "取消多选" : "多选")));
            headerRow.Children.Add(new Div { Style = "width:8px" });
        }
        if (!transferNeedStickBottom && transferScroll.MaxOffset.Y - transferScroll.OffsetY > 140)
        {
            headerRow.Children.Add(Click("center copyChip", () =>
            {
                transferNeedStickBottom = true;
                Invalidate();
            }, T("↓ 回到底部")));
            headerRow.Children.Add(new Div { Style = "width:8px" });
        }
        headerRow.Children.Add(new TextBox
        {
            Key = "transfer-search",
            Text = transferQuery,
            Watermark = "搜索消息或文件名…",
            TextChanged = v => Change(() => { transferQuery = v; ResetTransferScroll(); }),
            Style = FieldStyle("width:200px;height:32px;font-size:13px;border-radius:9px")
        });
        Div FilterChip(int mode, string label) => Click(
            "row center filterChip" + (transferFilter == mode ? " active" : ""),
            () => Change(() => { transferFilter = mode; ResetTransferScroll(); }),
            T(label));
        streamCard.Children.Add(headerRow);
        if (known.Length >= 2 || online.Length >= 2)
        {
            var deviceBar = Box("row deviceBar");
            deviceBar.Children.Add(Click(
                "row center devicePill" + (string.IsNullOrEmpty(transferDeviceFilter) ? " active" : ""),
                () => Change(() => { transferDeviceFilter = ""; ResetTransferScroll(); }),
                T($"全部设备 ({online.Length} 在线)")));
            foreach (var dev in known)
            {
                bool activeDev = string.Equals(transferDeviceFilter, dev.Id, StringComparison.OrdinalIgnoreCase);
                string devId = dev.Id;
                bool isOnline = dev.Online;
                deviceBar.Children.Add(Click(
                    "row center devicePill" + (activeDev ? " active" : "") + (!isOnline ? " offline" : ""),
                    () => Change(() =>
                    {
                        transferDeviceFilter = devId;
                        if (isOnline)
                        {
                            selectedTargetDeviceIds.Clear();
                            selectedTargetDeviceIds.Add(devId);
                            lastSelectedTargetId = devId;
                        }
                        ResetTransferScroll();
                    }),
                    Box("devDot" + (isOnline ? " on" : " off")),
                    T(isOnline ? dev.Name : $"{dev.Name} (离线)")));
            }
            streamCard.Children.Add(deviceBar);
        }
        streamCard.Children.Add(Box("row sessionFilter",
            FilterChip(0, $"全部 ({deviceScoped.Length})"),
            FilterChip(1, $"图片 ({imgCount})"),
            FilterChip(2, $"文件 ({fileCount})"),
            FilterChip(3, $"文字 ({textCount})")));

        if (transferSelectMode)
        {
            var selectedHistoryItems = all.Where(x => selectedTransferIds.Contains(x.Id)).ToArray();
            int selCount = selectedHistoryItems.Length;
            int selLocalCount = CountDistinctLocalFiles(selectedHistoryItems);
            bool allFilteredSelected = filtered.Length > 0 && filtered.All(x => selectedTransferIds.Contains(x.Id));
            string[] selIds = [.. selectedHistoryItems.Select(x => x.Id)];
            var delRecBtn = selCount > 0
                ? Click("center clipBtn", () => ExecuteTransferDelete(selIds, deleteLocalFiles: false), T($"仅删除记录 ({selCount})"))
                : Box("center clipBtn disabled", T("仅删除记录"));
            var delFileBtn = selLocalCount > 0
                ? Click("center dangerPill", () => PromptDeleteTransfersWithFiles(selIds), T($"删除含本地文件 ({selLocalCount})"))
                : Box("center dangerPill disabled", T("删除含本地文件"));
            streamCard.Children.Add(Box("row multiSelectBar",
                T($"已选 {selCount} 条", "bold small"),
                Click("row link", () => Change(() =>
                {
                    if (allFilteredSelected)
                    {
                        foreach (var f in filtered) selectedTransferIds.Remove(f.Id);
                    }
                    else
                    {
                        foreach (var f in filtered) selectedTransferIds.Add(f.Id);
                    }
                }), T(allFilteredSelected ? "取消全选" : $"全选当前 ({filtered.Length})", "small")),
                Space(),
                delRecBtn,
                delFileBtn,
                Click("center clipBtn", () => Change(ExitTransferSelectMode), T("完成"))));
        }

        if (filtered.Length == 0)
        {
            streamCard.Children.Add(Box("col center grow gap",
                T(deviceScoped.Length == 0 ? "暂无跨端传输消息" : "没有匹配的内容", "h2"),
                T(deviceScoped.Length == 0 ? "在下方点击发图片/发文件/发截图，或输入文字直接推送给手机。" : "试试清空搜索关键词或切换分类筛选。", "dim")));
        }
        else
        {
            // Chronological virtualized feed: index 0 = summary header, 1..N = oldest..newest
            var feedItems = new object[filtered.Length + 1];
            feedItems[0] = $"已加载全部 {filtered.Length} 条记录（本地保留最近 100 条）";
            for (int k = 0; k < filtered.Length; k++)
                feedItems[k + 1] = filtered[filtered.Length - 1 - k];

            transferScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
            transferScroll.ScrollbarThumbColor = DarkMode
                ? AwAUI.Color.FromRgba(128, 128, 138, 135)
                : AwAUI.Color.FromRgba(140, 168, 210, 145);

            var repeater = new ItemsRepeater
            {
                Key = "transfer-repeater",
                Class = "vlist chatVList",
                ItemsSource = feedItems,
                ItemKey = obj => obj is string ? "__transfer_header__" : ((TransferPreview)obj!).Id,
                ItemHeight = null,
                EstimatedItemHeight = TransferRowEstimate,
                RowGap = 8,
                Overscan = 6,
                ScrollController = transferScroll,
                Style = "flex:1;min-height:0;width:100%",
                ItemTemplate = obj =>
                {
                    if (obj is string headerText)
                        return Box("row center chatLoadHint", T(headerText));

                    var item = (TransferPreview)obj!;
                    bool fromPc = item.Direction == "pc_to_phone";
                    var progress = item.Progress;
                    string who = !string.IsNullOrWhiteSpace(item.DeviceName)
                        ? (fromPc ? $"发给 {item.DeviceName}" : $"{item.DeviceName} 发来")
                        : (fromPc ? "电脑发出" : "手机发来");
                    string statusText = progress?.Status switch
                    {
                        "transferring" => $"{(fromPc ? "正在发送" : "正在接收")} {(int)Math.Round(progress.Fraction * 100)}% · {(progress.BytesPerSec >= 1024 * 1024 ? $"{progress.BytesPerSec / (1024 * 1024):0.0} MB/s" : $"{progress.BytesPerSec / 1024:0} KB/s")}",
                        "waiting" => "等待手机接收…",
                        "canceled" => "已取消",
                        "failed" => fromPc ? "发送失败" : "接收失败",
                        _ => TransferTime(item.Timestamp)
                    };

                    bool isSelected = transferSelectMode && selectedTransferIds.Contains(item.Id);
                    string itemId = item.Id;

                    Div bubble;
                    if (item.Source == "text")
                    {
                        bool isUrl = item.Name.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || item.Name.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                        var acts = Box("row chatActions");
                        if (!transferSelectMode)
                        {
                            string linkClass = fromPc ? "row chatLinkLight" : "row link";
                            acts.Children.Add(Click(linkClass, () =>
                            {
                                mobile.CopyTextToPcClipboard(item.Name);
                                ShowTransferToast("已复制到系统剪贴板");
                            }, T("复制", "small")));
                            if (isUrl) acts.Children.Add(Click(linkClass, () => Mobile.PcControlService.OpenUrl(item.Name), T("打开", "small")));
                            if (fromPc) acts.Children.Add(Click(linkClass, () =>
                            {
                                if (mobile.OnlineDevices.Length == 0) { ShowTransferToast("暂无在线手机，无法重发", ToastLevel.Warn); return; }
                                mobile.SendTextToMobile(item.Name, ActiveTargetDeviceIds());
                                ShowTransferToast("已重新发送");
                            }, T("重发", "small")));
                        }
                        bubble = Box("row chatBubble" + (fromPc ? " meText" : "") + (isSelected ? " selected" : ""),
                            T(item.Name, transferSelectMode ? "chatText" : "chatText selectable"),
                            acts);
                    }
                    else
                    {
                        var spec = ResolveFileType(item.Name, item.Source);
                        bool exists = !string.IsNullOrEmpty(item.LocalPath) && File.Exists(item.LocalPath);
                        bool canPreviewImage = !transferSelectMode && exists && Mobile.ThumbnailCache.IsImageFile(item.Name, item.Source);
                        var infoCol = Box("col chatFileInfo",
                            T(item.Name, transferSelectMode || canPreviewImage ? "chatFileName" : "chatFileName selectable"),
                            T($"{spec.Tag} · {FormatTransferBytes(item.Size)}", "small dim"));
                        if (progress is { Status: "transferring" })
                        {
                            int pct = (int)Math.Round(progress.Fraction * 100);
                            infoCol.Children.Add(Box("transferTrack", new Div { Style = $"width:{pct}%;height:100%;background:{ThemeBlue};border-radius:2px" }));
                        }
                        var acts = Box("row chatActions");
                        bool canCancel = progress?.Status is "waiting" or "transferring";
                        if (!transferSelectMode)
                        {
                            if (canCancel)
                            {
                                if (exists)
                                {
                                    acts.Children.Add(Click("row link", () => CopyTransferFileToClipboard(item.LocalPath, item.Name, item.Source), T("复制", "small")));
                                    acts.Children.Add(Click("row link", () =>
                                    {
                                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.LocalPath) { UseShellExecute = true }); }
                                        catch { }
                                    }, T("打开", "small")));
                                    acts.Children.Add(Click("row link", () =>
                                    {
                                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{item.LocalPath}\"") { UseShellExecute = true }); }
                                        catch { }
                                    }, T("查看", "small")));
                                }
                                acts.Children.Add(Click("row link error", () => mobile.CancelTransfer(item.Id), T("取消", "small")));
                            }
                            else if (exists)
                            {
                                acts.Children.Add(Click("row link", () => CopyTransferFileToClipboard(item.LocalPath, item.Name, item.Source), T("复制", "small")));
                                acts.Children.Add(Click("row link", () =>
                                {
                                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.LocalPath) { UseShellExecute = true }); }
                                    catch { }
                                }, T("打开", "small")));
                                acts.Children.Add(Click("row link", () =>
                                {
                                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{item.LocalPath}\"") { UseShellExecute = true }); }
                                    catch { }
                                }, T("查看", "small")));
                                acts.Children.Add(Click("row link", () => mobile.OfferPcFile(item.LocalPath, item.Source, ActiveTargetDeviceIds()), T(fromPc ? "重发" : "发手机", "small")));
                            }
                            else if (progress == null)
                            {
                                acts.Children.Add(T("本地已移走", "small dim"));
                            }
                        }
                        else if (!exists && progress == null)
                        {
                            acts.Children.Add(T("本地已移走", "small dim"));
                        }
                        var badge = FileBadge(item.Name, item.Source, 36, item.Id, item.LocalPath);
                        if (canPreviewImage)
                        {
                            string imgPath = item.LocalPath;
                            string imgName = item.Name;
                            long imgSize = item.Size;
                            long imgTs = item.Timestamp;
                            string imgSrc = item.Source;
                            bubble = Box("row chatFileBody chatBubble" + (fromPc ? " meCard" : "") + (isSelected ? " selected" : ""),
                                Click("row chatImgPreviewArea", () => OpenFileImagePreview(imgPath, imgName, imgSize, imgTs, imgSrc),
                                    badge,
                                    infoCol),
                                acts);
                        }
                        else
                        {
                            bubble = Box("row chatFileBody chatBubble" + (fromPc ? " meCard" : "") + (isSelected ? " selected" : ""),
                                badge,
                                infoCol,
                                acts);
                        }
                    }

                    bubble.OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Right) return;
                        e.PreventDefault();
                        e.StopPropagation();
                        OpenTransferContextMenu(itemId, e.Position.X, e.Position.Y);
                    };

                    var rowNode = Box("col chatRow " + (fromPc ? "me" : "peer") + (transferSelectMode ? " grow" : ""),
                        Box("row chatMeta", T($"{who} · {statusText}", progress?.Status == "failed" ? "error" : "")),
                        bubble);

                    if (transferSelectMode)
                    {
                        var selectWrap = Box("row click chatSelectRow" + (isSelected ? " selected" : ""),
                            Box("center pickerCheck" + (isSelected ? " checked" : ""), T(isSelected ? "✓" : "")),
                            rowNode);
                        selectWrap.OnClick = e => { e.StopPropagation(); Change(() => ToggleTransferSelected(itemId)); };
                        selectWrap.OnPointerDown = e =>
                        {
                            if (e.Button != PointerButtons.Right) return;
                            e.PreventDefault();
                            e.StopPropagation();
                            OpenTransferContextMenu(itemId, e.Position.X, e.Position.Y);
                        };
                        return selectWrap;
                    }
                    return rowNode;
                }
            };
            streamCard.Children.Add(repeater);

            if (transferNeedStickBottom && !transferStickScheduled && !verify)
            {
                transferStickScheduled = true;
                _ = Task.Delay(45).ContinueWith(_ => post(() =>
                {
                    if (transferScroll.MaxOffset.Y > 0)
                        transferScroll.JumpTo(0, transferScroll.MaxOffset.Y);
                    transferNeedStickBottom = false;
                    transferStickScheduled = false;
                    Invalidate();
                }));
            }
        }

        var rootCol = Box("col grow gap");
        if (HasPasteModal)
        {
            bool isSingleImage = pendingPastePng != null ||
                (pendingPasteFiles is { Count: 1 } && Mobile.ThumbnailCache.IsImageFile(pendingPasteFiles[0]));
            bool showMultiDevs = online.Length >= 2;
            int chosenDevCount = online.Count(d => pasteSelectedDeviceIds.Contains(d.Id));

            string modalTitle;
            string sendBtnText;
            if (pendingPastePng != null)
            {
                modalTitle = showMultiDevs ? "发送剪贴板图片到哪台手机？" : "确认发送剪贴板图片到手机？";
                sendBtnText = showMultiDevs ? $"发送到已选 ({chosenDevCount}台)" : "发送图片 (Enter)";
            }
            else if (isSingleImage)
            {
                modalTitle = showMultiDevs ? "发送图片到哪台手机？" : "确认发送图片到手机？";
                sendBtnText = showMultiDevs ? $"发送到已选 ({chosenDevCount}台)" : "发送图片 (Enter)";
            }
            else
            {
                int fc = pendingPasteFiles?.Count ?? 0;
                modalTitle = showMultiDevs ? $"发送 {fc} 个文件到哪台手机？" : $"确认发送 {fc} 个文件到手机？";
                sendBtnText = showMultiDevs ? $"发送到已选 ({chosenDevCount}台)" : $"发送 {fc} 个文件 (Enter)";
            }

            var pasteCard = Box("card col pickerModal",
                Box("row pickerHeader",
                    T(modalTitle, "h2"),
                    Box("center pickerTag", T("Ctrl + V 快捷粘贴")),
                    Space(),
                    ModalCloseButton(() => Change(ClearPasteModal))));

            if (isSingleImage)
            {
                string imgName = pendingPastePng != null ? pendingPastePngName : Path.GetFileName(pendingPasteFiles![0]);
                long imgSize = pendingPastePng != null ? pendingPastePng.Length : (File.Exists(pendingPasteFiles![0]) ? new FileInfo(pendingPasteFiles[0]).Length : 0);
                string subLine = pendingPastePng != null && pendingPastePngW > 0 && pendingPastePngH > 0
                    ? $"剪贴板图片 · {pendingPastePngW} × {pendingPastePngH} · {FormatTransferBytes(imgSize)}"
                    : $"图片 · {FormatTransferBytes(imgSize)}";
                Node previewBox = pendingPastePreview != null
                    ? new Div
                    {
                        Class = "center pasteImgThumb",
                        Children = [new Image { Source = pendingPastePreview, Width = 112, Height = 72, Alt = imgName }]
                    }
                    : FileBadge(imgName, "photo", 64);
                pasteCard.Children.Add(Box("row pastePreviewBox",
                    previewBox,
                    Box("col chatFileInfo",
                        T(imgName, "chatFileName selectable"),
                        T(subLine, "small dim"),
                        T("将保存至手机 Download/MobileHub 目录", "note dim"))));
            }
            else if (pendingPasteFiles is { Count: > 0 } pFiles)
            {
                var fileList = Box("col pickerDevList");
                int shown = Math.Min(pFiles.Count, 5);
                for (int fi = 0; fi < shown; fi++)
                {
                    string fPath = pFiles[fi];
                    string fName = Path.GetFileName(fPath);
                    long fSize = 0;
                    try { fSize = new FileInfo(fPath).Length; } catch { }
                    var spec = ResolveFileType(fName);
                    string rmPath = fPath;
                    var row = Box("row pickerFileBox",
                        FileBadge(fName, Mobile.ThumbnailCache.IsImageFile(fName) ? "photo" : "file", 34, "paste_" + fPath.GetHashCode(), fPath),
                        Box("col chatFileInfo",
                            T(fName, "chatFileName"),
                            T($"{spec.Tag} · {FormatTransferBytes(fSize)}", "small dim")));
                    if (pFiles.Count > 1)
                    {
                        row.Children.Add(Click("center pasteRemoveBtn", () => Change(() =>
                        {
                            pendingPasteFiles?.Remove(rmPath);
                            if (pendingPasteFiles == null || pendingPasteFiles.Count == 0) ClearPasteModal();
                        }), T("×")));
                    }
                    fileList.Children.Add(row);
                }
                if (pFiles.Count > shown)
                {
                    long totalBytes = 0;
                    foreach (var p in pFiles) { try { totalBytes += new FileInfo(p).Length; } catch { } }
                    fileList.Children.Add(T($"还有 {pFiles.Count - shown} 个文件未展开 · 共 {pFiles.Count} 个 ({FormatTransferBytes(totalBytes)})", "small dim"));
                }
                pasteCard.Children.Add(fileList);
            }

            if (showMultiDevs)
            {
                pasteCard.Children.Add(Box("col pickerDevList", [.. known.Select(dev =>
                {
                    bool isOnline = dev.Online;
                    bool isChecked = isOnline && pasteSelectedDeviceIds.Contains(dev.Id);
                    string devId = dev.Id;
                    var row = Box("row pickerDevRow" + (isChecked ? " selected" : "") + (!isOnline ? " offline" : ""),
                        Box("center pickerCheck" + (isChecked ? " checked" : ""), T(isChecked ? "✓" : "")),
                        Box("devDot" + (isOnline ? " on" : " off")),
                        T(dev.Name, "bold"),
                        T(isOnline ? (string.IsNullOrEmpty(dev.Ip) ? "已连接" : dev.Ip) : "设备离线", "small dim grow"),
                        T(isOnline ? "在线" : "离线", isOnline ? "small" : "small dim"));
                    if (isOnline)
                    {
                        row.OnTap = _ => Change(() =>
                        {
                            if (!pasteSelectedDeviceIds.Add(devId))
                                pasteSelectedDeviceIds.Remove(devId);
                        });
                    }
                    return (Node)row;
                })]));
            }

            Node leftFooter = showMultiDevs
                ? Click("row link", () => Change(() =>
                {
                    pasteSelectedDeviceIds.Clear();
                    foreach (var d in online) pasteSelectedDeviceIds.Add(d.Id);
                }), T($"全选在线设备 ({online.Length}台)"))
                : Box("row pasteTargetHint",
                    Box("devDot" + (online.Length > 0 ? " on" : " off")),
                    T(online.Length > 0 ? $"目标设备：{online[0].Name}" : "当前无手机在线（将等待手机连上后接收）", "small dim"));

            pasteCard.Children.Add(Box("row pickerFooter",
                leftFooter,
                Space(),
                Click("center clipBtn", () => Change(ClearPasteModal), T("取消 (Esc)")),
                Click("center sendPill", ConfirmPasteSend, T(sendBtnText))));
            rootCol.Children.Add(pasteCard);
        }
        else if (pendingRightClickPaths is { Length: > 0 } rcPaths)
        {
            long totalSize = 0;
            foreach (var p in rcPaths)
            {
                try { totalSize += new FileInfo(p).Length; } catch { }
            }
            string firstFile = Path.GetFileName(rcPaths[0]);
            string summaryText = rcPaths.Length == 1
                ? $"{firstFile} ({FormatTransferBytes(totalSize)})"
                : $"{firstFile} 等 {rcPaths.Length} 个文件 · 共 {FormatTransferBytes(totalSize)}";

            var pickerCard = Box("card col pickerModal",
                Box("row pickerHeader",
                    T("发送到哪台手机？", "h2"),
                    Box("center pickerTag", T("Windows 右键菜单")),
                    Space(),
                    ModalCloseButton(() => Change(() => pendingRightClickPaths = null))),
                Box("row pickerFileBox",
                    FileBadge(firstFile, Mobile.ThumbnailCache.IsImageFile(firstFile) ? "photo" : "file", 28),
                    T(summaryText, "bold grow")),
                Box("col pickerDevList", [.. known.Select(dev =>
                {
                    bool isOnline = dev.Online;
                    bool isChecked = isOnline && modalSelectedDeviceIds.Contains(dev.Id);
                    string devId = dev.Id;
                    var row = Box("row pickerDevRow" + (isChecked ? " selected" : "") + (!isOnline ? " offline" : ""),
                        Box("center pickerCheck" + (isChecked ? " checked" : ""), T(isChecked ? "✓" : "")),
                        Box("devDot" + (isOnline ? " on" : " off")),
                        T(dev.Name, "bold"),
                        T(isOnline ? (string.IsNullOrEmpty(dev.Ip) ? "已连接" : dev.Ip) : "设备离线", "small dim grow"),
                        T(isOnline ? "在线" : "离线", isOnline ? "small" : "small dim"));
                    if (isOnline)
                    {
                        row.OnTap = _ => Change(() =>
                        {
                            if (!modalSelectedDeviceIds.Add(devId))
                                modalSelectedDeviceIds.Remove(devId);
                        });
                    }
                    return (Node)row;
                })]),
                Box("row pickerFooter",
                    Click("row link", () => Change(() =>
                    {
                        modalSelectedDeviceIds.Clear();
                        foreach (var d in online) modalSelectedDeviceIds.Add(d.Id);
                    }), T($"全选在线设备 ({online.Length}台)")),
                    Space(),
                    Click("center clipBtn", () => Change(() => pendingRightClickPaths = null), T("取消")),
                    Click("center sendPill", () =>
                    {
                        var chosen = online.Where(d => modalSelectedDeviceIds.Contains(d.Id)).Select(d => d.Id).ToArray();
                        if (chosen.Length == 0) return;
                        if (chosen.Length == 1) lastSelectedTargetId = chosen[0];
                        var sendList = rcPaths;
                        pendingRightClickPaths = null;
                        transferNeedStickBottom = true;
                        bool allImages = sendList.All(p => Mobile.ThumbnailCache.IsImageFile(p));
                        mobile.OfferPcFiles(sendList, allImages ? "photo" : "file", chosen);
                        Invalidate();
                    }, T($"发送到已选 ({online.Count(d => modalSelectedDeviceIds.Contains(d.Id))}台)"))));
            rootCol.Children.Add(pickerCard);
        }
        rootCol.Children.Add(streamCard);
        rootCol.Children.Add(clipCard);
        rootCol.Children.Add(composerCard);
        return rootCol;
    }

    Div Bridge() => showTransferHistory
        ? TransferHubView(standalone: false)
        : Box("col grow gap", Audio(), Box("row stretch grow gap", Box("col grow", Settings()), Box("col sideBridge", VoiceSourcesCard())));
}
