using AwAUI.Controls;
using AwAUI.Platform;
using AwAUI.UI;
using DeskHub.Assistant;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    static readonly (Capability Id, string Name, string Icon, string Hint)[] Probes =
    [
        (Capability.Chat, "文字对话", "MessageSquareMore", "检查对话模型的文字回复"),
        (Capability.Stream, "流式输出", "AudioLines", "检查 SSE 增量内容"),
        (Capability.Audio, "音频输入", "Mic", "让对话模型听写测试录音"),
        (Capability.Transcribe, "语音识别", "Radio", "检查 ASR 接口听写测试录音"),
        (Capability.Speak, "语音合成", "Play", "检查 TTS 接口返回的语音"),
        (Capability.Tool, "工具调用", "Blocks", "检查函数调用，不执行工具")
    ];
    AssistantSettings? draft;
    string switchNote = "";
    long switchPanel;
    string? SwitchFolder => verify ? Path.GetFullPath("obj/verification/round-keys") : null;

    enum AssistantTab { Connection, Asr, Speech, Role }
    AssistantTab assistantTab;
    bool speechTab => assistantTab == AssistantTab.Speech;
    bool asrTab => assistantTab == AssistantTab.Asr;
    bool pickModel, savedKey, savedMimoKey;
    string? typingKey;
    string[] assistantModels = [];
    string configNote = "";
    string connection = "";
    string hubStatus = "";
    bool configError, connectionError, hubError;
    readonly Dictionary<Capability, ProbeResult> results = [];
    CancellationTokenSource? probeRun;
    Capability? currentProbe;

    AssistantSettings EffectiveAssistant(AssistantSettings raw) =>
        raw.IsHubMode && !verify ? mobile.ResolveEffectiveAssistantSettings(raw) : raw;

    void LoadAssistant()
    {
        if (draft != null) return;
        try
        {
            draft = verify ? new() { Endpoint = "https://api.example.com/v1", Key = "demo-test-credential-1234" } :
                AssistantSettings.Load(AssistantSettings.Location);
            var effective = EffectiveAssistant(draft);
            configError = false;
            savedKey = draft.Key != "";
            savedMimoKey = draft.EffectiveAsrKey() != "" || draft.EffectiveTtsKey() != "";
            configNote = effective.IsHubMode
                ? (effective.HubToken == "" ? "请先在「设备管理 → 云端互联」配置站点与 Token" : "已共用「设备管理 → 云端互联」的 CloudHub 配置")
                : (draft.Key == "" ? "仅保存在当前 Windows 账户" : "已加密保存在本机");
        }
        catch
        {
            draft = new();
            configError = true;
            configNote = "读取失败，请重新配置";
        }
    }

    void StopAssistant()
    {
        EndTrial();
        voiceSamples.Clear();
        if (probeRun == null) return;
        probeRun.Cancel();
        probeRun = null;
        currentProbe = null;
        connectionError = false;
        connection = "已停止检测";
    }

    void EditAssistant(AssistantSettings value)
    {
        if (probeRun != null || trialRun != null || previewRun != null || draft == value) return;
        EndTrial();
        bool changedUrl = value.Endpoint != draft!.Endpoint;
        bool changedHub = value.HubEndpoint != draft.HubEndpoint || value.HubToken != draft.HubToken;
        if (changedUrl || value.Key != draft.Key || value.MimoKey != draft.MimoKey || value.TtsKey != draft.TtsKey || value.TtsProvider != draft.TtsProvider)
            voiceSamples.Clear();
        if (changedUrl || value.Key != draft.Key)
        {
            if (changedUrl) typingKey = null;
            assistantModels = [];
            pickModel = savedKey = false;
            connectionError = false;
            connection = "";
        }
        if (changedHub) { hubStatus = ""; hubError = false; }
        if (value.MimoKey != draft.MimoKey || value.AsrKey != draft.AsrKey || value.TtsKey != draft.TtsKey)
            savedMimoKey = false;
        results.Clear();
        configError = false;
        configNote = changedUrl && draft.Key != "" ? "地址已变更，请重新填写密钥" : "更改尚未保存";
        draft = changedUrl ? value with { Key = "" } : value;
        Invalidate();
    }

    AssistantSettings? ValidateAssistant(bool testing)
    {
        try
        {
            var settings = EffectiveAssistant(draft!).Normalize();
            if (settings.IsHubMode)
            {
                if (settings.HubToken == "") throw new ArgumentException("请先在「设备管理 → 云端互联」配置 CloudHub 设备 Token");
                return settings;
            }
            if (testing && settings.Key == "") throw new ArgumentException("请填写对话 API Key");
            if (settings.Model != "" && !AssistantSettings.SupportsTextTrial(settings.Model))
                throw new ArgumentException("请选择文字对话模型");
            if (settings.Model == "" && !testing) throw new ArgumentException("请填写对话模型");
            return settings;
        }
        catch (ArgumentException e)
        {
            configError = true;
            configNote = e.Message;
            if (!draft!.IsHubMode)
            {
                if (e is RolePromptException) assistantTab = AssistantTab.Role;
                else if (e.Message.Contains("ASR")) assistantTab = AssistantTab.Asr;
                else if (e.Message.Contains("TTS") || e.Message.Contains("MiMo")) assistantTab = AssistantTab.Speech;
                else assistantTab = AssistantTab.Connection;
            }
            ShowToast(e.Message, ToastLevel.Error);
            return null;
        }
    }

    void SaveAssistant() => Change(() =>
    {
        if (probeRun != null || ValidateAssistant(false) is not { } settings) return;
        try
        {
            if (!verify) settings.Save(AssistantSettings.Location);
            draft = settings;
            syncSummary = null;
            typingKey = null;
            savedKey = settings.Key != "";
            savedMimoKey = settings.EffectiveAsrKey() != "" || settings.EffectiveTtsKey() != "";
            configNote = settings.IsHubMode
                ? "已保存方案（共用设备管理 · 云端互联配置）"
                : (savedKey || savedMimoKey ? "已加密保存在本机（自定义方案）" : "已保存，未保留密钥");
            configError = false;
            ShowToast(configNote, ToastLevel.Info);
        }
        catch { configError = true; configNote = "保存失败，请检查本机权限"; ShowToast(configNote, ToastLevel.Error); }
    });

    void TestAssistant(Capability? single = null)
    {
        if (probeRun != null) return;
        AssistantSettings settings;
        if (single == Capability.Hub || (single == null && draft!.IsHubMode))
        {
            single = Capability.Hub;
            try
            {
                settings = EffectiveAssistant(draft! with { Mode = "hub" }).Normalize();
                if (settings.HubToken == "") throw new ArgumentException("请先在「设备管理 → 云端互联」配置 CloudHub 设备 Token");
            }
            catch (ArgumentException e)
            {
                configNote = e.Message;
                configError = true;
                ShowToast(e.Message, ToastLevel.Error);
                return;
            }
        }
        else if (single == Capability.Transcribe)
        {
            try
            {
                settings = draft!;
                if (settings.EffectiveAsrKey() == "") throw new ArgumentException("请填写 ASR API Key");
                _ = settings.AsrBaseUri();
            }
            catch (ArgumentException e)
            {
                configNote = e.Message;
                configError = true;
                assistantTab = AssistantTab.Asr;
                ShowToast(e.Message, ToastLevel.Error);
                return;
            }
        }
        else if (single == Capability.Speak)
        {
            try
            {
                settings = draft!;
                if (settings.EffectiveTtsKey() == "") throw new ArgumentException("请填写 TTS API Key");
                _ = settings.TtsBaseUri();
            }
            catch (ArgumentException e)
            {
                configNote = e.Message;
                configError = true;
                assistantTab = AssistantTab.Speech;
                ShowToast(e.Message, ToastLevel.Error);
                return;
            }
        }
        else if (ValidateAssistant(true) is { } validated) settings = validated;
        else { Invalidate(); return; }

        if (configError) { configNote = "请记得保存配置"; configError = false; }
        var tests = single is { } one ? [one] : Probes.Select(p => p.Id).ToArray();
        foreach (var test in tests) results.Remove(test);
        if (single == Capability.Models) { assistantModels = []; pickModel = false; connection = ""; connectionError = false; }
        if (single == Capability.Hub) { hubStatus = ""; hubError = false; }
        currentProbe = tests[0];
        var run = probeRun = new CancellationTokenSource();
        var token = run.Token;
        Invalidate();
        _ = Task.Run(async () =>
        {
            try
            {
                var probe = new AssistantProbe(settings);
                foreach (var test in tests)
                {
                    token.ThrowIfCancellationRequested();
                    post(() => { if (run == probeRun) Change(() => currentProbe = test); });
                    ProbeResult result;
                    try { result = await probe.Run(test, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch { result = new(false, "请求失败"); }
                    post(() =>
                    {
                        if (run != probeRun) return;
                        results[test] = result;
                        if (test == Capability.Models)
                        {
                            assistantModels = result.Models?.Where(AssistantSettings.SupportsTextTrial).ToArray() ?? [];
                            pickModel = assistantModels.Contains(draft!.Model);
                            connection = result.Message;
                            connectionError = !result.Passed;
                            ShowToast(result.Message, result.Passed ? ToastLevel.Info : ToastLevel.Error);
                        }
                        else if (test == Capability.Hub)
                        {
                            hubStatus = result.Message;
                            hubError = !result.Passed;
                            ShowToast(result.Message, result.Passed ? ToastLevel.Info : ToastLevel.Error);
                        }
                        else
                        {
                            Invalidate();
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                post(() =>
                {
                    if (run == probeRun) { probeRun = null; currentProbe = null; Invalidate(); }
                    run.Dispose();
                });
            }
        });
    }

    void OpenSync()
    {
        deviceCategory = DevCatEsp32;
        deviceTab = 2;
        Go(3);
    }

    void SaveAndSync()
    {
        if (ValidateAssistant(false) is not { } candidate) { Invalidate(); return; }
        var summary = SyncSummary.From(candidate);
        if (summary.Issue != null)
        {
            configError = true;
            configNote = summary.Issue;
            ShowToast(summary.Issue, ToastLevel.Error);
            return;
        }
        SaveAssistant();
        if (configError) return;
        var panel = ActivePanel;
        bool needsSelection = voice.Panels.Length > 1 && chosenDevice == 0;
        OpenSync();
        if (needsSelection) { warning = "请核对目标设备，再请求配对"; ShowToast(warning, ToastLevel.Warn); return; }
        if (panel != null && panel.PairStage is not (7 or 8 or 9) && !panel.Switching &&
            !voice.RequestPair(panel.Id, 6)) { warning = "请结束录音或检查连接后重试"; ShowToast(warning, ToastLevel.Warn); }
    }

    string SwitchError(PanelLink panel)
    {
        if (switchPanel == panel.Id && switchNote != "") return switchNote;
        if (!panel.Switching && panel.SwitchSent != 0) return "未收到确认，请检查连接";
        return panel.SwitchFailed ? "未切换，请退出设备菜单或结束对话" : "";
    }

    void SwitchRound(PanelLink target)
    {
        switchPanel = target.Id;
        switchNote = "";
        try
        {
            var packet = ProfileSwitch.Command(target.SwitchId, target.Challenge, target.ProfileMode == "custom", SwitchFolder);
            if (!voice.SwitchProfile(target, packet)) switchNote = "设备状态已变化，请重试";
            else _ = RefreshSwitchTimeout(target.Id);
        }
        catch { switchNote = "切换授权不可用，请重新配对"; }
        if (switchNote != "") ShowToast(switchNote, ToastLevel.Warn);
        else Invalidate();
    }

    async Task RefreshSwitchTimeout(long id)
    {
        await Task.Delay(6100).ConfigureAwait(false);
        post(() => { if (ActivePanel?.Id == id) Invalidate(); });
    }

    Div AssistantPage()
    {
        var s = draft!;
        bool hubMode = s.IsHubMode;
        bool previewing = previewRun != null;
        bool busy = probeRun != null || trialRun != null || previewing;
        bool compact = window.ClientSize.Width / (window.Host?.ContentScale ?? 1) < 1060;
        var shortPage = ContentHeight < 700;
        var fieldBase = FieldStyle($"width:100%;height:{(shortPage ? 32 : 36)}px;font-size:14px;border-radius:8px;");
        var fieldStyle = fieldBase + "padding:0 9px";

        Node Input(string key, string value, string hint, Action<string> set) => new TextBox
        {
            Key = key, Text = value, IsReadOnly = busy,
            Watermark = hint, TextChanged = set, Style = fieldBase
        };
        Node KeyInput(string id, string value, string hint, Action<string> set)
        {
            bool typing = typingKey == id;
            return new AwAUI.UI.Input
            {
                Key = id, InputType = "password", IsSensitive = true, ReadOnly = busy,
                Style = fieldStyle,
                Value = typing ? value : "",
                Placeholder = value.Length == 0 ? hint : AssistantSettings.MaskKey(value),
                OnInput = e =>
                {
                    typingKey = e.Value.Length == 1 || (typingKey == id && e.Value.Length > 0) ? id : null;
                    if (value == e.Value) Invalidate();
                    else set(e.Value);
                },
                OnBlur = _ => { if (typingKey == id) Change(() => typingKey = null); }
            };
        }
        Div Field(string name, Node input, Node? link = null) =>
            Box("col assistantField", Box("row", T(name, "bold small"), Space(), link ?? Box("")), input);
        Div Btn(string label, Action act, bool primary = false, bool enabled = true)
        {
            string css = "row center assistantBtn" + (enabled ? primary ? " assistantPrimary" : " light" : " assistantMuted");
            return enabled ? Click(css, act, T(label)) : Box(css, T(label));
        }
        Div SchemeTab(string label, bool isHub) => Click("center grow deviceTab" + (hubMode == isHub ? " selected" : ""),
            () => { if (!busy && hubMode != isHub) { StopPreview(); EditAssistant(s with { Mode = isHub ? "hub" : "custom" }); } }, T(label));
        Div Tab(string label, AssistantTab tab) => Click("center grow deviceTab" + (assistantTab == tab ? " selected" : ""),
            () => Change(() => { if (tab != AssistantTab.Speech) StopPreview(); assistantTab = tab; }), T(label));

        Div BuildHubFields()
        {
            var eff = EffectiveAssistant(s with { Mode = "hub" });
            bool hasUrl = !string.IsNullOrWhiteSpace(eff.HubEndpoint);
            bool hasTok = !string.IsNullOrWhiteSpace(eff.HubToken);
            bool ready = hasUrl && hasTok;
            string badgeText = mobile.RelayConnected ? "云端在线" : ready ? "已配置" : "未配置";
            string badgeCss = mobile.RelayConnected ? "mint" : ready ? "blue" : "gray";

            return Box("col grow assistantFields",
                Box("col syncConfig sharedCloudCard",
                    Box("row syncLabel",
                        T("共用云端互联配置", "bold"),
                        new Div { Style = "width:8px" },
                        Box("center devCatBadge " + badgeCss, T(badgeText)),
                        Space(),
                        !busy ? Click("row link", () => GoDeviceCategory(2), T("去修改"), Art("ChevronRight", 15, ThemeBlue)) : Box("")),
                    Box("row syncField",
                        Art("Cable", 18, ThemeBlue),
                        T("站点地址", "small dim"),
                        Space(),
                        T(hasUrl ? eff.HubEndpoint : "尚未配置", "small bold selectable")),
                    Box("row syncField",
                        Art("Settings", 18, ThemeBlue),
                        T("设备 Token", "small dim"),
                        Space(),
                        T(hasTok ? AssistantSettings.MaskKey(eff.HubToken) : "尚未配置", "small bold"))),
                Box("row status",
                    Btn("前往云端互联配置", () => GoDeviceCategory(2), enabled: !busy),
                    Btn("测试连接", () => TestAssistant(Capability.Hub), enabled: !busy && ready),
                    T(currentProbe == Capability.Hub ? "正在连接…" : hubStatus == "" ? (ready ? "验证共用站点连接" : "请先在云端互联填写") : hubStatus,
                        "grow note hint selectable " + (hubError ? "error" : "dim"))),
                Box("col assistantGuide",
                    T("云端站点方案（推荐）", "bold small"),
                    T("统一共用「设备管理 → 云端互联」的 CloudHub 站点地址与设备 Token，此处不再单独配置；在云端互联修改后，AI 助手、ESP32 桌面屏同步与手机远控将自动生效。", "dim note hint")));
        }

        Div BuildCustomFields()
        {
            if (assistantTab == AssistantTab.Role)
            {
                var role = s.Role;
                bool over = role.Prompt.Length > AssistantRole.Limit;
                var choice = new ComboBox
                {
                    ItemsSource = AssistantRole.Names, SelectedIndex = role.Selected,
                    IsEnabled = !busy && !over, Style = fieldStyle,
                    SelectedIndexChanged = i =>
                    {
                        if (i >= 0 && i < AssistantRole.Names.Length && i != role.Selected)
                            EditAssistant(s with { Role = role with { Selected = i } });
                    }
                };
                var prompt = new AwAUI.UI.TextArea
                {
                    Key = "assistant-role-" + role.Selected, Value = role.Prompt, ReadOnly = busy,
                    Placeholder = "写下助手的身份、性格、称呼和说话方式…",
                    OnInput = e => EditAssistant(s with { Role = role.Edit(e.Value) }),
                    OnKeyDown = e =>
                    {
                        if (!e.HasPrimaryModifier || e.PhysicalKey is not (PhysicalKey.Home or PhysicalKey.End) ||
                            e.Target is not InputElement input) return;
                        int pos = e.PhysicalKey == PhysicalKey.Home ? 0 : role.Prompt.Length;
                        input.SetSelectionRange((e.Modifiers & KeyModifiers.Shift) != 0 ? input.SelectionAnchor : pos, pos);
                        e.PreventDefault();
                    },
                    Style = FieldStyle("flex:1;min-height:95px;width:100%;font-size:14px;line-height:22px;white-space:pre-wrap;border-radius:8px;padding:6px 9px;overflow:auto")
                };
                string label = role.Selected == 2 ? "清空" : "恢复默认";
                var reset = !busy && role.Prompt != role.Default
                    ? Click("assistantLink", () => EditAssistant(s with { Role = role.Edit(role.Default) }), T(label))
                    : Box("assistantDisabled", T(label));
                return Box("col grow assistantFields",
                    choice, Box("row", T("角色提示词", "bold small"), Space(), reset),
                    prompt,
                    Box("row", T(over ? "请缩短提示词再切换角色" : "自定义模式发送给对话模型", over ? "note error" : "note dim"),
                        Space(), T($"{role.Prompt.Length} / {AssistantRole.Limit}", over ? "note error" : "note dim")));
            }

            if (assistantTab == AssistantTab.Asr)
            {
                string[] protos = ["小米 MiMo ASR", "OpenAI Whisper (/audio/transcriptions)"];
                var protoBox = new ComboBox
                {
                    ItemsSource = protos, IsEnabled = !busy, SelectedIndex = s.IsOpenAiAsr ? 1 : 0, Style = fieldStyle,
                    SelectedIndexChanged = i =>
                    {
                        if (i == 0 && s.IsOpenAiAsr) EditAssistant(s with { AsrProvider = "mimo", AsrEndpoint = AssistantSettings.DefaultMimoEndpoint, AsrModel = "mimo-v2.5-asr" });
                        else if (i == 1 && !s.IsOpenAiAsr) EditAssistant(s with { AsrProvider = "openai_whisper", AsrEndpoint = "https://api.openai.com/v1", AsrModel = "whisper-1" });
                    }
                };
                string shownAsrKey = s.AsrKey != "" ? s.AsrKey : s.MimoKey;
                return Box("col grow assistantFields",
                    Field("协议类型", protoBox),
                    Field("接口地址", Input("asr-url", s.AsrEndpoint == "" ? AssistantSettings.DefaultMimoEndpoint : s.AsrEndpoint, "https://api.xiaomimimo.com/v1",
                        v => EditAssistant(s with { AsrEndpoint = v }))),
                    Field("API Key", KeyInput("asr-key", shownAsrKey, "用于语音识别", v => EditAssistant(s with { AsrKey = v, MimoKey = s.IsOpenAiAsr ? s.MimoKey : v })),
                        !busy && shownAsrKey != "" ? Click("assistantLink", () => EditAssistant(s with { AsrKey = "", MimoKey = "" }), T("清空")) : null),
                    Field("模型名称", Input("asr-model", s.AsrModel, "mimo-v2.5-asr / whisper-1", v => EditAssistant(s with { AsrModel = v }))));
            }

            if (assistantTab == AssistantTab.Speech)
            {
                string[] protos = ["小米 MiMo TTS", "OpenAI Speech (/audio/speech)"];
                var protoBox = new ComboBox
                {
                    ItemsSource = protos, IsEnabled = !busy, SelectedIndex = s.IsOpenAiTts ? 1 : 0, Style = fieldStyle,
                    SelectedIndexChanged = i =>
                    {
                        if (i == 0 && s.IsOpenAiTts) EditAssistant(s with { TtsProvider = "mimo", TtsEndpoint = AssistantSettings.DefaultMimoEndpoint, TtsModel = "mimo-v2.5-tts", MimoVoice = "冰糖" });
                        else if (i == 1 && !s.IsOpenAiTts) EditAssistant(s with { TtsProvider = "openai_speech", TtsEndpoint = "https://api.openai.com/v1", TtsModel = "tts-1", MimoVoice = "coral" });
                    }
                };
                var voices = s.IsOpenAiTts ? AssistantSettings.OpenAiVoices : AssistantSettings.Voices;
                var voicePicker = new ComboBox
                {
                    ItemsSource = voices, IsEnabled = !busy, SelectedIndex = Math.Max(0, Array.IndexOf(voices, s.EffectiveVoice())), Style = fieldStyle,
                    SelectedIndexChanged = i => { if (i >= 0 && i < voices.Length) EditAssistant(s with { MimoVoice = voices[i] }); }
                };
                var previewBtn = busy && !previewing ? Btn("试听", TogglePreview, enabled: false) :
                    Click("row center assistantBtn light assistantState", TogglePreview,
                        Art(previewing ? "Square" : "Play", 16, Blue), T(previewing ? "停止" : "试听"));
                string shownTtsKey = s.TtsKey != "" ? s.TtsKey : s.MimoKey;
                return Box("col grow assistantFields",
                    Field("协议类型", protoBox),
                    Field("接口地址", Input("tts-url", s.TtsEndpoint == "" ? AssistantSettings.DefaultMimoEndpoint : s.TtsEndpoint, "https://api.xiaomimimo.com/v1",
                        v => EditAssistant(s with { TtsEndpoint = v }))),
                    Field("API Key", KeyInput("mimo-key", shownTtsKey, "用于语音合成（留空可复用 ASR 密钥）", v => EditAssistant(s with { TtsKey = v, MimoKey = s.IsOpenAiTts ? s.MimoKey : v })),
                        !busy && shownTtsKey != "" ? Click("assistantLink", () => EditAssistant(s with { TtsKey = "", MimoKey = "" }), T("清空")) : null),
                    Field("模型名称", Input("tts-model", s.TtsModel, "mimo-v2.5-tts / tts-1", v => EditAssistant(s with { TtsModel = v }))),
                    Field("朗读音色", Box("row trialButtons", Box("grow", voicePicker), previewBtn)),
                    T(!previewError && previewNote != "" ? previewNote : "点击「保存并同步到设备」更新设备上的配置。", "note hint dim"));
            }

            // Connection (Chat LLM)
            string[] chatModes = ["OpenAI Chat Completions", "OpenAI Responses API"];
            var chatModeBox = new ComboBox
            {
                ItemsSource = chatModes, IsEnabled = !busy, SelectedIndex = s.UseResponsesApi ? 1 : 0, Style = fieldStyle,
                SelectedIndexChanged = i => EditAssistant(s with { ChatApiMode = i == 1 ? "responses" : "chat_completions" })
            };
            Node modelField = pickModel && assistantModels.Length != 0 ? new ComboBox
            {
                ItemsSource = assistantModels, IsEnabled = !busy, SelectedIndex = Array.IndexOf(assistantModels, s.Model),
                Placeholder = "选择对话模型", Style = fieldStyle,
                SelectedIndexChanged = i => { if (i >= 0 && i < assistantModels.Length) EditAssistant(s with { Model = assistantModels[i] }); }
            } : Input("chat", s.Model, "模型 ID", v => EditAssistant(s with { Model = v }));

            return Box("col grow assistantFields",
                Field("协议类型", chatModeBox),
                Field("接口地址", Input("url", s.Endpoint, "https://api.xiaomimimo.com/v1", v => EditAssistant(s with { Endpoint = v }))),
                Field("API Key", KeyInput("key", s.Key, "填写对话接口密钥", v => EditAssistant(s with { Key = v })),
                    !busy && s.Key != "" ? Click("assistantLink", () => EditAssistant(s with { Key = "" }), T("清空")) : null),
                Field("模型名称", modelField, !busy && assistantModels.Length > 0 ?
                    Click("assistantLink", () => Change(() => pickModel = !pickModel), T(pickModel ? "手动输入" : "从列表选择")) : null),
                Box("row status", Btn("拉取模型", () => TestAssistant(Capability.Models), enabled: !busy),
                    T(currentProbe == Capability.Models ? "正在连接…" : connection == "" ? "获取 /v1/models" : connection,
                        "note selectable " + (connectionError ? "error" : "dim"))));
        }

        var panel = ActivePanel;
        bool pairing = panel?.PairStage is 7 or 8 or 9;
        bool canSync = !busy && !pairing && panel is { Switching: false };
        bool multiple = voice.Panels.Length > 1;
        Div CurrentProfile()
        {
            bool site = panel?.ProfileMode == "hub";
            bool configured = panel?.ProfileMode is "hub" or "custom";
            string other = site ? "自定义" : "站点";
            string name = panel == null ? "设备未连接" :
                !configured ? (panel.ProfileMode == "none" ? "设备尚未配置" : "等待设备上报") :
                site ? "CloudHub 站点" : "自定义直连";
            string detail = panel == null ? "连接后显示设备正在使用的方案" :
                !panel.SupportsSwitch ? "更新设备固件后可一键切换" :
                !configured ? "同步后即可开始对话" : panel.ProfileHost;
            string action = "设备管理";
            Action run = OpenSync;
            bool enabled = !busy;
            if (panel?.SupportsSwitch == true)
            {
                if (panel.Switching) { action = "切换中…"; enabled = false; }
                else if (pairing) action = "继续配对";
                else if (panel.Dual && panel.CanSwitch && ProfileSwitch.Available(panel.SwitchId, SwitchFolder))
                {
                    action = "切换到" + other;
                    run = () => SwitchRound(panel);
                }
                else if (panel.Dual)
                {
                    detail = "请在设备切换，或重新配对授权";
                    action = "重新配对";
                }
                else if (configured && hubMode == site)
                {
                    action = "配置" + other;
                    run = () => EditAssistant(s with { Mode = site ? "custom" : "hub" });
                }
                else
                {
                    action = "同步" + (hubMode ? "站点" : "自定义");
                    run = SaveAndSync;
                }
                if (SwitchError(panel) is { Length: > 0 } error) detail = error;
            }
            if (multiple && panel != null && chosenDevice == 0)
            {
                action = "选择设备";
                detail = "已连接多台设备，请先选择";
                name = "等待选择设备";
                run = OpenSync;
            }
            else if (multiple && panel != null) detail = panel.Address + " · " + detail;
            if (detail.Length > (compact ? 22 : 36)) detail = detail[..(compact ? 21 : 35)] + "…";
            return Box("row assistantGuide assistantRow",
                Box("col grow tasktext",
                    Box("row assistantState", Dot(panel == null || !configured ? "#97aac4" : !site ? Blue : Mint),
                        T(name, "bold small")),
                    T(detail, "note dim selectable")),
                Btn(action, run, panel != null, enabled));
        }

        var fields = hubMode ? BuildHubFields() : BuildCustomFields();
        fields.Style = $"gap:{(shortPage ? 6 : 11)}px";

        var leftChildren = new List<Node>
        {
            Box("row", T("编辑方案", "h2"), Space(), T("编辑不会切换设备方案", "dim note")),
            Box("row sectionTabs", SchemeTab("CloudHub 站点", true), SchemeTab("自定义配置", false))
        };
        if (!hubMode)
        {
            leftChildren.Add(Box("row sectionTabs",
                Tab("文本对话", AssistantTab.Connection),
                Tab("ASR", AssistantTab.Asr),
                Tab("TTS", AssistantTab.Speech),
                Tab("角色", AssistantTab.Role)));
        }
        leftChildren.Add(fields);
        if (!configError && !string.IsNullOrWhiteSpace(configNote))
            leftChildren.Add(T(configNote, "note dim"));
        leftChildren.Add(Box("row assistantRow",
            Click("center grow assistantBtn light" + (busy ? " assistantMuted" : ""),
                () => { if (!busy) SaveAssistant(); }, T("保存到本机")),
            Click("center grow assistantBtn " + (canSync ? "assistantPrimary" : "assistantMuted"),
                () => { if (canSync) SaveAndSync(); }, T(compact ? "同步到设备" : "保存并同步到设备"))));

        var left = Box("col card assistantConfig", leftChildren.ToArray());
        left.Style = $"width:{(compact ? 47 : 45)}%;padding:{(compact || shortPage ? 12 : 18)}px;gap:{(shortPage ? 7 : 12)}px";

        Div right;
        if (hubMode)
        {
            right = Box("col card assistantChecks grow",
                Box("row", T("设备当前方案", "h2"), Space(),
                    busy ? Box("") : Click("row center filterChip active", () => Change(() => showTrial = true), Art("Mic", 16, ThemeBlue), T("语音试聊"))),
                CurrentProfile(),
                Box("col assistantGuide",
                    T("如何切换方案", "bold small"),
                    T("首次使用先在左侧保存并同步到设备，按提示完成配对。两套方案都同步后，点击上方按钮即可切换。", "dim note hint"),
                    T("设备通过 Wi-Fi 直连所选服务，电脑关机后也能对话。", "dim note hint")),
                Space(),
                busy ? Btn("停止检测", () => Change(StopAssistant)) : Btn("设备管理与配对", OpenSync));
        }
        else
        {
            var done = Probes.Count(p => results.ContainsKey(p.Id));
            var ok = Probes.Count(p => results.GetValueOrDefault(p.Id)?.Passed == true);
            right = Box("col card assistantChecks grow",
                Box("row", T("设备当前方案", "h2"), Space(),
                    busy ? Box("") : Click("row center filterChip active", () => Change(() => showTrial = true), Art("Mic", 16, ThemeBlue), T("语音试聊"))),
                CurrentProfile(),
                Box("row", T("自定义能力检测", "bold small"), Space(),
                    T(done == 0 && !busy ? "尚未检测" : $"通过 {ok}  ·  已测 {done} / {Probes.Length}", "note dim")));
            foreach (var (id, name, icon, hint) in Probes)
            {
                var result = results.GetValueOrDefault(id);
                bool active = currentProbe == id;
                var color = active ? Blue : result == null ? "#a4b5cc" : result.Passed ? Mint : "#db6c38";
                var label = active ? "检测中…" : result?.Message ?? "待检测";
                var title = Box("col tasktext", T(name, "bold small"));
                if (!compact && !shortPage) title.Children.Add(T(hint, "dim note"));
                var row = Box("row grow ruled assistantRow");
                if (!compact) row.Children.Add(Box("center assistantIcon", Art(icon, 19, ThemeBlue)));
                row.Children.Add(title);
                row.Children.Add(Space());
                row.Children.Add(Box("row assistantState", Dot(color), T(label, "note selectable")));
                row.Children.Add(busy ? Box("assistantDisabled", T("检测")) :
                    Click("assistantLink", () => TestAssistant(id), T("检测")));
                right.Children.Add(row);
            }
            right.Children.Add(T(compact ? "使用合成样本，检测可能消耗额度。" : "仅发送测试文本和合成录音，不启用麦克风。检测可能消耗额度。", "dim note"));
            right.Children.Add(busy ? Btn("停止检测", () => Change(StopAssistant)) : Btn("全部检测", () => TestAssistant(), true));
        }
        right.Style = $"padding:{(compact || shortPage ? 12 : 18)}px;gap:{(shortPage ? 5 : 10)}px";
        return Box("row grow stretch gap", left, showTrial ? TrialPanel(compact, shortPage) : right);
    }
}
