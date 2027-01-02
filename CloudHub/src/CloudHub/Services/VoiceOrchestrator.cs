using System.Diagnostics;
using System.Text.Json.Nodes;
using CloudHub.Audio;
using CloudHub.Models;
using CloudHub.Providers;
using CloudHub.Storage;

namespace CloudHub.Services;

public sealed record TurnCallbacks(
    Func<string, Task> OnStatus,
    Func<string, Task> OnAsr,
    Func<string, bool, Task> OnText,
    Func<byte[], Task> OnAudioFrame,
    Func<DeviceControlCommand, Task> OnControl,
    Func<TurnMetrics, Task> OnMetrics);

public sealed class VoiceOrchestrator(
    HubDatabase db,
    IAsrProvider asr,
    IChatProvider chat,
    ITtsProvider tts,
    BuiltinTools tools)
{
    public static int FirstPhraseSplit(string text)
    {
        for (int i = 5; i < text.Length; i++)
        {
            if ("。！？，；!?\n;".Contains(text[i]) ||
                (text[i] is '.' or ',' && i + 1 < text.Length && text[i + 1] == ' '))
                return i + 1;
        }
        return 0;
    }

    public static int NextSegmentLength(string text)
    {
        int end = 0, pause = 0;
        for (int chars = 0; chars < 80 && end < text.Length; chars++)
        {
            int start = end;
            end += char.IsSurrogatePair(text, end) ? 2 : 1;
            if (chars >= 39 && " 。！？，；!?\n;".Contains(text[start])) pause = end;
        }
        return end < text.Length && pause > 0 ? pause : end;
    }

    public async Task<bool> RunVoiceTurnAsync(
        string sessionId,
        string deviceId,
        string? roleId,
        byte[] pcm16kMono,
        int inputSampleRate,
        bool encodeAdpcm,
        bool synthesizeAudio,
        TurnCallbacks cb,
        CancellationToken ct)
    {
        if (pcm16kMono.Length < inputSampleRate / 5 || PcmAudio.ComputeRms(pcm16kMono) < 40)
        {
            await cb.OnStatus("idle");
            return false;
        }

        var settings = db.GetSettings();
        var sw = Stopwatch.StartNew();
        await cb.OnStatus("recognizing");

        var wav = PcmAudio.BuildWav16Mono(pcm16kMono, inputSampleRate);
        var recognized = await asr.TranscribeWavAsync(settings, wav, ct);
        int asrMs = (int)sw.ElapsedMilliseconds;
        if (string.IsNullOrWhiteSpace(recognized))
        {
            await cb.OnStatus("idle");
            return false;
        }

        await cb.OnAsr(recognized);
        return await RunTextCoreAsync(sessionId, deviceId, roleId, recognized, asrMs, sw, encodeAdpcm, synthesizeAudio, cb, ct);
    }

    public async Task<bool> RunTextTurnAsync(
        string sessionId,
        string deviceId,
        string? roleId,
        string userText,
        bool encodeAdpcm,
        bool synthesizeAudio,
        TurnCallbacks cb,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await cb.OnAsr(userText);
        return await RunTextCoreAsync(sessionId, deviceId, roleId, userText, 0, sw, encodeAdpcm, synthesizeAudio, cb, ct);
    }

    private async Task<bool> RunTextCoreAsync(
        string sessionId,
        string deviceId,
        string? roleId,
        string userText,
        int asrMs,
        Stopwatch sw,
        bool encodeAdpcm,
        bool synthesizeAudio,
        TurnCallbacks cb,
        CancellationToken ct)
    {
        var settings = db.GetSettings();
        var role = db.GetEffectiveRole(roleId);
        var voice = ResolveVoice(settings, role);

        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = role.SystemPrompt }
        };
        foreach (var (u, a) in db.GetSessionHistory(sessionId, settings.MaxHistoryTurns))
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = u });
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = a });
        }
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = userText });

        await cb.OnStatus("thinking");

        var resampler = new PcmAudio.Resampler24kTo16k();
        int firstAudioMs = 0;
        int firstTokenMs = 0;
        var audioSendLock = new SemaphoreSlim(1, 1);

        async Task EmitPcm24k(byte[] pcm24k)
        {
            ct.ThrowIfCancellationRequested();
            var pcm16k = resampler.Process(pcm24k);
            if (pcm16k.Length == 0) return;
            var payload = encodeAdpcm ? ImaAdpcm.EncodeBlock(pcm16k) : pcm16k;
            await audioSendLock.WaitAsync(ct);
            try
            {
                if (firstAudioMs == 0)
                {
                    firstAudioMs = (int)sw.ElapsedMilliseconds;
                    await cb.OnStatus("speaking");
                }
                await cb.OnAudioFrame(payload);
            }
            finally
            {
                audioSendLock.Release();
            }
        }

        var toolsUsed = new List<string>();
        var toolDefs = settings.EnableTools ? BuiltinTools.GetToolDefinitions() : null;
        string finalAnswer = "";
        int firstSplit = 0;
        Task? firstTtsTask = null;

        try
        {
            for (int round = 0; round < 3; round++)
            {
                var res = await chat.StreamChatAsync(
                    settings,
                    messages,
                    toolDefs,
                    partialText =>
                    {
                        if (firstTokenMs == 0) firstTokenMs = (int)sw.ElapsedMilliseconds;
                        _ = cb.OnText(partialText, false);
                        if (synthesizeAudio && firstTtsTask == null)
                        {
                            var split = FirstPhraseSplit(partialText);
                            if (split is > 0 and <= 80)
                            {
                                firstSplit = split;
                                firstTtsTask = tts.SynthesizeStreamAsync(settings, voice, partialText[..split], EmitPcm24k, ct);
                            }
                        }
                    },
                    ct);

                if (firstTokenMs == 0 && res.FirstTokenMs > 0) firstTokenMs = asrMs + res.FirstTokenMs;

                if (res.ToolCalls.Count > 0)
                {
                    var assistantCallMsg = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["tool_calls"] = new JsonArray(res.ToolCalls.Select(tc => new JsonObject
                        {
                            ["id"] = tc.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = tc.Name,
                                ["arguments"] = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                            }
                        }).ToArray<JsonNode>())
                    };
                    if (!string.IsNullOrEmpty(res.Text))
                        assistantCallMsg["content"] = res.Text;
                    messages.Add(assistantCallMsg);

                    foreach (var call in res.ToolCalls)
                    {
                        toolsUsed.Add(call.Name);
                        var (toolResult, control) = await tools.ExecuteAsync(call, settings, ct);
                        if (control != null) await cb.OnControl(control);
                        messages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = call.Id,
                            ["content"] = toolResult
                        });
                    }
                    continue;
                }

                finalAnswer = res.Text.Trim();
                break;
            }
        }
        catch
        {
            if (firstTtsTask != null)
            {
                try { await firstTtsTask; } catch { /* surface primary chat error */ }
            }
            throw;
        }

        if (string.IsNullOrWhiteSpace(finalAnswer))
        {
            await cb.OnStatus("idle");
            return false;
        }

        await cb.OnText(finalAnswer, true);

        if (synthesizeAudio)
        {
            if (firstTtsTask != null) await firstTtsTask;
            var rest = finalAnswer[(firstTtsTask == null ? 0 : Math.Min(finalAnswer.Length, firstSplit))..].Trim();
            while (rest.Length > 0)
            {
                ct.ThrowIfCancellationRequested();
                int take = NextSegmentLength(rest);
                var segment = rest[..take];
                await tts.SynthesizeStreamAsync(settings, voice, segment, EmitPcm24k, ct);
                rest = rest[take..].TrimStart();
            }
        }

        var metrics = new TurnMetrics(asrMs, firstTokenMs, firstAudioMs, (int)sw.ElapsedMilliseconds);
        db.AddTurn(sessionId, deviceId, role.Name, userText, finalAnswer, string.Join(",", toolsUsed), metrics);
        await cb.OnMetrics(metrics);
        await cb.OnStatus("idle");
        return true;
    }

    private static string ResolveVoice(AiSettings settings, RolePreset role)
    {
        if (string.IsNullOrWhiteSpace(role.Voice)) return settings.EffectiveTtsVoice();
        // If TTS switched to OpenAI speech and role still stores a MiMo Chinese voice name, fall back to TTS default voice
        if (string.Equals(settings.TtsProvider, "openai_speech", StringComparison.OrdinalIgnoreCase) &&
            AiSettings.MimoVoices.Contains(role.Voice) &&
            !AiSettings.OpenAiVoices.Contains(role.Voice, StringComparer.OrdinalIgnoreCase))
        {
            return settings.EffectiveTtsVoice();
        }
        return role.Voice.Trim();
    }
}
