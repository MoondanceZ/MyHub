using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace DeskHub.Assistant;

internal sealed partial class AssistantProbe
{
    async Task<HttpResponseMessage> SendSpeechPost(Uri endpoint, string key, HttpContent content, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(key)) throw new ArgumentException("请填写语音 API Key");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new("Bearer", key);
        req.Content = content;
        var reply = await (mimoClient ?? Client).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (reply.IsSuccessStatusCode) return reply;
        using (reply) throw new HttpRequestException(null, null, reply.StatusCode);
    }

    async Task<string> RecognizeMimo(byte[] wav, CancellationToken ct)
    {
        var key = settings.EffectiveAsrKey();
        if (key == "") throw new ArgumentException("请填写 ASR API Key");

        if (settings.IsOpenAiAsr)
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(wav);
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(file, "file", "audio.wav");
            form.Add(new StringContent(string.IsNullOrWhiteSpace(settings.AsrModel) ? "whisper-1" : settings.AsrModel.Trim()), "model");
            using var reply = await SendSpeechPost(new Uri(settings.AsrBaseUri(), "audio/transcriptions"), key, form, ct);
            var json = JsonNode.Parse(await ReadBytes(reply, ct));
            return Text(json?["text"]).ReplaceLineEndings(" ").Trim();
        }

        var audio = new JsonObject
        {
            ["type"] = "input_audio",
            ["input_audio"] = new JsonObject { ["data"] = "data:audio/wav;base64," + Convert.ToBase64String(wav) }
        };
        using var mimoReply = await SendSpeechPost(
            new Uri(settings.AsrBaseUri(), "chat/completions"),
            key,
            Body(new()
            {
                ["model"] = string.IsNullOrWhiteSpace(settings.AsrModel) ? "mimo-v2.5-asr" : settings.AsrModel.Trim(),
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(audio) }),
                ["asr_options"] = new JsonObject { ["language"] = "auto" },
                ["stream"] = false
            }),
            ct);
        var root = JsonNode.Parse(await ReadBytes(mimoReply, ct));
        if (root?["error"] != null || root?["choices"] is not JsonArray { Count: > 0 } choices) return "";
        return Text(choices[0]?["message"]?["content"]).ReplaceLineEndings(" ").Trim();
    }

    internal static byte[] BuildWav24k(byte[] pcm)
    {
        var wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 24000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 48000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav, 44);
        return wav;
    }

    internal async Task<string?> QuestionTranscript(byte[] pcm, CancellationToken ct)
    {
        if (settings.EffectiveAsrKey().Length == 0) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var text = await RecognizeMimo(BuildWav24k(pcm), timeout.Token);
            return text is "" or "[静音]" || text.Length > 512 ? null : text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return null; }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
