using AwAUI.Controls;
using AwAUI.Platform;
using AwAUI.UI;
using DeskHub.Mobile;
using DeskHub.RemotePc;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    readonly ScrollController remotePcScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };

    bool showRemotePcPairModal;
    bool remotePcPairCloud;
    string remotePcPairMatchCode = "";
    string remotePcPairHostId = "";
    string remotePcPairIp = "";
    string remotePcPairPort = "8765";
    string remotePcPairPin = "";
    bool remotePcPairing;

    string? remotePcDeleteHostId;
    string remotePcDeleteHostName = "";

    bool HasRemotePcModal => showRemotePcPairModal || remotePcDeleteHostId != null;

    void CloseRemotePcModals()
    {
        if (remotePcPairing) return;
        showRemotePcPairModal = false;
        remotePcDeleteHostId = null;
        remotePcDeleteHostName = "";
    }

    void OnRemotePcNotified(string title, string message, ToastLevel level)
    {
        string text = string.IsNullOrWhiteSpace(title) ? message : $"{title}：{message}";
        ShowToast(text, level);
    }

    void OpenRemotePcPairModal(bool cloud, string hostId = "", string ip = "", int port = 8765)
    {
        showRemotePcPairModal = true;
        remotePcPairCloud = cloud;
        remotePcPairMatchCode = "";
        remotePcPairHostId = hostId;
        remotePcPairIp = ip;
        remotePcPairPort = (port > 0 ? port : 8765).ToString();
        remotePcPairPin = "";
        remotePcPairing = false;
        Invalidate();
    }

    bool TryApplyRemoteMatchCode(string raw, bool notifyOnSuccess = false)
    {
        if (!RemotePcService.TryParseMatchCode(raw, out var hostId, out var pin))
            return false;
        remotePcPairHostId = hostId;
        remotePcPairPin = pin;
        remotePcPairMatchCode = $"{hostId}-{pin}";
        if (notifyOnSuccess) ShowToast("已自动识别远程匹配码中的设备代码与 6 位 PIN");
        return true;
    }

    void PasteMatchCodeFromClipboard()
    {
        var (text, _, _) = PcControlService.ReadClipboard();
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowToast("剪贴板暂无文本内容", ToastLevel.Warn);
            return;
        }
        if (TryApplyRemoteMatchCode(text, notifyOnSuccess: true))
        {
            Invalidate();
            return;
        }
        remotePcPairMatchCode = text.Trim();
        ShowToast("未识别为「设备代码-6位PIN」格式，请核对后手动输入", ToastLevel.Warn);
        Invalidate();
    }

    void SubmitRemotePcPair()
    {
        if (remotePcPairing) return;

        if (remotePcPairCloud)
        {
            if (string.IsNullOrWhiteSpace(remotePcPairHostId) && !string.IsNullOrWhiteSpace(remotePcPairMatchCode))
                TryApplyRemoteMatchCode(remotePcPairMatchCode);
            else if (RemotePcService.TryParseMatchCode(remotePcPairHostId, out var parsedId, out var parsedPin))
            {
                remotePcPairHostId = parsedId;
                if (string.IsNullOrWhiteSpace(remotePcPairPin)) remotePcPairPin = parsedPin;
            }
        }

        string pin = remotePcPairPin.Trim();
        if (pin.Length != 6 || !pin.All(char.IsAsciiDigit))
        {
            ShowToast("请输入目标电脑上的 6 位数字配对码", ToastLevel.Warn);
            return;
        }

        if (remotePcPairCloud)
        {
            string hostId = remotePcPairHostId.Trim();
            if (hostId.Length == 0)
            {
                ShowToast("请输入目标电脑的设备代码（Host ID）或粘贴远程匹配码", ToastLevel.Warn);
                return;
            }
            remotePcPairing = true;
            Invalidate();
            _ = Task.Run(async () =>
            {
                var (ok, msg) = await remotePc.PairCloudAsync(hostId, pin);
                post(() =>
                {
                    remotePcPairing = false;
                    if (ok) showRemotePcPairModal = false;
                    ShowToast(msg, ok ? ToastLevel.Info : ToastLevel.Error);
                    Invalidate();
                });
            });
            return;
        }

        string ip = remotePcPairIp.Trim();
        if (ip.Length == 0)
        {
            ShowToast("请输入目标电脑的局域网 IP 地址", ToastLevel.Warn);
            return;
        }
        int port = int.TryParse(remotePcPairPort.Trim(), out int parsedPort) && parsedPort is > 0 and <= 65535 ? parsedPort : 8765;
        remotePcPairing = true;
        Invalidate();
        _ = Task.Run(async () =>
        {
            var (ok, msg) = await remotePc.PairLanAsync(ip, port, pin);
            post(() =>
            {
                remotePcPairing = false;
                if (ok) showRemotePcPairModal = false;
                ShowToast(msg, ok ? ToastLevel.Info : ToastLevel.Error);
                Invalidate();
            });
        });
    }

    void LaunchRemotePc(string hostId, string? modeOverride = null)
    {
        var (ok, msg) = remotePc.OpenRemoteDesktop(hostId, modeOverride);
        ShowToast(msg, ok ? ToastLevel.Info : ToastLevel.Error);
    }

    static string FormatRemoteQuality(string q) => q switch
    {
        "smooth" => "流畅",
        "balanced" => "均衡",
        "ultra_eco" => "省流超清",
        "original" => "原画",
        _ => "超清"
    };

    static string FormatRemoteCodec(string c) => c switch
    {
        "hevc" => "HEVC",
        "h264" => "H.264",
        "jpeg" => "JPEG",
        _ => "自动编码"
    };

    static string FormatRemoteLastTime(long ms)
    {
        if (ms <= 0) return "尚未连接";
        var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
        var now = DateTimeOffset.Now;
        if (dt.Date == now.Date) return $"今天 {dt:HH:mm}";
        if (dt.Date == now.Date.AddDays(-1)) return $"昨天 {dt:HH:mm}";
        return dt.ToString("MM/dd HH:mm");
    }

    Div RemotePcView()
    {
        var paired = remotePc.PairedHosts;
        var lanAll = remotePc.LanDiscovered;
        int onlineCount = remotePc.OnlinePairedCount;
        int activeCount = remotePc.ActiveSessionCount;

        string statusText = activeCount > 0
            ? $"运行中 {activeCount} 个会话 · 已配对 {paired.Length} 台"
            : paired.Length > 0
                ? $"已配对 {paired.Length} 台 · {onlineCount} 台在线"
                : "尚未配对远程电脑";
        string statusDot = activeCount > 0 || onlineCount > 0 ? Mint : "#94a3b8";

        var header = Box("row clipPageTop",
            T("远程电脑", "h2"),
            Box("row center clipStatusPill" + (activeCount == 0 && onlineCount == 0 ? " paused" : ""),
                Dot(statusDot),
                T(statusText)),
            Space());

        if (mobile.AllowRemoteControl)
        {
            string matchCode = remotePc.BuildLocalMatchCode();
            header.Children.Add(Click("row center rpcLocalPin", () =>
            {
                PcControlService.WriteClipboardText(matchCode);
                ShowToast($"已复制本机远程匹配码：{matchCode}");
            }, T("复制本机码")));
        }
        else
        {
            header.Children.Add(Click("row center rpcLocalPin warn", () => Change(() => deviceCategory = DevCatAccess),
                Dot("#f59e0b"),
                T("被控已关")));
        }

        header.Children.Add(Click("row center rpcRefreshBtn", () => Change(() => deviceCategory = DevCatAccess),
            Art("Settings", 14, ThemeInk),
            T("被控设置")));
        header.Children.Add(Click("row center rpcRefreshBtn", () => _ = remotePc.RefreshDiscoveryAsync(),
            Art("RefreshCw", 14, ThemeInk),
            T(remotePc.IsRefreshing ? "检测中…" : "刷新状态")));
        header.Children.Add(Click("row center aiNewBtn", () => OpenRemotePcPairModal(cloud: true),
            T("＋ 配对电脑")));

        var body = Box("col rpcBody");

        // ── Section 1: Paired Target PCs ────────────────────────────────────
        var pairedSection = Box("col rpcSection");
        var pairedHead = Box("row rpcSecHead",
            T("已配对的目标电脑", "bold"),
            T(paired.Length > 0 ? $"共 {paired.Length} 台" : "局域网直连 · UDP P2P · CloudHub 加密中继自动切换", "small dim"),
            Space());
        if (!string.IsNullOrWhiteSpace(remotePc.LastCloudError))
            pairedHead.Children.Add(T(remotePc.LastCloudError, "small error"));
        pairedSection.Children.Add(pairedHead);

        if (paired.Length == 0)
        {
            pairedSection.Children.Add(Box("col center rpcEmptyCard",
                Art("RemotePc", 34, DarkMode ? "#6c6c75" : "#8fb0df"),
                T("还没有配对其他电脑", "bold"),
                T("跨网远程电脑不会自动暴露。向对方获取「远程匹配码」即可配对，或开启局域网发现扫描同网段电脑。", "small dim rpcEmptyHint"),
                Click("row center aiNewBtn", () => OpenRemotePcPairModal(cloud: true), T("＋ 输入匹配码配对"))));
        }
        else
        {
            var hostList = Box("col rpcHostList");
            foreach (var h in paired)
                hostList.Children.Add(BuildPairedPcCard(h));
            pairedSection.Children.Add(hostList);
        }
        body.Children.Add(pairedSection);

        // ── Section 2: LAN Discovery Results (toggle lives solely in 连接与授权) ──
        bool lanDiscOn = remotePc.LanDiscoveryEnabled;
        var pairedIds = new HashSet<string>(paired.Select(x => x.HostId), StringComparer.OrdinalIgnoreCase);
        var lanUnpaired = lanDiscOn
            ? lanAll
                .Where(l => !pairedIds.Contains(l.HostId))
                .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

        bool cloudConfigured = mobile.RelayEnabled && !string.IsNullOrWhiteSpace(mobile.RelayUrl) && !string.IsNullOrWhiteSpace(mobile.RelayToken);
        var discSection = Box("col rpcSection");
        if (lanUnpaired.Length > 0)
        {
            discSection.Children.Add(Box("row rpcSecHead",
                T("局域网发现的电脑", "bold"),
                T($"{lanUnpaired.Length} 台未配对", "small dim"),
                Space()));
            var discList = Box("col rpcDiscList");
            foreach (var lan in lanUnpaired)
                discList.Children.Add(BuildDiscoveredLanRow(lan));
            discSection.Children.Add(discList);
        }

        var infoRow = Box("row rpcDiscEmpty",
            T(lanDiscOn ? "局域网发现已开启；关闭或管理被控权限请前往「连接与授权」。" : "局域网发现未开启；已配对电脑仍支持局域网直连。", "small dim grow"));
        if (!lanDiscOn)
            infoRow.Children.Add(Click("row link", () => Change(() => deviceCategory = DevCatAccess), T("去开启", "small")));
        infoRow.Children.Add(Click("row link", () => OpenRemotePcPairModal(cloud: true), T("远程匹配码配对", "small")));
        infoRow.Children.Add(Click("row link", () => OpenRemotePcPairModal(cloud: false), T("手动 IP 配对", "small")));
        if (!cloudConfigured)
            infoRow.Children.Add(Click("row link", () => Change(() => deviceCategory = DevCatCloud), T("配置 CloudHub →", "small")));
        discSection.Children.Add(infoRow);
        body.Children.Add(discSection);

        remotePcScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        remotePcScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 165)
            : AwAUI.Color.FromRgba(124, 156, 204, 175);

        var scroller = new ScrollViewer
        {
            Key = "rpc-scroll",
            VerticalScroll = true,
            HorizontalScroll = false,
            ScrollController = remotePcScroll,
            Style = "flex:1;min-height:0;width:100%",
            Content = body
        };

        return Box("card pad col grow clipPage", header, scroller);
    }

    Div BuildPairedPcCard(PairedPcHost host)
    {
        var lan = remotePc.FindLanHost(host.HostId);
        var cloud = remotePc.FindCloudHost(host.HostId);
        bool isOpen = remotePc.IsSessionOpen(host.HostId);
        string activeLabel = remotePc.ActiveTransportLabel(host.HostId);
        bool online = lan != null || cloud != null || isOpen;

        var badges = Box("row rpcBadges");
        if (isOpen && activeLabel.Length > 0)
            badges.Children.Add(Box("row center rpcPill live", Dot(Mint), T(activeLabel)));
        if (lan != null)
            badges.Children.Add(Box("center phoneBadge mint", T($"局域网 · {lan.Ip}")));
        else if (!string.IsNullOrWhiteSpace(host.LanIp))
            badges.Children.Add(Box("center phoneBadge gray", T($"IP {host.LanIp}")));
        if (cloud != null)
            badges.Children.Add(Box("center phoneBadge cloud", T("CloudHub 在线")));
        else if (host.SupportsWan)
            badges.Children.Add(Box("center phoneBadge gray", T("支持跨网")));
        if (!online)
            badges.Children.Add(Box("center phoneBadge gray", T("当前离线")));

        string meta = $"{FormatRemoteQuality(host.Quality)} · {host.Fps}fps · {FormatRemoteCodec(host.Codec)} · 上次连接 {FormatRemoteLastTime(host.LastConnectedAt)}";

        var actions = Box("row rpcHostActions");
        actions.Children.Add(Click(
            isOpen ? "row center rpcOpenBtn live" : "row center rpcOpenBtn",
            () => LaunchRemotePc(host.HostId),
            Art("RemotePc", 15, "#ffffff"),
            T(isOpen ? "前置窗口" : "远程桌面")));

        if (!isOpen && lan != null && cloud != null)
        {
            actions.Children.Add(Click("center clipBtn", () => LaunchRemotePc(host.HostId, "wan"), T("云端直连")));
        }

        actions.Children.Add(Click("center phoneDangerBtn", () => Change(() =>
        {
            remotePcDeleteHostId = host.HostId;
            remotePcDeleteHostName = host.DisplayName;
        }), T("解绑")));

        return Box("row rpcHostCard" + (isOpen ? " active" : ""),
            Box("center rpcHostIcon" + (online ? " online" : ""),
                Art("RemotePc", 20, online ? ThemeBlue : (DarkMode ? "#7a7a85" : "#879bb8"))),
            Box("col grow rpcHostInfo",
                Box("row rpcHostTitleRow",
                    T(host.DisplayName, "bold rpcHostName"),
                    badges),
                T(meta, "small dim rpcHostMeta")),
            actions);
    }

    Div BuildDiscoveredLanRow(DiscoveredLanPc lan)
    {
        var badges = Box("row rpcBadges",
            Box("center phoneBadge mint", T($"局域网 {lan.Ip}:{lan.Port}")));
        if (!string.IsNullOrWhiteSpace(lan.Version))
            badges.Children.Add(Box("center phoneBadge gray", T($"v{lan.Version}")));

        return Box("row rpcDiscRow",
            Box("center rpcDiscIcon", Art("Monitor", 17, ThemeBlue)),
            Box("col grow rpcHostInfo",
                Box("row rpcHostTitleRow",
                    T(lan.Name, "bold rpcHostName"),
                    badges),
                T($"设备代码 {lan.HostId}", "small dim")),
            Click("center clipBtn", () =>
                OpenRemotePcPairModal(cloud: false, hostId: lan.HostId, ip: lan.Ip, port: lan.Port),
                T("局域网配对")));
    }

    Div? RemotePcPairOverlay()
    {
        if (!showRemotePcPairModal) return null;

        bool cloudConfigured = mobile.RelayEnabled && !string.IsNullOrWhiteSpace(mobile.RelayUrl) && !string.IsNullOrWhiteSpace(mobile.RelayToken);
        var lanDiscovered = remotePc.LanDiscovered;

        var modeTabs = Box("row aiLaunchModes",
            Click("center aiLaunchModeBtn" + (remotePcPairCloud ? " active" : ""),
                () => Change(() => remotePcPairCloud = true),
                T("远程匹配码（CloudHub）")),
            Click("center aiLaunchModeBtn" + (!remotePcPairCloud ? " active" : ""),
                () => Change(() => remotePcPairCloud = false),
                T("局域网配对（IP + PIN）")));

        var form = Box("col rpcModalBody");

        if (remotePcPairCloud)
        {
            if (!cloudConfigured)
            {
                form.Children.Add(Box("col rpcWarnBox",
                    T("尚未配置 CloudHub 云端互联", "bold"),
                    T("请先在「设备管理 → 云端互联」填入 CloudHub 地址与 Device Token，并确保目标电脑也接入同一节点。", "small dim rpcWarnDesc"),
                    Click("row link", () =>
                    {
                        showRemotePcPairModal = false;
                        GoDeviceCategory(2);
                    }, T("前往配置 CloudHub →", "small"))));
            }
            else
            {
                form.Children.Add(Box("col wanField",
                    T("快捷粘贴远程匹配码", "wanFieldLabel"),
                    Box("row rpcMatchInputRow",
                        new TextBox
                        {
                            Key = "rpc-pair-matchcode",
                            Text = remotePcPairMatchCode,
                            Watermark = "粘贴「设备代码-6位PIN」，自动拆分填充",
                            TextChanged = v => Change(() =>
                            {
                                remotePcPairMatchCode = v;
                                TryApplyRemoteMatchCode(v);
                            }),
                            Style = FieldStyle("flex:1;height:36px;font-size:14px;border-radius:9px")
                        },
                        Click("center rpcRefreshBtn", PasteMatchCodeFromClipboard, T("粘贴识别")))));

                form.Children.Add(Box("col wanField",
                    T("目标设备代码（Host ID）", "wanFieldLabel"),
                    new TextBox
                    {
                        Key = "rpc-pair-hostid",
                        Text = remotePcPairHostId,
                        Watermark = "例如 a3f91c2b8e047d51（支持直接粘贴完整匹配码）",
                        TextChanged = v => Change(() =>
                        {
                            if (!TryApplyRemoteMatchCode(v))
                                remotePcPairHostId = v;
                        }),
                        Style = FieldStyle("height:36px;font-size:14px;border-radius:9px")
                    }));
            }
        }
        else
        {
            if (lanDiscovered.Length > 0)
            {
                var chips = Box("row aiLaunchChips");
                foreach (var l in lanDiscovered)
                {
                    bool selected = string.Equals(remotePcPairIp, l.Ip, StringComparison.OrdinalIgnoreCase);
                    chips.Children.Add(Click("center aiLaunchChip" + (selected ? " active" : ""), () => Change(() =>
                    {
                        remotePcPairHostId = l.HostId;
                        remotePcPairIp = l.Ip;
                        remotePcPairPort = l.Port.ToString();
                    }), T($"{l.Name} ({l.Ip})")));
                }
                form.Children.Add(Box("col aiLaunchSec",
                    T("局域网发现快速填充", "small bold dim"),
                    chips));
            }

            form.Children.Add(Box("row wanFields",
                Box("col wanField",
                    T("目标电脑局域网 IP", "wanFieldLabel"),
                    new TextBox
                    {
                        Key = "rpc-pair-ip",
                        Text = remotePcPairIp,
                        Watermark = "例如 192.168.1.100",
                        TextChanged = v => Change(() => remotePcPairIp = v),
                        Style = FieldStyle("height:36px;font-size:14px;border-radius:9px")
                    }),
                Box("col rpcPortField",
                    T("端口", "wanFieldLabel"),
                    new TextBox
                    {
                        Key = "rpc-pair-port",
                        Text = remotePcPairPort,
                        Watermark = "8765",
                        TextChanged = v => Change(() => remotePcPairPort = v),
                        Style = FieldStyle("height:36px;font-size:14px;border-radius:9px")
                    })));
        }

        if (!remotePcPairCloud || cloudConfigured)
        {
            form.Children.Add(Box("col wanField",
                T("6 位配对码 (PIN)", "wanFieldLabel"),
                new TextBox
                {
                    Key = "rpc-pair-pin",
                    Text = remotePcPairPin,
                    Watermark = "输入目标电脑显示的 6 位数字 PIN",
                    TextChanged = v => Change(() => remotePcPairPin = v),
                    Style = FieldStyle("height:36px;font-size:15px;border-radius:9px")
                },
                T(remotePcPairCloud
                    ? "在目标电脑「设备管理 → 连接与授权」点击远程匹配码，或在「远程电脑」点「复制本机码」即可获取。"
                    : "在目标电脑「设备管理 → 连接与授权」查看实时 6 位配对码。", "small dim")));
        }

        bool canSubmit = !remotePcPairing && (!remotePcPairCloud || cloudConfigured);
        var footer = Box("row rpcModalFooter",
            Space(),
            Click("center schedFootBtn", () => Change(CloseRemotePcModals), T("取消")),
            canSubmit
                ? Click("center schedFootBtn primary", SubmitRemotePcPair, T(remotePcPairing ? "配对中…" : "确认配对"))
                : Box("center schedFootBtn primary disabled", T(remotePcPairing ? "配对中…" : "确认配对")));

        var dialog = Box("col confirmDialog rpcPairDialog",
            Box("row", T("配对远程电脑", "h2"), Space(), ModalCloseButton(() => Change(CloseRemotePcModals))),
            modeTabs,
            form,
            footer);
        dialog.OnClick = e => e.StopPropagation();

        var mask = Box("center modalBackdrop", dialog);
        mask.OnClick = _ => Change(CloseRemotePcModals);
        return mask;
    }

    Div? RemotePcDeleteConfirmOverlay()
    {
        if (remotePcDeleteHostId == null) return null;
        string targetId = remotePcDeleteHostId;
        string targetName = string.IsNullOrWhiteSpace(remotePcDeleteHostName) ? targetId : remotePcDeleteHostName;

        var dialog = Box("col confirmDialog",
            Box("row", T("解绑远程电脑", "h2"), Space(), ModalCloseButton(() => Change(CloseRemotePcModals))),
            T($"确认解绑「{targetName}」？这会断开该电脑当前的远控窗口，并清除本地保存的加密配对凭证。", "confirmDesc"),
            Box("row rpcModalFooter",
                Space(),
                Click("center schedFootBtn", () => Change(CloseRemotePcModals), T("取消")),
                Click("center schedFootBtn danger", () =>
                {
                    remotePc.RemovePairedHost(targetId);
                    CloseRemotePcModals();
                    ShowToast($"已解绑「{targetName}」");
                    Invalidate();
                }, T("确认解绑"))));
        dialog.OnClick = e => e.StopPropagation();

        var mask = Box("center modalBackdrop", dialog);
        mask.OnClick = _ => Change(CloseRemotePcModals);
        return mask;
    }
}
