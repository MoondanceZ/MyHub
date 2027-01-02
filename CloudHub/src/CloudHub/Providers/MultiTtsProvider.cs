using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CloudHub.Models;
using static CloudHub.Providers.ProviderHttp;

namespace CloudHub.Providers;

/// <summary>
/// Multi-backend TTS provider supporting Xiaomi MiMo (SSE 24 kHz PCM) and OpenAI Speech (/v1/audio/speech 24 kHz PCM).
/// </summary>
public sealed class MultiTtsProvider(HttpClient? httpClient = null) : ITtsProvider
{
    private readonly HttpClient _http = httpClient ?? CreateDefaultClient();

    public Task SynthesizeStreamAsync(
        AiSettings settings,
        string voice,
        string text,
        Func<byte[], Task> onPcm24kChunk,
        CancellationToken ct) =>
        string.Equals(settings.TtsProvider, "openai_speech", StringComparison.OrdinalIgnoreCase)
            ? SynthesizeOpenAiSpeechAsync(settings, voice, text, onPcm24kChunk, ct)
            : SynthesizeMimoAsync(settings, voice, text, onPcm24kChunk, ct);

    public async Task<ProbeStatus> ProbeAsync(AiSettings settings, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            int totalBytes = 0;
            await SynthesizeStreamAsync(settings, settings.EffectiveTtsVoice(), "你好，语音测试正常。", pcm =>
            {
                totalBytes += pcm.Length;
                return Task.CompletedTask;
            }, ct);
            return totalBytes > 0
                ? new ProbeStatus(true, $"TTS 正常 ({totalBytes / 1024} KB PCM)", (int)sw.ElapsedMilliseconds)
                : new ProbeStatus(false, "TTS 未返回音频", (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new ProbeStatus(false, ex.Message, (int)sw.ElapsedMilliseconds);
        }
    }

    private async Task SynthesizeMimoAsync(
        AiSettings settings,
        string voice,
        string text,
        Func<byte[], Task> onPcm24kChunk,
        CancellationToken ct)
    {
        var key = settings.EffectiveTtsKey();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("未配置 TTS API Key");

        var body = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(settings.TtsModel) ? "mimo-v2.5-tts" : settings.TtsModel.Trim(),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = text }),
            ["audio"] = new JsonObject
            {
                ["format"] = "pcm16",
                ["voice"] = string.IsNullOrWhiteSpace(voice) ? settings.EffectiveTtsVoice() : voice.Trim()
            },
            ["stream"] = true
        };

        var endpoint = new Uri(settings.TtsBaseUri(), "chat/completions");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = JsonContent(body);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"MiMo TTS 失败 HTTP {(int)resp.StatusCode}: {Truncate(errBody, 200)}", null, resp.StatusCode);
        }

        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0) continue;
            if (payload == "[DONE]") break;

            var chunk = JsonNode.Parse(payload);
            if (chunk?["error"] != null)
                throw new InvalidOperationException($"MiMo TTS 错误: {chunk["error"]?.ToJsonString()}");

            var b64 = Str(FirstChoice(chunk)?["delta"]?["audio"]?["data"]);
            if (b64.Length == 0) continue;
            var pcm = Convert.FromBase64String(b64);
            if (pcm.Length > 0) await onPcm24kChunk(pcm);
        }
    }

    private async Task SynthesizeOpenAiSpeechAsync(
        AiSettings settings,
        string voice,
        string text,
        Func<byte[], Task> onPcm24kChunk,
        CancellationToken ct)
    {
        var key = settings.EffectiveTtsKey();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("未配置 TTS API Key");

        var effectiveVoice = string.IsNullOrWhiteSpace(voice) ? settings.EffectiveTtsVoice() : voice.Trim();
        var body = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(settings.TtsModel) ? "tts-1" : settings.TtsModel.Trim(),
            ["input"] = text,
            ["voice"] = effectiveVoice,
            ["response_format"] = "pcm"
        };

        var endpoint = new Uri(settings.TtsBaseUri(), "audio/speech");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = JsonContent(body);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"OpenAI TTS 失败 HTTP {(int)resp.StatusCode}: {Truncate(errBody, 200)}", null, resp.StatusCode);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var buf = new byte[8192];
        byte? trailing = null;
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var combinedLen = read + (trailing.HasValue ? 1 : 0);
            var alignedLen = combinedLen & ~1;
            var chunk = new byte[alignedLen];
            int dst = 0;
            if (trailing.HasValue && alignedLen > 0)
            {
                chunk[dst++] = trailing.Value;
                trailing = null;
            }
            int toCopy = alignedLen - dst;
            if (toCopy > 0)
                Buffer.BlockCopy(buf, 0, chunk, dst, toCopy);
            if ((combinedLen & 1) == 1)
                trailing = buf[read - 1];
            if (chunk.Length > 0)
                await onPcm24kChunk(chunk);
        }
    }
}
