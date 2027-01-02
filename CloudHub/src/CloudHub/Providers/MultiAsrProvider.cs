using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using CloudHub.Audio;
using CloudHub.Models;
using static CloudHub.Providers.ProviderHttp;

namespace CloudHub.Providers;

/// <summary>
/// Multi-backend ASR provider supporting Xiaomi MiMo (input_audio) and OpenAI Whisper (/v1/audio/transcriptions).
/// </summary>
public sealed class MultiAsrProvider(HttpClient? httpClient = null) : IAsrProvider
{
    private readonly HttpClient _http = httpClient ?? CreateDefaultClient();

    public Task<string?> TranscribeWavAsync(AiSettings settings, byte[] wavBytes, CancellationToken ct) =>
        string.Equals(settings.AsrProvider, "openai_whisper", StringComparison.OrdinalIgnoreCase)
            ? TranscribeOpenAiWhisperAsync(settings, wavBytes, ct)
            : TranscribeMimoAsync(settings, wavBytes, ct);

    public async Task<ProbeStatus> ProbeAsync(AiSettings settings, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var wav = PcmAudio.BuildWav16Mono(new byte[16000 * 2 / 3], 16000);
            var text = await TranscribeWavAsync(settings, wav, ct);
            return new ProbeStatus(
                true,
                string.IsNullOrEmpty(text) ? "ASR 连通正常（静音样本）" : $"ASR 连通: {Truncate(text, 24)}",
                (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new ProbeStatus(false, ex.Message, (int)sw.ElapsedMilliseconds);
        }
    }

    private async Task<string?> TranscribeMimoAsync(AiSettings settings, byte[] wavBytes, CancellationToken ct)
    {
        var key = settings.EffectiveAsrKey();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("未配置 ASR API Key");

        var body = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(settings.AsrModel) ? "mimo-v2.5-asr" : settings.AsrModel.Trim(),
            ["messages"] = new JsonArray(
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = "input_audio",
                            ["input_audio"] = new JsonObject
                            {
                                ["data"] = "data:audio/wav;base64," + Convert.ToBase64String(wavBytes)
                            }
                        })
                }),
            ["asr_options"] = new JsonObject { ["language"] = "auto" },
            ["stream"] = false
        };

        var endpoint = new Uri(settings.AsrBaseUri(), "chat/completions");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = JsonContent(body);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"MiMo ASR 失败 HTTP {(int)resp.StatusCode}: {Truncate(errBody, 200)}", null, resp.StatusCode);
        }

        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (json?["error"] != null)
            throw new InvalidOperationException($"MiMo ASR 错误: {json["error"]?.ToJsonString()}");

        var text = Str(FirstChoice(json)?["message"]?["content"]).ReplaceLineEndings(" ").Trim();
        return string.IsNullOrEmpty(text) || text == "[静音]" ? null : text;
    }

    private async Task<string?> TranscribeOpenAiWhisperAsync(AiSettings settings, byte[] wavBytes, CancellationToken ct)
    {
        var key = settings.EffectiveAsrKey();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("未配置 ASR API Key");

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent(string.IsNullOrWhiteSpace(settings.AsrModel) ? "whisper-1" : settings.AsrModel.Trim()), "model");

        var endpoint = new Uri(settings.AsrBaseUri(), "audio/transcriptions");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = form;

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenAI ASR 失败 HTTP {(int)resp.StatusCode}: {Truncate(raw, 200)}", null, resp.StatusCode);

        var json = JsonNode.Parse(raw);
        var text = Str(json?["text"]).ReplaceLineEndings(" ").Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
