using DeskHub.Assistant;

namespace DeskHub;

internal sealed partial class Shell
{
    readonly Dictionary<string, byte[]> voiceSamples = [];
    CancellationTokenSource? previewRun;
    string previewNote = "";
    bool previewError;

    void StopPreview()
    {
        previewRun?.Cancel();
        previewRun = null;
        previewNote = "";
        previewError = false;
    }

    void TogglePreview()
    {
        if (previewRun != null) { Change(StopPreview); return; }
        if (trialRun != null || probeRun != null) return;
        var config = draft!;
        try
        {
            if (config.EffectiveTtsKey() == "") throw new ArgumentException("请填写 TTS API Key");
        }
        catch (ArgumentException e)
        {
            configError = true;
            configNote = e.Message;
            ShowToast(e.Message, ToastLevel.Error);
            return;
        }
        if (verify) return;
        if (voice.Talking) { ShowToast("请先结束声音桥接录音", ToastLevel.Warn); return; }

        var run = previewRun = new CancellationTokenSource();
        var token = run.Token;
        voiceSamples.TryGetValue(config.MimoVoice, out var sample);
        previewError = false;
        previewNote = sample == null ? "正在生成试听语音…" : "正在播放本机缓存…";
        Invalidate();
        _ = Task.Run(async () =>
        {
            string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var output = CableOutput.VoiceSpeaker();
                if (sample == null)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    bool first = true;
                    sample = await new AssistantProbe(config).PreviewVoice(timeout.Token, pcm =>
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        output.AddSamples(pcm);
                        if (first) post(() => { if (previewRun == run) Change(() => previewNote = "正在播放试听语音…"); });
                        first = false;
                    });
                }
                else output.AddSamples(sample);
                await output.DrainAsync(TimeSpan.FromSeconds(12), token);
            }
            catch (OperationCanceledException) { error = "试听超时，请重试"; }
            catch (CableFault) { error = "请检查系统默认扬声器或耳机"; }
            catch (HttpRequestException e) { error = e.StatusCode is { } code ? $"试听失败 · HTTP {(int)code}" : "请检查网络和接口地址"; }
            catch (InvalidDataException) { error = "未收到有效的试听语音"; }
            catch { error = "试听失败，请重试"; }
            finally
            {
                post(() =>
                {
                    run.Dispose();
                    if (previewRun != run) return;
                    previewRun = null;
                    if (sample != null) voiceSamples[config.MimoVoice] = sample;
                    previewError = error != null;
                    previewNote = error ?? "";
                    if (error != null) ShowToast(error, ToastLevel.Error);
                    else Invalidate();
                });
            }
        });
    }
}
