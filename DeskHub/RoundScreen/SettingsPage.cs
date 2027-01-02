using AwAUI.Controls;
using AwAUI.UI;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    int deviceTab;
    long chosenDevice;
    string? chosenAddress;
    PanelSettings demo = new();
    int demoTheme;
    string warning = "";
    string pairingKey = "";
    PanelLink? ActivePanel
    {
        get
        {
            var devices = voice.Panels;
            if (chosenDevice == 0) return devices.FirstOrDefault();
            // Reconnecting creates a new link ID. Never redirect a selection to a different device.
            if (devices.Length == 1 && devices[0].Address == chosenAddress) return devices[0];
            return devices.FirstOrDefault(d => d.Id == chosenDevice);
        }
    }
    void ClearSecrets() { pairingKey = ""; typingRelayToken = false; }
    void SelectDevice(PanelLink? panel)
    {
        ClearSecrets();
        contact = null;
        chosenDevice = panel?.Id ?? 0;
        chosenAddress = panel?.Address;
        warning = "";
        demo = new();
        demoTheme = 0;
        preview.ResetMenu();
    }
    void ApplyTheme(PanelLink? panel, int index)
    {
        warning = "";
        if (panel == null) demoTheme = index;
        else if (!panel.CanSetTheme) { warning = "更新设备固件后可切换主题"; ShowToast(warning, ToastLevel.Warn); }
        else if (!voice.SetPanelTheme(panel, index)) { warning = "请等待设备确认或结束录音后重试"; ShowToast(warning, ToastLevel.Warn); }
    }

    void Apply(PanelLink? device, PanelSettings values)
    {
        warning = "";
        if (!values.Valid) { warning = "起止时间不能相同"; ShowToast(warning, ToastLevel.Error); return; }
        if (device == null) demo = values;
        else if (values != device.Settings && !voice.WritePanel(device, values))
        {
            warning = "未发送，请等待同步或结束录音后重试";
            ShowToast(warning, ToastLevel.Warn);
            return;
        }
        Invalidate();
    }

    Div DeviceSections(params Node[] content)
    {
        var devices = voice.Panels;
        var panel = devices.Length > 1 && chosenDevice == 0 && deviceTab == 2 ? null : ActivePanel;
        Div Tab(int index, string title) => Click("center grow deviceTab" + (deviceTab == index ? " selected" : ""),
            () => Change(() => { warning = ""; deviceTab = index; syncSummary = null; ClearSecrets(); }), T(title));
        var tabs = Box("row sectionTabs", Tab(0, "预览内容"), Tab(1, "设备设置"), Tab(2, "AI 助手"));
        if (deviceTab == 0) return Box("col pad card grow gap", [tabs, .. content]);
        var container = Box("col pad card grow", tabs);
        if (devices.Length > 1 || panel == null && devices.Length > 0)
        {
            var ids = devices.Select(d => $"{d.Address}  ·  #{d.Id}").ToArray();
            container.Children.Add(Entry(deviceTab == 2 ? "选择设备" : panel?.Status ?? "选择设备", Picker(ids, Array.FindIndex(devices, d => d.Id == panel?.Id),
                i => SelectDevice(devices[i]), 175)));
        }
        else if (deviceTab == 2) container.Children.Add(Box("row entry assistantRow",
            Art("Monitor", 18, Blue), T(panel?.Address ?? "设备未连接", "bold selectable"), Space(),
            Box("row assistantState", Dot(panel == null ? "#a3b6cf" : Mint), T(panel == null ? "离线" : "已连接", "small dim"))));
        else container.Children.Add(Box("row entry", T(panel?.Address ?? "未连接可同步设置的设备", "bold selectable"), Space(),
            T(panel?.Status ?? "仅本机预览", "small dim")));
        container.Children.Add(deviceTab == 1 ? PanelControls(panel) : AssistantPairing(panel));
        return container;
    }

    Node Picker(string[] labels, int currentIndex, Action<int> choose, int width = 190) => new ComboBox
    {
        ItemsSource = labels, SelectedIndex = currentIndex,
        Style = FieldStyle($"width:{width}px;height:35px;font-size:15px;border-radius:9px"),
        SelectedIndexChanged = i => { if (i >= 0 && i < labels.Length && i != currentIndex) Change(() => choose(i)); }
    };

    Div PanelControls(PanelLink? panel)
    {
        var s = panel?.Settings ?? demo;
        void Set(PanelSettings value) => Apply(panel, value);
        Node Toggle(bool on, Action<bool> action) => new ToggleSwitch
        {
            IsChecked = on, IsCheckedChanged = value => { if (on != value) Change(() => action(value)); }
        };
        Div Step(int value, int min, Action<int> set) => Box("row volume",
            Click("center adjust", () => set(Math.Max(min, value - 5)), T("−")),
            T(value + "%", "volumeValue"), Click("center adjust", () => set(Math.Min(100, value + 5)), T("+")));
        Div Time(int minute, Action<int> set) => Box("row monitorTitle",
            Picker(Hours, minute / 60, h => set(h * 60 + minute % 60), 77), T(":"),
            Picker(Minutes, minute % 60, m => set(minute / 60 * 60 + m), 77));
        Div ThemeChoice(string name, int index)
        {
            bool selected = (panel?.Theme ?? demoTheme) == index;
            string css = "center grow deviceTab" + (selected ? " selected" : "");
            if (selected || panel is { CanSetTheme: false }) return Box(css, T(name, "small"));
            return Click(css, () => Change(() => ApplyTheme(panel, index)), T(name, "small"));
        }
        var themes = Box("row sectionTabs", ThemeChoice("夜间", 0), ThemeChoice("山水", 1), ThemeChoice("纯白", 2), ThemeChoice("圆盘", 3));
        themes.Style = "width:248px";
        return Box("col grow deviceControls",
            Entry("屏幕亮度", Step(s.Light, 5, n => Set(s with { Light = n }))),
            Entry("提示音量", Step(s.Volume, 0, n => Set(s with { Volume = n }))),
            Entry("自动息屏", Picker(["常亮","15 秒","30 秒","1 分钟","2 分钟","5 分钟","10 分钟"],
                s.Timeout, n => Set(s with { Timeout = n }))),
            Entry("定时息屏", Box("row monitorTitle", T(panel?.ClockReady == false ? "等待校时" : "每天 · 北京时间", "small dim"),
                Toggle(s.Scheduled, on => Set(s with { Scheduled = on })))),
            Entry("开始时间", Time(s.Start, n => Set(s with { Start = n }))),
            Entry(s.Start > s.End ? "结束时间 · 次日" : "结束时间", Time(s.End, n => Set(s with { End = n }))),
            Entry("自动旋转", Toggle(s.Rotate, on => Set(s with { Rotate = on }))),
            Entry("提醒亮屏", Toggle(s.Wake, on => Set(s with { Wake = on }))),
            Entry("麦克风增益", Picker(["18 dB","24 dB","30 dB","36 dB"], (s.Gain-6)/2, i => Set(s with { Gain = 6+2*i }))),
            Entry("声纹样式", Picker(["九柱","流光","点阵","回声","声线"], s.Wave, i => Set(s with { Wave = i }))),
            Entry("设备主题", themes),
            T(panel == null ? "未连接设备，修改仅供预览。" : !panel.CanSetTheme ? "更新设备固件后可切换主题。" :
                "修改后自动同步，设备确认后更新预览。", "small dim"));
    }
    static readonly string[] Hours = [.. Enumerable.Range(0,24).Select(i => i.ToString("00"))];
    static readonly string[] Minutes = [.. Enumerable.Range(0,60).Select(i => i.ToString("00"))];

    // A preview contains only display fields. Read the saved profile again when sending.
    sealed record SyncSummary(bool IsHub, string Host, string Model, string Role, string Voice, int Keys, int KeyTotal, string? Issue)
    {
        internal static SyncSummary From(Assistant.AssistantSettings saved)
        {
            if (saved.IsHubMode)
            {
                Uri? hubUri = null;
                try { hubUri = saved.HubEndpoint == "" ? null : saved.HubBaseUri(); } catch { }
                int keys = saved.HubToken.Length > 0 ? 1 : 0;
                string? issue = hubUri == null || keys == 0 ? "请先在「设备管理 → 云端互联」填写 CloudHub 地址和设备 Token" :
                    hubUri.Scheme != "https" || hubUri.IsLoopback ? "CloudHub 站点需要设备可访问的 HTTPS 地址" : null;
                return new(true, hubUri?.Authority ?? "未设置", "云端统一管理", "云端统一管理", "云端统一管理", keys, 1, issue);
            }
            var uri = saved.Endpoint == "" ? null : saved.BaseUri();
            Uri? asrUri = null, ttsUri = null;
            try { asrUri = saved.AsrBaseUri(); } catch { }
            try { ttsUri = saved.TtsBaseUri(); } catch { }
            bool hasChat = saved.Key.Length > 0;
            bool hasAsr = saved.EffectiveAsrKey().Length > 0;
            bool hasTts = saved.EffectiveTtsKey().Length > 0;
            int keysCount = (hasChat ? 1 : 0) + (hasAsr ? 1 : 0) + (hasTts ? 1 : 0);
            string? customIssue = uri == null || !hasChat || !hasAsr || !hasTts ? "请在 AI 助手中完善对话、ASR 和 TTS 接口与密钥" :
                uri.Scheme != "https" || uri.IsLoopback || asrUri?.Scheme != "https" || asrUri.IsLoopback ||
                ttsUri?.Scheme != "https" || ttsUri.IsLoopback ? "对话、ASR 和 TTS 均需设备可访问的 HTTPS 接口" :
                !Assistant.AssistantSettings.SupportsTextTrial(saved.Model) ? "请先选择文字对话模型" : null;
            return uri == null ? new(false, "未设置", "—", "—", "—", keysCount, 3, customIssue) :
                new(false, uri.Authority, saved.Model.Length == 0 ? "未设置" : saved.Model, saved.Role.ToString(), saved.EffectiveVoice(), keysCount, 3, customIssue);
        }
    }
    enum ProfileState { Unknown, Missing, Stored, Active, OtherAddress }

    // The device reports both slots but only the active address, never its credentials.
    static ProfileState DeviceProfile(PanelLink? panel, SyncSummary summary)
    {
        if (panel == null || panel.ProfileMode == "") return ProfileState.Unknown;
        if (panel.ProfileMode == "none") return ProfileState.Missing;
        if (panel.ProfileMode != (summary.IsHub ? "hub" : "custom"))
            return panel.Dual ? ProfileState.Stored : panel.SupportsSwitch ? ProfileState.Missing : ProfileState.Unknown;
        if (panel.ProfileHost == "") return ProfileState.Stored;
        return string.Equals(panel.ProfileHost, summary.Host, StringComparison.OrdinalIgnoreCase)
            ? ProfileState.Active : ProfileState.OtherAddress;
    }

    SyncSummary? syncSummary;
    Assistant.AssistantSettings SavedProfile() => verify
        ? new() { Endpoint = "https://api.example.com/v1", Key = "sample-only", MimoKey = "sample-voice" }
        : mobile.ResolveEffectiveAssistantSettings(Assistant.AssistantSettings.Load(Assistant.AssistantSettings.Location));

    SyncSummary ReadSyncSummary()
    {
        try { return SyncSummary.From(SavedProfile()); }
        catch { return new(false, "—", "—", "—", "—", 0, 3, "配置读取失败，请重新保存 AI 助手配置"); }
    }

    Div AssistantPairing(PanelLink? panel)
    {
        var summary = syncSummary ??= ReadSyncSummary();
        int stage = panel?.PairStage ?? 0;
        if (stage == 7 && Environment.TickCount64 - panel!.PairSent > 6000) stage = 0;
        if (stage != 8) ClearSecrets();

        void Request(byte op)
        {
            bool sent = panel != null && voice.RequestPair(panel.Id, op);
            warning = sent ? "" : "发送失败，请检查连接或结束录音";
            ClearSecrets();
            if (!sent) ShowToast(warning, ToastLevel.Warn);
            else Invalidate();
        }
        void Upload()
        {
            if (panel == null) return;
            try
            {
                var saved = SavedProfile();
                if (SyncSummary.From(saved) != summary)
                {
                    syncSummary = null;
                    warning = "配置已更改，请核对后再同步";
                    ShowToast(warning, ToastLevel.Warn);
                    return;
                }
                bool sent = voice.SubmitPair(panel.Id, stage, pairingKey, key =>
                {
                    var packet = AssistantProfilePacket.Seal(key, saved);
                    if (!verify && panel.SupportsSwitch) ProfileSwitch.Remember(key);
                    return packet;
                });
                warning = sent ? "" : "发送失败，请检查连接并重新配对";
                if (sent) ClearSecrets();
                if (!sent) ShowToast(warning, ToastLevel.Error);
                else Invalidate();
            }
            catch (ArgumentException error) { warning = error.Message; ShowToast(warning, ToastLevel.Error); }
            catch (Exception) { warning = "配置读取失败，请重新保存 AI 助手配置"; ShowToast(warning, ToastLevel.Error); }
        }

        var compact = ContentHeight < 940;
        var profile = DeviceProfile(panel, summary);
        string scheme = summary.IsHub ? "CloudHub 站点" : "自定义方案";
        bool stored = profile is ProfileState.Active or ProfileState.Stored;
        bool busy = stage is 7 or 8 or 9;
        bool showSaved = !busy && stored;
        bool switchReady = !busy && panel is { CanSwitch: true } &&
            ProfileSwitch.Available(panel.SwitchId, SwitchFolder);
        bool switching = panel?.Switching == true;
        var step = stage switch { 8 => 2, 9 or 11 => 3, _ => 1 };
        var hint = stage switch
        {
            4 => "本次配对已取消或过期，原有配置不变",
            5 => "配对码或配置无效，请重新配对",
            6 => "请退出设备设置菜单，确认固件已更新",
            7 => "正在等待设备响应…",
            8 => "请输入设备显示的 8 位配对码，3 分钟内有效",
            9 => "配置已加密发送，请在 60 秒内轻点设备确认",
            11 => "保存失败，请检查设备剩余空间",
            _ when switching => "正在切换，等待设备确认…",
            _ when profile == ProfileState.OtherAddress => "本机与设备地址不同，同步后将使用本机地址",
            _ when switchReady => "切换已保存的方案无需重新配对",
            _ when stored && panel is { Dual: true } => "可在设备上切换方案，或重新配对授权本机切换",
            _ when stored => "仅在本机配置有改动时需要重新同步",
            10 when profile == ProfileState.Unknown => "上次同步成功，设备尚未上报当前方案",
            _ => "请求配对后，设备会显示 8 位配对码"
        };
        if (!busy && !switching && summary.Issue != null) hint = summary.Issue;
        if (stage is 0 or 10 && panel != null && !switching && SwitchError(panel) is { Length: > 0 } error) hint = error;
        if (panel == null) hint = voice.Panels.Length == 0 ? "请先将设备连接到这台电脑" : "请先选择要同步的设备";
        if (warning.Length != 0) hint = warning;
        Div Step(int index, string name)
        {
            bool done = step > index;
            bool current = step == index && !done && panel != null;
            return Box("row syncStep",
                Box("center stepNumber" + (done ? " complete" : current ? " active" : ""), T(done ? "✓" : index.ToString())),
                T(name, current ? "small bold" : "small dim"));
        }
        Div Field(string icon, string name, string value)
        {
            int maxUnits = window.ClientSize.Width / (window.Host?.ContentScale ?? 1) > 1450 ? 40 : 28;
            int used = 0, cut = value.Length;
            for (int i = 0; i < value.Length; i++)
            {
                int w = value[i] > 127 ? 2 : 1;
                if (used + w > maxUnits) { cut = i; break; }
                used += w;
            }
            if (cut < value.Length)
                value = value[..(cut > 1 && char.IsHighSurrogate(value[cut - 1]) ? cut - 1 : Math.Max(1, cut - 1))] + "…";
            return Box("row syncField", Art(icon, 18, Blue), T(name, "small dim"), Space(), T(value, "small bold selectable"));
        }

        string status = stage == 10 ? "上次同步成功" : profile == ProfileState.Active
            ? "设备已启用此方案" : $"设备已保存{(summary.IsHub ? "站点" : "自定义")}方案";
        var progress = showSaved
            ? Box("row center syncSteps", Box("center stepNumber complete", T("✓")),
                T(status, "bold"))
            : Box("row syncSteps", Step(1, "请求配对"), Box("grow stepLine"), Step(2, "输入配对码"),
                Box("grow stepLine"), Step(3, "设备确认"));
        var flow = Box("col syncFlow", progress,
            T(hint, "syncHint small " + (warning.Length != 0 || stage is 5 or 6 or 11 ? "error" : "dim")));
        if (stage == 8)
            flow.Children.Add(new AwAUI.UI.Input
            {
                Key = "syncPin", Value = pairingKey, OnInput = e => pairingKey = e.Value,
                InputType = "password", IsSensitive = true, Placeholder = "8 位数字配对码",
                Style = FieldStyle("width:100%;height:40px;font-size:16px;border-radius:8px;padding:0 9px")
            });
        var actions = Box("row syncActions");
        if (stage is 8 or 9)
            actions.Children.Add(Click("center assistantBtn light" + (stage == 9 ? " grow" : ""), () => Request(3), T("取消配对")));
        if (stage != 9)
        {
            var action = stage switch
            {
                8 => "加密同步配置", 7 => "正在请求配对…", 4 or 5 or 6 or 11 => "重新请求配对",
                _ when stored => "重新同步配置",
                _ when profile == ProfileState.OtherAddress => "更新设备配置",
                _ => "请求助手配对"
            };
            bool disabled = stage == 7 || panel == null || switching;
            if (!disabled && !busy && summary.Issue != null) action = summary.IsHub ? "前往云端互联配置" : "前往 AI 助手配置";
            var style = showSaved || switchReady ? " light" : " assistantPrimary";
            actions.Children.Add(disabled ? Box("center grow assistantBtn assistantMuted", T(action)) :
                Click("row center grow assistantBtn" + style, () =>
                {
                    if (stage == 8) Upload();
                    else if (summary.Issue != null) { if (summary.IsHub) GoDeviceCategory(2); else Go(8); }
                    else Request(6);
                }, T(action)));
            if (switchReady || switching)
            {
                var other = panel!.ProfileMode == "hub" ? "自定义" : "站点";
                actions.Children.Add(switching ? Box("center grow assistantBtn assistantMuted", T("切换中…")) :
                    Click("center grow assistantBtn assistantPrimary", () =>
                    {
                        warning = "";
                        SwitchRound(panel);
                    }, T("切换到" + other)));
            }
        }
        flow.Children.Add(actions);
        string current = panel?.ProfileMode switch
        {
            "hub" => "当前使用 · CloudHub 站点",
            "custom" => "当前使用 · 自定义方案",
            _ => "设备 AI 助手"
        };
        string address = panel is { ProfileHost.Length: > 0, ProfileMode: "hub" or "custom" }
            ? panel.ProfileHost : panel?.ProfileLabel ?? (voice.Panels.Length == 0 ? "设备未连接" : "请选择设备");
        string saved = panel?.ProfileMode switch
        {
            "hub" or "custom" when panel.Dual => "站点和自定义",
            "hub" => "站点", "custom" => "自定义", "none" => "未配置", _ => "未知"
        };
        var config = Box("col syncConfig",
            Box("row syncLabel", T($"本机配置 · {scheme}", "bold"), Space(),
                busy ? T(stage == 9 ? "等待设备确认" : "配对中", "note dim") :
                    Click("row link", () => { if (summary.IsHub) GoDeviceCategory(2); else Go(8); }, T(summary.IsHub ? "云端互联" : "编辑配置"), Art("ChevronRight", 15, Blue))),
            Field("Wifi", "设备已存方案", saved));
        if (summary.IsHub)
        {
            config.Children.Add(Field("Cable", "站点地址", summary.Host));
            config.Children.Add(Field("Settings", "设备 Token", summary.Keys > 0 ? "已配置" : "未配置"));
        }
        else
        {
            config.Children.Add(Field("Cable", "对话接口", summary.Host));
            config.Children.Add(Field("MessageSquareMore", "对话模型", summary.Model));
            config.Children.Add(Field("AudioLines", "朗读音色", summary.Voice));
            config.Children.Add(Field("Settings", "API 密钥", $"已配置 {summary.Keys} / {summary.KeyTotal}"));
        }
        return Box("col grow split syncBody" + (compact ? " compact" : ""),
            Box("row syncIntro", Box("center syncIcon", Art("Assistant", 26, Blue)),
                Box("col grow syncTitle", T(current, "syncHeading"), T(address, "small dim selectable"))),
            config, flow,
            Box("col syncFoot", T("站点地址、模型、角色、音色和密钥均加密传输。建议使用限额密钥或独立设备 Token。", "note dim"),
                T("清除配置请到设备「设置 → 更多设置 → AI 助手」。", "note dim")));
    }
}
