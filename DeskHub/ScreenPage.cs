using AwAUI.Controls;
using AwAUI.UI;
using DeskHub.Assistant;
using DeskHub.Sessions;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    internal const int DevCatAccess = 0; // 连接与授权（手机 / 电脑连入本机）
    internal const int DevCatRemote = 1; // 远程电脑（主动远控目标电脑）
    internal const int DevCatCloud = 2;  // 云端互联（CloudHub 节点）
    internal const int DevCatEsp32 = 3;  // ESP32 设备

    int deviceCategory = DevCatAccess;
    bool typingRelayToken;
    bool privilegedServiceBusy;
    string? weatherDraftProv;
    string? weatherDraftCity;
    string? weatherDraftCounty;
    int weatherInputGen;
    string weatherAutoFillSig = "";
    bool weatherLocating;
    readonly ScrollController phoneListScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController cloudScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };

    internal void GoDeviceCategory(int category)
    {
        deviceCategory = Math.Clamp(category, 0, 3);
        Go(3);
    }

    string DisplayStatus => voice.DisplayCount > 0 ? $"{voice.DisplayCount} 台设备已连接" :
        voice.Listening ? "等待设备连接" : "桥接未监听";

    long dismissedNotice;
    bool ShowingNotice => sessions.LastNotice is { } alert && alert.Until > Environment.TickCount64 && alert.Until != dismissedNotice;

    void SelectPreview(int id) => Change(() =>
    {
        dismissedNotice = sessions.LastNotice?.Until ?? 0;
        preview.StopSlide();
        preview.Card = 0;
        preview.ResetMenu();
        model.DeviceMetric = id;
    });

    string PreviewHint => MainView switch
    {
        Preview.Clock => model.DeviceMetric == Preview.Clock
            ? "点击或上滑查看今日分时段详情，左右拖动切换主模块。"
            : model.DeviceMetric == Preview.Hourly
                ? "左滑查看未来五天，右滑或下滑返回首页。"
                : "右滑回到今日分时段，下滑或点击返回首页。",
        3 when preview.Card != 0 => "左滑下一条，右滑上一条，下滑返回会话总览。",
        3 => "点击来源筛选会话，上滑查看全部会话。",
        4 when model.DeviceMetric == 4 => "点击硬件或网速查看详情，上滑从 CPU 开始。",
        4 when model.DeviceMetric == 0 => "左滑查看内存，下滑或点击返回总览。",
        4 => "左右滑动切换硬件，下滑或点击返回总览。",
        Preview.Voice when model.DeviceMetric == Preview.Assistant => "点击「开始对话」模拟收听，下滑返回声纹。",
        Preview.Voice when model.DeviceMetric == Preview.Listening => "下滑返回声纹。预览不会收音。",
        Preview.Voice when model.DeviceMetric == Preview.Dictating => "点击「结束输入」停止模拟。预览不会收音。",
        Preview.Voice => "点击「开始输入」模拟听写，上滑预览 AI 语音。",
        Preview.Settings when model.DeviceMetric != Preview.Settings => "右滑或下滑返回上一级。Wi-Fi 和电脑地址请在设备上修改。",
        _ => "左右拖动切换面板。"
    };

    Div CloudSvg(int size, string color) => DockSvgIcon(
        "<path d='M17.5 19H7a5 5 0 0 1-.5-9.97A6.5 6.5 0 0 1 19 10.5 4.5 4.5 0 0 1 17.5 19z' fill='none' stroke='COLOR' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>",
        color, size);

    Div DeviceCategoryBar()
    {
        var panel = ActivePanel;
        string accessBadge = mobile.ConnectedCount > 0
            ? $"{mobile.ConnectedCount} 在线"
            : mobile.TrustedCount > 0 ? $"{mobile.TrustedCount} 台" : "";
        int rpcActive = remotePc.ActiveSessionCount;
        int rpcOnline = remotePc.OnlinePairedCount;
        int rpcTotal = remotePc.PairedHosts.Length;
        string remoteBadge = rpcActive > 0
            ? $"{rpcActive} 远控中"
            : rpcOnline > 0 ? $"{rpcOnline} 在线"
            : rpcTotal > 0 ? $"{rpcTotal} 台" : "";
        string cloudBadge = mobile.RelayConnected ? "在线" : mobile.RelayEnabled ? "连接中" : "未启用";
        string espBadge = panel is { HasBattery: true }
            ? (panel.BatteryCharging ? "⚡" : "") + panel.BatteryPercent + "%"
            : voice.DisplayCount > 0 ? $"{voice.DisplayCount} 在线" : "";

        Div CatTab(int index, string label, Node icon, string badge, string badgeCss)
        {
            bool active = deviceCategory == index;
            List<Node> kids = [icon, T(label)];
            if (!string.IsNullOrEmpty(badge))
                kids.Add(Box("center devCatBadge " + badgeCss, T(badge)));
            return Click("row center devCatTab" + (active ? " selected" : ""),
                () => Change(() =>
                {
                    deviceCategory = index;
                    warning = "";
                    if (index == DevCatRemote) _ = remotePc.RefreshDiscoveryAsync();
                }),
                [.. kids]);
        }

        string accessIconColor = deviceCategory == DevCatAccess ? ThemeBlue : ThemeInk;
        string remoteIconColor = deviceCategory == DevCatRemote ? ThemeBlue : ThemeInk;
        string cloudIconColor = deviceCategory == DevCatCloud ? ThemeBlue : ThemeInk;
        string espIconColor = deviceCategory == DevCatEsp32 ? ThemeBlue : ThemeInk;

        var tabs = Box("row devCatTabs",
            CatTab(DevCatAccess, "连接与授权", Art("Smartphone", 16, accessIconColor), accessBadge, mobile.ConnectedCount > 0 ? "blue" : "gray"),
            CatTab(DevCatRemote, "远程电脑", Art("RemotePc", 16, remoteIconColor), remoteBadge, rpcActive > 0 || rpcOnline > 0 ? "mint" : "gray"),
            CatTab(DevCatCloud, "云端互联", CloudSvg(16, cloudIconColor), cloudBadge, mobile.RelayConnected ? "mint" : "gray"),
            CatTab(DevCatEsp32, "ESP32 设备", Art("Monitor", 16, espIconColor), espBadge, voice.DisplayCount > 0 ? "mint" : "gray"));

        string endpointText = voice.Listening ? $"{voice.Address}:{voice.Port}" : $"端口 {voice.Port}";
        return Box("row devCatBar",
            tabs,
            Space(),
            Box("row center devEndpointPill",
                Dot(voice.Listening ? Mint : "#96a4b7"),
                T(endpointText, "note bold selectable")));
    }

    Div Esp32DeviceView()
    {
        Div View(int id, string name)
        {
            bool selected = !ShowingNotice && (id is 4 or Preview.Voice ? MainView == id : model.DeviceMetric == id);
            return Click("row grow button previewChoice" + (selected ? " light" : ""), () => SelectPreview(id),
                T(name, selected ? "bold" : ""), Space(), selected ? Dot(Blue) : Art("ChevronRight", 16, "#8498b5"));
        }
        Div Step(int id, string name)
        {
            bool active = !ShowingNotice && model.DeviceMetric == id;
            return Click("row grow center hwTab" + (active ? " selected" : ""), () => SelectPreview(id),
                Dot(active ? ThemeBlue : DarkMode ? "#52525b" : "#bdcde5"), T(name));
        }
        Div PairRow(Div left, Div right) => Box("row gap", left, right);
        var panel = ActivePanel;
        var s = panel?.Settings ?? demo;
        string scheduleText = $"{s.Start / 60:00}:{s.Start % 60:00} – {(s.Start > s.End ? "次日 " : "")}{s.End / 60:00}:{s.End % 60:00}";
        string baseProv = voice.WeatherAutoLocation ? preview.Weather.ResolvedProvince : voice.WeatherProvince;
        string baseCity = voice.WeatherAutoLocation ? preview.Weather.ResolvedCity : voice.WeatherCity;
        string baseCounty = voice.WeatherAutoLocation ? preview.Weather.ResolvedCounty : voice.WeatherCounty;
        if (voice.WeatherAutoLocation && weatherDraftProv == null && weatherDraftCity == null && weatherDraftCounty == null)
        {
            string sig = $"{baseProv}|{baseCity}|{baseCounty}";
            if (sig != weatherAutoFillSig && (baseProv.Length > 0 || baseCity.Length > 0))
            {
                weatherAutoFillSig = sig;
                weatherInputGen++;
            }
        }
        string wp = weatherDraftProv ?? baseProv;
        string wc = weatherDraftCity ?? baseCity;
        string wk = weatherDraftCounty ?? baseCounty;
        string weatherModeText = voice.WeatherAutoLocation
            ? (weatherLocating
                ? "正在 IP 定位…"
                : preview.Weather.ResolvedCityDisplay.Length > 0 ? $"自动 IP 定位 · {preview.Weather.ResolvedCityDisplay}" : "自动 IP 定位")
            : string.Join(" · ", new[] { voice.WeatherProvince, voice.WeatherCity, voice.WeatherCounty }.Where(x => !string.IsNullOrEmpty(x)));
        var cityInputStyle = FieldStyle("height:32px;font-size:13px;border-radius:8px;padding:0 8px;min-width:0;flex:1");
        var provBox = new AwAUI.UI.Input
        {
            Key = $"weather-prov-{weatherInputGen}",
            Value = wp,
            Placeholder = "省（如 四川）",
            Style = cityInputStyle,
            OnInput = e => weatherDraftProv = e.Value
        };
        var cityBox = new AwAUI.UI.Input
        {
            Key = $"weather-city-{weatherInputGen}",
            Value = wc,
            Placeholder = "市（如 成都）",
            Style = cityInputStyle,
            OnInput = e => weatherDraftCity = e.Value
        };
        var countyBox = new AwAUI.UI.Input
        {
            Key = $"weather-county-{weatherInputGen}",
            Value = wk,
            Placeholder = "区/县（可选）",
            Style = cityInputStyle,
            OnInput = e => weatherDraftCounty = e.Value
        };
        void ApplyWeatherCity(bool autoIp)
        {
            if (autoIp)
            {
                weatherDraftProv = weatherDraftCity = weatherDraftCounty = null;
                voice.SetWeatherLocation("", "", "");
                preview.Weather.SetLocation("", "", "", force: true);
                weatherLocating = true;
                weatherInputGen++;
                Invalidate();
                _ = Task.Run(async () =>
                {
                    var located = await preview.Weather.DetectIpLocationAsync().ConfigureAwait(false);
                    post(() =>
                    {
                        weatherLocating = false;
                        weatherDraftProv = weatherDraftCity = weatherDraftCounty = null;
                        if (located is { } loc)
                        {
                            weatherAutoFillSig = $"{loc.Province}|{loc.City}|{loc.County}";
                            weatherInputGen++;
                            string desc = string.Join(" · ", new[] { loc.Province, loc.City, loc.County }.Where(x => !string.IsNullOrEmpty(x)));
                            ShowToast($"已自动定位：{desc}，并同步至 ESP32");
                        }
                        else
                        {
                            ShowToast("已切换为自动 IP 定位并同步至 ESP32");
                        }
                        Invalidate();
                    });
                });
            }
            else
            {
                string np = (weatherDraftProv ?? baseProv).Trim();
                string nc = (weatherDraftCity ?? baseCity).Trim();
                string nk = (weatherDraftCounty ?? baseCounty).Trim();
                weatherDraftProv = weatherDraftCity = weatherDraftCounty = null;
                voice.SetWeatherLocation(np, nc, nk);
                preview.Weather.SetLocation(voice.WeatherProvince, voice.WeatherCity, voice.WeatherCounty, force: true);
                weatherInputGen++;
                ShowToast(voice.WeatherAutoLocation ? "留空已切换为自动 IP 定位" : $"已设置天气城市：{voice.WeatherProvince} {voice.WeatherCity} {voice.WeatherCounty}".Trim());
                Invalidate();
            }
        }
        return Box("row grow stretch gap",
            Box("col pad card grow gap", Box("center", Watch()), Entry("设备", T(panel switch
            {
                { Battery: not null } device => $"ESP32-S3 · {device.BatteryLabel}",
                null when DemoPower => $"ESP32-S3 · 模拟充电 {DemoPercent}%",
                _ => "ESP32-S3 · 480 × 480"
            }, "selectable")),
                Entry("同步状态", Status(DisplayStatus, voice.DisplayCount > 0 ? Mint : "#96a4b7")),
                Entry("电脑地址", T(voice.Listening ? $"{voice.Address}:{voice.Port}" : "未监听", "selectable")),
                Entry("同步会话标题", SwitchField(voice.SyncSessionTitles, voice.SetSessionTitles)),
                Entry("电量桌面提醒", SwitchField(voice.BatteryAlert, voice.SetBatteryAlert), false),
                T("电量低于 15% 或充满 100% 时桌面通知；标题同步仅限可信局域网。", "small dim")),
            DeviceSections(
                PairRow(View(Preview.Clock, "时钟天气 · 首页"), View(Preview.Hourly, "今日分时段")),
                PairRow(View(Preview.Forecast, "未来五天"), View(3, "AI 会话")),
                PairRow(View(Preview.Voice, "声纹"), View(4, "系统监控")),
                PairRow(View(Preview.Settings, "设置封面"), View(Preview.Menu, "设备设置")),
                Box("divider"),
                Box("row", T("天气城市", "bold"), Space(), T(weatherModeText, "small dim")),
                Box("row gap", provBox, cityBox, countyBox),
                Box("row gap",
                    Click("center button light grow", () => ApplyWeatherCity(autoIp: false), T("保存并同步")),
                    Click("center button grow", () => ApplyWeatherCity(autoIp: true), T("自动 IP 定位"))),
                Box("divider"), T("监控详情", "bold"),
                Box("row previewTabs", Step(0, "CPU"), Step(2, "内存"), Step(1, "GPU"), Step(5, "网络")),
                Entry($"定时息屏 · {scheduleText}", SwitchField(s.Scheduled, on => Apply(panel, s with { Scheduled = on })), false),
                T($"已订阅系统监控的设备  {voice.MonitorCount} 台  ·  {PreviewHint}", "small dim")));
    }

    Div MobilePairCard() => Box("card pad col phonePairCol",
        Box("row", T("本机接入凭证", "h2"), Space(),
            Click("row link", () => { mobile.RotatePairCredentials(); voice.RefreshCode(); ShowToast("已刷新配对二维码与远程匹配码"); },
                Art("RefreshCw", 15, ThemeBlue), T("刷新码", "small"))),
        Box("col center grow pairing",
            voice.Code is { } qr
                ? new Div { Style = "padding:8px;background:#ffffff;border-radius:12px;border:1px solid #d5e3f8;", Children = [new Svg(qr) { Style = "width:148px;height:148px" }] }
                : Art("QrCode", 108, "#adbed6"),
            T(voice.Listening ? $"{voice.Address}:{voice.Port}" : voice.Recovering ? "正在重试" : "未监听", "taskName selectable"),
            Box("center pinPill", T($"PIN · {mobile.PairPin}", "bold selectable")),
            Click("col center rpcCodeBox", () =>
            {
                string code = $"{mobile.HostId}-{mobile.PairPin}";
                Mobile.PcControlService.WriteClipboardText(code);
                ShowToast($"已复制远程匹配码：{code}");
            },
                T("远程匹配码（手机 / 电脑通用 · 点击复制）", "rpcCodeLabel"),
                T($"{mobile.HostId}-{mobile.PairPin}", "bold rpcCodeValue")),
            T(voice.Listening
                ? "手机局域网直接扫码；跨网或 PC 互控请复制上方远程匹配码。"
                : voice.Recovering ? "网络恢复后自动更新连接码" : "开启监听后生成连接码", "note dim pairHint")));

    Div MobileDevicesView()
    {
        var known = mobile.KnownDevices;
        phoneListScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        phoneListScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        var listCol = Box("col phoneRows");
        if (known.Length == 0)
        {
            listCol.Children.Add(Box("col center grow voiceEmpty",
                Art("Smartphone", 28, DarkMode ? "#6c6c75" : "#a3b6cf"),
                T("还没有已授权的设备", "bold small dim"),
                T("用手机扫码，或在另一台电脑输入左侧远程匹配码即可完成授权配对。", "note dim voiceEmptyHint")));
        }
        else
        {
            foreach (var dev in known)
            {
                string devId = dev.Id;
                bool isPc = dev.Name.EndsWith("(PC)", StringComparison.OrdinalIgnoreCase);
                string badgeText = !dev.Online ? "离线" : dev.IsCloud ? "CloudHub 云端" : "局域网直连";
                string badgeCss = !dev.Online ? "gray" : dev.IsCloud ? "cloud" : "mint";
                string subText = isPc
                    ? (!dev.Online ? "已授信电脑 · 拥有远控连入本机权限" : "已授信电脑 · 正在连入本机")
                    : !dev.Online
                        ? "上次已授信 · 连上局域网或 CloudHub 后自动上线"
                        : dev.IsCloud
                            ? "E2EE 加密隧道 · 支持外网观察与远程桌面"
                            : $"{(string.IsNullOrEmpty(dev.Ip) ? "局域网" : dev.Ip)} · 控制 / 远控 / 语音 / 互传就绪";

                var actions = Box("row phoneRowActions");
                if (dev.Online && !isPc)
                {
                    actions.Children.Add(Click("center clipBtn", () => Change(() =>
                    {
                        selectedTargetDeviceIds.Clear();
                        selectedTargetDeviceIds.Add(devId);
                        lastSelectedTargetId = devId;
                        Go(9);
                    }), T("发文件")));
                }
                string devName = dev.Name;
                actions.Children.Add(Click("center phoneDangerBtn", () => { mobile.RemoveTrustedDevice(devId); ShowToast($"已解绑设备「{devName}」"); }, T("解绑")));

                listCol.Children.Add(Box("row phoneRow",
                    Box("center voiceSourceIcon" + (dev.Online ? " live" : ""),
                        Art(isPc ? "RemotePc" : "Smartphone", 18, !dev.Online ? (DarkMode ? "#7a7a85" : "#8a9bb5") : dev.IsCloud ? ThemeBlue : Mint)),
                    Box("col grow tasktext",
                        Box("row phoneNameRow",
                            T(dev.Name, "bold phoneDevName"),
                            Box("center phoneBadge " + badgeCss, T(badgeText))),
                        T(subText, "note dim")),
                    actions));
            }
        }

        var listCard = Box("card col pad grow phoneListCard",
            Box("row",
                T("已授权设备", "h2"),
                new Div { Style = "width:8px" },
                Box("center devCatBadge blue", T($"{known.Length} 台")),
                Space(),
                T("统一管理可连入本机的手机与其他电脑", "note dim")),
            known.Length == 0
                ? listCol
                : new ScrollViewer
                {
                    Key = "mobile-devices-scroll",
                    VerticalScroll = true,
                    HorizontalScroll = false,
                    ScrollController = phoneListScroll,
                    Style = "flex:1;min-height:0;width:100%",
                    Content = listCol
                });

        var privStatus = verify
            ? new Mobile.PrivilegedServiceStatus(false, false, false, false, "")
            : Mobile.PrivilegedRemoteClient.GetStatus(AppVersion);
        string privBadgeText = privilegedServiceBusy
            ? "配置中…"
            : privStatus.Ready
                ? "已运行 · SYSTEM"
                : privStatus.Installed && privStatus.Running
                    ? "启动中"
                    : privStatus.Installed
                        ? "已安装未启动"
                        : "未启用";
        string privBadgeCss = privilegedServiceBusy
            ? "blue"
            : privStatus.Ready
                ? "mint"
                : privStatus.Installed && privStatus.Running
                    ? "blue"
                    : "gray";

        void RunPrivilegedServiceOp(bool enable)
        {
            if (verify || privilegedServiceBusy) return;
            privilegedServiceBusy = true;
            Invalidate();
            _ = Task.Run(async () =>
            {
                var (ok, msg) = enable
                    ? await Mobile.PrivilegedRemoteClient.InstallOrSyncElevatedAsync(AppVersion)
                    : await Mobile.PrivilegedRemoteClient.StopElevatedAsync();
                post(() =>
                {
                    privilegedServiceBusy = false;
                    ShowToast(msg, ok ? ToastLevel.Info : ToastLevel.Warn);
                    Invalidate();
                });
            });
        }

        var privActions = Box("row phoneRowActions");
        if (privStatus.NeedsSync && !privilegedServiceBusy)
        {
            privActions.Children.Add(Click("center clipBtn", () => RunPrivilegedServiceOp(enable: true), T("同步更新")));
        }
        privActions.Children.Add(SwitchField(privStatus.Installed && privStatus.Running, enabled => RunPrivilegedServiceOp(enable: enabled)));

        var controlCard = Box("card col pad phoneControlCard",
            Box("row startupRow ruled",
                Box("col tasktext grow",
                    T("允许远程控制（手机 / 电脑）", "bold"),
                    T("默认开启；关闭后拒绝新远控接入并断开当前连入会话，不影响主动控别人。", "note dim")),
                SwitchField(mobile.AllowRemoteControl, enabled =>
                {
                    mobile.SetAllowRemoteControl(enabled);
                    ShowToast(enabled ? "已开启允许远程控制" : "已关闭允许远程控制，本机不再接受远控连入");
                })),
            Box("row startupRow ruled",
                Box("col tasktext grow",
                    Box("row phoneNameRow",
                        T("系统级远程操控服务", "bold"),
                        Box("center phoneBadge " + privBadgeCss, T(privBadgeText))),
                    T(privStatus.NeedsSync
                        ? $"随安装包自动部署并更新；当前服务版本 {privStatus.InstalledVersion}，建议同步至 {AppVersion}。"
                        : privStatus.Ready
                            ? "随安装包自动部署并同步更新，已支持远程操控管理员窗口（如 Argus/任务管理器）、UAC 弹窗与锁屏界面。"
                            : "开启后支持远程操控管理员窗口（如 Argus/任务管理器）、UAC 弹窗与锁屏界面。",
                        "note dim")),
                privActions),
            Box("row startupRow ruled",
                Box("col tasktext grow",
                    T("局域网发现", "bold"),
                    T("默认关闭，不向局域网广播本机；开启后同网段手机/电脑可自动发现。", "note dim")),
                SwitchField(mobile.LanDiscoveryEnabled, enabled =>
                {
                    remotePc.SetLanDiscoveryEnabled(enabled);
                    ShowToast(enabled ? "已开启局域网发现" : "已关闭局域网发现，本机不再对外广播");
                })),
            Entry("统一接入服务", Status(
                voice.Listening ? $"端口 {voice.Port} · 监听中" : voice.Status,
                voice.Listening ? Mint : "#96a4b7"), false));

        return Box("row grow stretch gap",
            MobilePairCard(),
            Box("col grow gap", listCard, controlCard));
    }

    Div CloudRelayView()
    {
        cloudScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        cloudScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        string urlVal = relayDraftUrl ?? mobile.RelayUrl;
        string tokVal = relayDraftToken ?? mobile.RelayToken;
        bool dirty = relayDraftUrl != null || relayDraftToken != null;
        var fieldBase = FieldStyle("width:100%;height:36px;font-size:14px;border-radius:9px;");
        var inputStyle = fieldBase + "padding:0 9px";

        void SaveRelay(bool? forceEnabled = null)
        {
            bool nextEnabled = forceEnabled ?? mobile.RelayEnabled;
            string nextUrl = (relayDraftUrl ?? mobile.RelayUrl).Trim();
            string nextTok = (relayDraftToken ?? mobile.RelayToken).Trim();
            mobile.SetRelayConfig(nextEnabled, nextUrl, nextTok, mobile.RelayUdpPort);
            relayDraftUrl = null;
            relayDraftToken = null;
            typingRelayToken = false;
            syncSummary = null;
            hubStatus = "";
            hubError = false;
            results.Remove(Capability.Hub);
            ShowToast(nextEnabled ? "已保存并同步给 AI 助手与已配对手机" : "已保存云端互联配置", ToastLevel.Info);
        }

        var badge = Box("row center wanBadge" + (mobile.RelayConnected ? " online" : ""),
            Dot(mobile.RelayConnected ? Mint : "#8a9bb5"),
            T(mobile.RelayStatus));

        Div MetricTile(string label, string value, string valueCss = "bold") =>
            Box("col grow cloudMetric", T(label, "note dim"), T(value, valueCss));

        var heroCard = Box("card col pad gap",
            Box("row wanHeader",
                Box("center cloudHeroIcon", CloudSvg(22, ThemeBlue)),
                Box("col wanTitleCol",
                    Box("row cloudTitleRow", T("CloudHub 云端节点", "h2"), badge),
                    T("手机离开局域网时自动通过 CloudHub 保持在线观察、云端配对与远控；远程桌面优先 UDP P2P 直连、失败自动中继兜底。", "dim wanDesc")),
                Box("row wanRight",
                    T(mobile.RelayEnabled ? "已启用" : "已关闭", "small dim"),
                    new ToggleSwitch
                    {
                        IsChecked = mobile.RelayEnabled,
                        IsCheckedChanged = enabled => SaveRelay(forceEnabled: enabled)
                    })),
            Box("row gap cloudMetrics",
                MetricTile("本机注册节点", mobile.MachineName, "bold selectable"),
                MetricTile("云端在线手机", mobile.OnlineCloudCount > 0 ? $"{mobile.OnlineCloudCount} 台已通过云端接入" : "待命（随时可外网接入）"),
                MetricTile("端到端加密", mobile.RelayEnabled ? "AES-256-GCM · 已启用" : "启用云端互联后生效",
                    mobile.RelayEnabled ? "bold cloudMintText" : "dim")));

        var tokenInput = new AwAUI.UI.Input
        {
            Key = "wan-relay-token",
            InputType = "password",
            IsSensitive = true,
            Style = inputStyle,
            Value = typingRelayToken ? tokVal : "",
            Placeholder = tokVal.Length == 0 ? "CloudHub 后台颁发的设备 Token" : AssistantSettings.MaskKey(tokVal),
            OnInput = e => Change(() =>
            {
                typingRelayToken = e.Value.Length == 1 || (typingRelayToken && e.Value.Length > 0);
                relayDraftToken = e.Value;
            }),
            OnBlur = _ => { if (typingRelayToken) Change(() => typingRelayToken = false); }
        };

        var configCard = Box("card col pad gap",
            Box("row", T("节点配置", "h2"), Space(),
                T($"STUN 探测端口 · UDP {mobile.RelayUdpPort}", "note dim")),
            Box("row wanFields",
                Box("col wanField",
                    T("CloudHub 服务地址", "wanFieldLabel"),
                    new TextBox
                    {
                        Key = "wan-relay-url",
                        Text = urlVal,
                        Watermark = "https://cloudhub.example.com:8095",
                        Style = fieldBase,
                        TextChanged = v => Change(() => relayDraftUrl = v)
                    }),
                Box("col wanField",
                    Box("row",
                        T("设备 Token（ch_ / vh_）", "wanFieldLabel"),
                        Space(),
                        tokVal.Length > 0
                            ? Click("assistantLink", () => Change(() => { relayDraftToken = ""; typingRelayToken = false; }), T("清空"))
                            : Box("")),
                    tokenInput)),
            Box("row wanActions",
                T("此处为本机 CloudHub 主配置，AI 助手和已配对手机均可直接复用。", "dim wanHint grow"),
                Click("center wanBtn " + (dirty ? "assistantPrimary" : "light"), () => SaveRelay(forceEnabled: true), T("保存并连接"))));

        var body = Box("col gap cloudBody", heroCard, configCard);
        return Box("col grow", new ScrollViewer
        {
            Key = "cloud-relay-scroll",
            VerticalScroll = true,
            HorizontalScroll = false,
            ScrollController = cloudScroll,
            Style = "flex:1;min-height:0;width:100%",
            Content = body
        });
    }

    Div ScreenSettings() => Box("col grow gap",
        DeviceCategoryBar(),
        deviceCategory switch
        {
            DevCatAccess => MobileDevicesView(),
            DevCatRemote => RemotePcView(),
            DevCatCloud => CloudRelayView(),
            _ => Esp32DeviceView()
        });
}

