using System.Diagnostics;
using AwAUI.UI;
using AwAUI.Controls;
using DeskHub.Assistant;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    bool showTrial, capturingVoice, continuous;
    TrialInput? micInput;
    bool phoneMode, phoneRecording;
    PhoneSource? selectedPhone;
    BridgeServer.PhoneTrial? phoneTrial;
    AssistantProbe.TextDialogue? conversation;
    CancellationTokenSource? trialRun;
    TaskCompletionSource? sendClip;
    System.Threading.Timer? idleVoice;
    string trialStatus = "等待提问", trialQuestion = "", trialText = "", trialTimes = "";
    bool trialError;
    int turn, example;
    byte[]? lastReply;
    readonly List<(string Question, string Answer)> trialHistory = [];
    long copiedReplyUntil;

    void DisconnectTrial()
    {
        idleVoice?.Dispose();
        idleVoice = null;
        conversation = null;
        example = turn = 0;
    }

    internal void EndTrial(bool clear = true)
    {
        StopPreview();
        trialRun?.Cancel();
        phoneTrial?.Dispose();
        phoneTrial = null;
        phoneRecording = false;
        trialRun = null;
        micInput = null;
        capturingVoice = false;
        sendClip = null;
        DisconnectTrial();
        trialError = false;
        trialStatus = clear ? "等待提问" : "已停止 · 对话已结束";
        if (clear) { lastReply = null; trialText = trialTimes = trialQuestion = ""; trialHistory.Clear(); }
    }

    void ArmIdleTimer()
    {
        idleVoice?.Dispose();
        if (conversation is not { } link) return;
        idleVoice = new System.Threading.Timer(_ => post(() =>
        {
            if (conversation != link || trialRun != null) return;
            DisconnectTrial();
            trialStatus = "空闲已断开 · 下次开始新对话";
            Invalidate();
        }), null, 90000, Timeout.Infinite);
    }

    static byte[] ExampleClip(int number)
    {
        using var file = typeof(Shell).Assembly.GetManifestResourceStream(
            number == 0 ? "DeskHub.Assistant.Capital.pcm" : "DeskHub.Assistant.Country.pcm")!;
        var clip = new byte[file.Length];
        file.ReadExactly(clip);
        return clip;
    }

    AssistantSettings? ValidateTrial()
    {
        var config = ValidateAssistant(true);
        if (config == null) { Invalidate(); return null; }
        if (config.IsHubMode)
        {
            if (config.HubToken == "")
            {
                configError = true;
                configNote = "请填写 CloudHub 设备 Token";
                ShowToast(configNote, ToastLevel.Error);
                return null;
            }
            return config;
        }
        if (config.EffectiveAsrKey() == "" || config.EffectiveTtsKey() == "" || !AssistantSettings.SupportsTextTrial(config.Model))
        {
            configError = true;
            assistantTab = config.EffectiveAsrKey() == "" ? AssistantTab.Asr :
                config.EffectiveTtsKey() == "" ? AssistantTab.Speech : AssistantTab.Connection;
            configNote = assistantTab == AssistantTab.Asr ? "请填写 ASR API Key" :
                assistantTab == AssistantTab.Speech ? "请填写 TTS API Key" : "请填写文字对话模型";
            ShowToast(configNote, ToastLevel.Error);
            return null;
        }
        return config;
    }

    void ShowQuestion(string words)
    {
        trialQuestion = words;
        trialText = trialTimes = "";
        lastReply = null;
        trialStatus = "正在生成回答…";
    }

    void BeginTrial(bool microphone, bool replay = false)
    {
        if (trialRun != null || previewRun != null || probeRun != null || verify) return;
        if (voice.Talking) { trialStatus = "请先结束声音桥接录音"; ShowToast(trialStatus, ToastLevel.Warn); return; }
        if (replay && lastReply == null) return;
        if (ValidateTrial() is not { } config) return;
        BridgeServer.PhoneTrial? phone = null;
        if (phoneMode && microphone)
        {
            if (selectedPhone == null || (phone = voice.OpenPhone(selectedPhone)) == null)
            {
                trialStatus = "请先连接手机并选择输入设备";
                ShowToast(trialStatus, ToastLevel.Warn);
                return;
            }
            phoneTrial = phone;
        }
        var run = trialRun = new CancellationTokenSource();
        var token = run.Token;
        idleVoice?.Dispose();
        var link = conversation;
        conversation = null; // worker owns the history until playback completes
        var previous = lastReply;
        bool loop = continuous && microphone;
        var send = microphone && !loop ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        capturingVoice = microphone;
        var sample = example;
        int round = turn;
        trialError = false;
        trialStatus = replay ? "正在重播" : phone != null ? "正在准备手机输入…" : microphone ? "正在打开麦克风…" : "准备中文示例…";
        Invalidate();
        void Update(Action update) => post(() => { if (trialRun == run) Change(update); });
        _ = Task.Run(async () =>
        {
            string? error = null;
            string phase = "播放";
            var probe = new AssistantProbe(config);
            string? hint = null;
            async Task<byte[]?> Listen()
            {
                if (!microphone) return ExampleClip(sample);
                int next = round + 1;
                if (phone != null)
                {
                    phase = "手机";
                    return await phone.Listen((status, active) => Update(() =>
                    {
                        phoneRecording = active;
                        trialStatus = $"第 {next} 轮 · {status}";
                    }), token, hint);
                }
                phase = "录音";
                var input = new TrialInput(loop);
                return await TrialMicrophone.Capture(input, send?.Task, () => Update(() =>
                {
                    micInput = input;
                    sendClip = send;
                    trialStatus = loop ? hint ?? $"第 {next} 轮 · 正在听" : "正在录音 · 15 秒后自动取消";
                }), () => Update(() => trialStatus = $"第 {next} 轮 · 检测到说话，停顿后发送"), token);
            }
            try
            {
                token.ThrowIfCancellationRequested();
                using var output = CableOutput.VoiceSpeaker();
                if (replay)
                {
                    output.AddSamples(previous!);
                    await output.DrainAsync(TimeSpan.FromSeconds(AssistantProbe.MaxReplySeconds + 5), token);
                }
                else await TrialMicrophone.RunTurns(loop, Listen, async clip =>
                {
                    hint = null;
                    Update(() =>
                    {
                        micInput = null;
                        phoneRecording = false;
                        sendClip = null;
                        trialStatus = "小米正在识别提问…";
                    });
                    phase = "小米语音识别";
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(50));
                    link ??= new AssistantProbe.TextDialogue(probe);
                    var watch = Stopwatch.StartNew();
                    double recognition = 0, firstText = 0, firstAudio = 0;
                    long lastCaption = -1000;
                    void Caption(string text, bool final)
                    {
                        if (firstText == 0) firstText = watch.Elapsed.TotalSeconds;
                        if (!final && watch.ElapsedMilliseconds - lastCaption < 180) return;
                        lastCaption = watch.ElapsedMilliseconds;
                        Update(() =>
                        {
                            trialText = text;
                            if (firstAudio == 0) trialStatus = final ? "小米正在合成语音…" : "正在生成回答…";
                        });
                    }
                    void Play(byte[] chunk)
                    {
                        token.ThrowIfCancellationRequested();
                        if (firstAudio == 0)
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(AssistantProbe.MaxReplySeconds));
                            firstAudio = watch.Elapsed.TotalSeconds;
                            Update(() => trialStatus = "正在播放回答");
                        }
                        output.AddSamples(chunk);
                    }
                    var (answer, saved, failure) = await link.Respond(clip, words =>
                    {
                        recognition = watch.Elapsed.TotalSeconds;
                        phase = "文字对话";
                        Update(() => ShowQuestion(words));
                    }, Caption, Play, timeout.Token);
                    token.ThrowIfCancellationRequested();
                    if (answer == null)
                    {
                        hint = "未听清，请再说一次";
                        return;
                    }
                    if (failure != null)
                        hint = failure is HttpRequestException { StatusCode: { } code }
                            ? $"合成失败 HTTP {(int)code}" : "语音合成未完成";
                    string sound = hint ?? $"首音 {firstAudio:0.00}s";
                    Update(() => trialTimes = $"转写 {recognition:0.00}s   首字 {firstText:0.00}s   {sound}");
                    phase = "播放";
                    await output.DrainAsync(TimeSpan.FromSeconds(AssistantProbe.MaxReplySeconds + 5), token);
                    int completed = ++round;
                    Update(() =>
                    {
                        turn = completed;
                        lastReply = saved;
                        if (trialQuestion != "" && trialText != "")
                        {
                            trialHistory.Add((trialQuestion, trialText));
                            if (trialHistory.Count > 10) trialHistory.RemoveAt(0);
                        }
                        example = !microphone && sample == 0 ? 1 : 0;
                        if (loop)
                        {
                            trialStatus = "正在准备下一轮…";
                        }
                    });
                }, token);
            }
            catch (OperationCanceledException) { error = phase + "超时，请重试"; }
            catch (TimeoutException) { error = "录音超过 15 秒，未发送，请缩短提问"; }
            catch (CableFault) { error = "请检查系统默认扬声器或耳机"; }
            catch (HttpRequestException e) { error = e.StatusCode is { } code ? $"{phase}失败 · HTTP {(int)code}" : phase + "连接失败"; }
            catch (InvalidDataException) when (phase == "录音") { error = "录音太短，请重试"; }
            catch (IOException) when (phase == "手机") { error = "手机已断开，请重新连接后开始"; }
            catch (IOException) when (phase == "录音") { error = "请检查系统默认麦克风和权限"; }
            catch { error = phase + "失败，请重试"; }
            finally
            {
                phone?.Dispose();
                if (loop || error != null || token.IsCancellationRequested) link = null;
                post(() =>
                {
                    run.Dispose();
                    if (trialRun != run) return;
                    phoneTrial = null;
                    phoneRecording = false;
                    conversation = link;
                    trialRun = null;
                    micInput = null;
                    capturingVoice = false;
                    sendClip = null;
                    trialError = error != null;
                    if (error != null) { trialStatus = error; DisconnectTrial(); ShowToast(error, ToastLevel.Error); return; }
                    else if (loop)
                    {
                        DisconnectTrial();
                        trialStatus = phone != null ? "90 秒未按住说话 · 已恢复声音桥接" : "90 秒未检测到说话 · 已停止监听";
                    }
                    else
                    {
                        trialStatus = hint ?? (replay ? "重播结束" : $"第 {turn} 轮结束 · 可继续追问");
                        ArmIdleTimer();
                    }
                    Invalidate();
                });
            }
        });
    }

    Div TrialPanel(bool compact, bool shortPage)
    {
        bool busy = trialRun != null;
        bool recording = micInput != null || phoneRecording;
        var sources = phoneMode ? voice.PhoneSources : [];
        if (phoneMode && !busy && !sources.Contains(selectedPhone))
            selectedPhone = sources.Length == 1 ? sources[0] : null;
        Div Button(string label, Action click, bool primary, bool enabled = true)
        {
            enabled &= previewRun == null;
            var css = "grow row center assistantBtn" + (!enabled ? " assistantMuted" : primary ? " assistantPrimary" : " light");
            return enabled ? Click(css, click, T(label)) : Box(css, T(label));
        }
        Div Mode(string name, bool auto, bool mobile = false)
        {
            bool selected = continuous == auto && phoneMode == mobile;
            string css = "center grow deviceTab" + (selected ? " selected" : "");
            if (busy || previewRun != null || selected) return Box(css, T(name));
            return Click(css, () => Change(() =>
            {
                continuous = auto;
                phoneMode = mobile;
                if (conversation == null) { trialError = false; trialStatus = "等待提问"; }
            }), T(name));
        }
        var back = Click("row assistantLink", () => Change(() => { EndTrial(); voiceSamples.Clear(); showTrial = false; if (speechTab) assistantTab = AssistantTab.Connection; }),
            Art("ArrowLeft", 16, ThemeBlue), T(draft!.IsHubMode ? "站点状态" : "能力检测"));
        var caption = trialText != "" ? trialText :
            phoneRecording ? "正在收音…" :
            phoneMode && !busy ? selectedPhone == null ? "请先连接并选择手机" : "点击开始后，在手机上按住说话" :
            phoneTrial != null && trialQuestion == "" ? "按住说话，松开发送" :
            recording ? !continuous ? "说完后点击「发送录音」" : micInput!.Speaking ? "正在收音…" : "请说话" :
            busy ? "等待语音字幕…" : "回答字幕会显示在这里";
        int max = compact ? 48 : shortPage ? 72 : 115;
        if (caption.Length > max) caption = "…" + caption[^max..];
        var question = phoneRecording && trialText == "" ? "手机输入" :
            recording && trialText == "" ? "麦克风输入" : trialQuestion != "" ? trialQuestion :
            phoneMode ? "手机提问 · 电脑播放" : "试试中文对话";
        int limit = compact || shortPage ? 36 : 72;
        if (question.Length > limit) question = question[..limit] + "…";
        var stage = Box("col grow center trialStage",
            phoneRecording ? new Meter(voice) : recording ? new Meter(micInput!.CopyLevels) : Box("center trialAvatar", Art("Assistant", shortPage ? 29 : 43, ThemeBlue)),
            T(question, "small dim questionText selectable"),
            T(caption, "trialCaption selectable"),
            Box("row status", T(trialTimes, "note dim"),
                trialText != "" ? Click("center copyChip", () => Change(() =>
                {
                    if (UiSupport.CopyText(trialText)) copiedReplyUntil = Environment.TickCount64 + 1800;
                }), T(Environment.TickCount64 < copiedReplyUntil ? "已复制" : "复制回答")) : Box("")));
        if (!shortPage && trialHistory.Count > 1)
        {
            var prev = trialHistory[^2];
            stage.Children.Add(Box("col trialHistory",
                T($"上一轮 · {ShortTitle(prev.Question, 28)}", "note dim trialTurn"),
                T(ShortTitle(prev.Answer, 48), "trialTurn")));
        }
        stage.Style = $"gap:{(shortPage ? 6 : 13)}px";
        var state = Box("col", Box("row", Status(trialStatus,
            trialError ? "#d76730" : recording ? "#ed6551" : busy ? Blue : conversation == null ? "#91a7c4" : Mint)));
        var panel = Box("col card grow",
            Box("row", T("语音试聊", "h2"), Space(), back),
            Box("row sectionTabs", Mode("手动对话", false), Mode("连续对话", true), Mode("手机对话", true, true)),
            state,
            stage,
            T((phoneMode ? "仅限可信网络。" : continuous ? "停顿后发送，播完再听。" : "点击录音，再点发送。") +
                (draft!.IsHubMode
                    ? (EffectiveAssistant(draft).HubToken == "" ? "请先在「设备管理 → 云端互联」配置 CloudHub Token。" : "通过 CloudHub 云端站点完成识别、对话与朗读。")
                    : (draft.EffectiveAsrKey() == "" || draft.EffectiveTtsKey() == "" ? "请先填写 ASR / TTS 密钥后开始。" : "三段直连：ASR 识别 → 对话模型 → TTS 朗读。")), "note dim hint"),
            continuous ? Box("row trialButtons",
                busy ? Click("grow row center assistantBtn trialStop assistantState", () => Change(() => EndTrial(false)),
                    Art("Square", 16, "#ffffff"), T("停止")) : Button(phoneMode ? "开始手机对话" : "开始连续对话", () => BeginTrial(true), true, !phoneMode || selectedPhone != null),
                Button("重播回答", () => BeginTrial(false, true), false, !busy && lastReply != null)) :
            Box("row trialButtons", Button(sendClip != null ? "发送录音" : "开始说话", () =>
                {
                    if (sendClip is { } signal)
                    {
                        sendClip = null;
                        micInput = null;
                        capturingVoice = false;
                        trialStatus = "正在提交…";
                        signal.TrySetResult();
                        Invalidate();
                    }
                    else BeginTrial(true);
                }, true, !busy || sendClip != null),
                Button(example == 0 ? "中文示例" : "示例追问", () => BeginTrial(false), false, !busy)));
        if (phoneMode)
        {
            Node phoneField = sources.Length == 0 ? T("请先用手机连接「声音桥接」", "dim small") :
                new ComboBox
                {
                    ItemsSource = sources.Select(s => s.Label).ToArray(),
                    IsEnabled = !busy, SelectedIndex = Array.IndexOf(sources, selectedPhone),
                    Placeholder = "请选择手机地址", Style = FieldStyle("width:100%;height:34px;font-size:15px;border-radius:8px"),
                    SelectedIndexChanged = i =>
                    {
                        if (!busy && i >= 0 && i < sources.Length && selectedPhone != sources[i])
                            Change(() => selectedPhone = sources[i]);
                    }
                };
            state.Style = "gap:6px";
            state.Children.Add(Box("row trialButtons", T("手机输入", "bold small"), Box("grow", phoneField)));
        }
        if (!continuous)
            panel.Children.Add(Box("row trialButtons", Button("重播回答", () => BeginTrial(false, true), false, !busy && lastReply != null),
                Button(busy ? "停止" : "结束对话", () => Change(() => EndTrial(!busy)), false, busy || conversation != null || lastReply != null)));
        panel.Style = $"padding:{(compact || shortPage ? 13 : 21)}px;gap:{(shortPage ? 8 : 14)}px";
        return panel;
    }
}
