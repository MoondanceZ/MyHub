using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace DeskHub.Assistant;

internal sealed partial class AssistantProbe
{
    readonly string role = settings.Role.Effective;

    // Session history lives only in memory. Nothing is appended for failed or cancelled turns.
    internal sealed class TextDialogue(AssistantProbe probe)
    {
        readonly Queue<(string Question, string Answer)> history = new();

        static JsonNode Message(string role, string text) => new JsonObject() { ["role"] = role, ["content"] = text };

        internal async Task<string?> Ask(byte[] clip, Action<string> recognized, CancellationToken ct, Action<string>? progress = null)
        {
            string? question = await probe.QuestionTranscript(clip, ct);
            ct.ThrowIfCancellationRequested();
            if (question == null) return null;
            recognized(question);
            var messages = new JsonArray(Message("system", probe.role));
            foreach (var turn in history)
            {
                messages.Add(Message("user", turn.Question));
                messages.Add(Message("assistant", turn.Answer));
            }
            messages.Add(Message("user", question));
            var result = await probe.TextAnswer(messages, progress, ct);
            ct.ThrowIfCancellationRequested();
            history.Enqueue((question, result));
            if (history.Count > 10) history.Dequeue();
            return result;
        }

        // Start one short request while the model continues. Bound the remaining
        // requests individually and retain up to five minutes for manual replay.
        internal async Task<(string? Answer, byte[]? Audio, Exception? Error)> Respond(
            byte[] clip, Action<string> recognized, Action<string, bool> caption,
            Action<byte[]>? play, CancellationToken ct)
        {
            if (probe.IsHubMode)
                return await probe.RespondViaHub(clip, recognized, caption, play, ct);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<byte[]>? first = null;
            int split = 0, bytes = 0;
            void Emit(byte[] pcm)
            {
                stop.Token.ThrowIfCancellationRequested();
                if ((bytes += pcm.Length) > MaxReplySeconds * 48000) throw new InvalidDataException();
                play!(pcm);
            }
            void Progress(string text)
            {
                caption(text, false);
                if (play != null && first == null && (split = FirstPhrase(text)) != 0 && split <= 80)
                    first = probe.Synthesize(text[..split], Emit, stop.Token);
            }
            string? answer;
            try
            {
                answer = await Ask(clip, recognized, ct, Progress);
                if (answer == null) return (null, null, null);
                caption(answer, true);
            }
            catch
            {
                stop.Cancel();
                if (first != null) try { await first; } catch { /* Preserve the chat failure. */ }
                throw;
            }
            if (play == null) return (answer, null, null);
            try
            {
                byte[] prefix = first == null ? [] : await first;
                var rest = answer[(first == null ? 0 : Math.Min(answer.Length, split))..].Trim();
                if (rest.Length == 0) return (answer, prefix, null);
                using var replay = new MemoryStream();
                replay.Write(prefix);
                while (rest.Length > 0)
                {
                    int count = SegmentLength(rest);
                    var part = await probe.Synthesize(rest[..count], Emit, stop.Token);
                    replay.Write(part);
                    rest = rest[count..].TrimStart();
                }
                return (answer, replay.ToArray(), null);
            }
            catch (Exception e) when (e is not CableFault &&
                e is HttpRequestException or InvalidDataException or FormatException or
                    System.Text.Json.JsonException or OperationCanceledException or IOException)
            {
                return (answer, null, e);
            }
        }
    }

    internal const int MaxReplySeconds = 300;

    internal static int SegmentLength(string text)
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

    internal static int FirstPhrase(string text)
    {
        for (int i = 5; i < text.Length; i++)
            if ("。！？，；!?\n;".Contains(text[i]) ||
                (text[i] is '.' or ',' && i + 1 < text.Length && text[i + 1] == ' ')) return i + 1;
        return 0;
    }

    internal bool IsHubMode => settings.IsHubMode;

    /// <summary>
    /// Independent single-turn text completion for scheduled AI tasks.
    /// Never attaches conversation history or tool definitions.
    /// </summary>
    internal async Task<string> AskOnceAsync(string systemPrompt, string userPrompt, CancellationToken ct)
    {
        if (settings.IsHubMode)
            throw new NotSupportedException("CloudHub 站点模式暂未开放定时纯文本接口，请在 AI 助手中切换为自定义模型");
        if (string.IsNullOrWhiteSpace(settings.Endpoint) || string.IsNullOrWhiteSpace(settings.Key))
            throw new InvalidOperationException("尚未配置 AI 助手自定义模型接口或 API Key");
        if (!AssistantSettings.SupportsTextTrial(settings.Model))
            throw new InvalidOperationException("当前 AI 助手模型不支持纯文本调用");

        var messages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add((JsonNode)new JsonObject { ["role"] = "system", ["content"] = systemPrompt.Trim() });
        messages.Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = userPrompt.Trim() });
        return await TextAnswer(messages, progress: null, ct);
    }

    static byte[] Upsample16kTo24k(ReadOnlySpan<byte> pcm16k)
    {
        int n = pcm16k.Length / 2;
        if (n == 0) return [];
        int outSamples = (n * 3) / 2;
        var outBytes = new byte[outSamples * 2];
        int o = 0;
        for (int i = 0; i + 1 < n; i += 2)
        {
            short a = BinaryPrimitives.ReadInt16LittleEndian(pcm16k.Slice(i * 2, 2));
            short b = BinaryPrimitives.ReadInt16LittleEndian(pcm16k.Slice((i + 1) * 2, 2));
            if (o + 2 < outSamples)
            {
                BinaryPrimitives.WriteInt16LittleEndian(outBytes.AsSpan(o++ * 2, 2), a);
                BinaryPrimitives.WriteInt16LittleEndian(outBytes.AsSpan(o++ * 2, 2), (short)((a + b) >> 1));
                BinaryPrimitives.WriteInt16LittleEndian(outBytes.AsSpan(o++ * 2, 2), b);
            }
        }
        return o == outSamples ? outBytes : outBytes[..(o * 2)];
    }

    internal async Task<(string? Answer, byte[]? Audio, Exception? Error)> RespondViaHub(
        byte[] clip24k, Action<string> recognized, Action<string, bool> caption,
        Action<byte[]>? play, CancellationToken ct)
    {
        var wav = BuildWav24k(clip24k);
        var url = new Uri(settings.HubBaseUri(), play != null ? "api/device/voice-turn?tts=1" : "api/device/voice-turn?tts=0");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.HubToken.Trim());
        req.Headers.TryAddWithoutValidation("X-Device-Id", "deskhub-pc");
        req.Content = new ByteArrayContent(wav);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        using var reply = await (mimoClient ?? Client).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!reply.IsSuccessStatusCode) throw new HttpRequestException(null, null, reply.StatusCode);

        await using var stream = await reply.Content.ReadAsStreamAsync(ct);
        using var replay = new MemoryStream();
        var hdr = new byte[5];
        string? answer = null;
        bool sawQuestion = false;

        while (true)
        {
            int got = await ReadExactAsync(stream, hdr, ct);
            if (got == 0) break;
            if (got < 5) throw new InvalidDataException();
            byte fType = hdr[0];
            int fLen = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(1, 4));
            if (fLen < 0 || fLen > 4 * 1024 * 1024) throw new InvalidDataException();
            var payload = fLen == 0 ? [] : new byte[fLen];
            if (fLen > 0 && await ReadExactAsync(stream, payload, ct) < fLen) throw new InvalidDataException();

            switch (fType)
            {
                case 2:
                    sawQuestion = true;
                    recognized(Encoding.UTF8.GetString(payload));
                    break;
                case 3:
                    answer = Encoding.UTF8.GetString(payload);
                    caption(answer, false);
                    break;
                case 4:
                    if (play != null && payload.Length > 0)
                    {
                        var pcm24k = Upsample16kTo24k(payload);
                        if (pcm24k.Length > 0)
                        {
                            replay.Write(pcm24k);
                            play(pcm24k);
                        }
                    }
                    break;
                case 6:
                    throw new InvalidDataException(Encoding.UTF8.GetString(payload));
                case 7:
                    if (answer != null) caption(answer, true);
                    return sawQuestion ? (answer, play != null ? replay.ToArray() : null, null) : (null, null, null);
            }
        }
        if (answer != null) caption(answer, true);
        return sawQuestion ? (answer, play != null ? replay.ToArray() : null, null) : (null, null, null);
    }

    static async Task<int> ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(total), ct);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }

    async Task<string> TextAnswer(JsonArray messages, Action<string>? progress, CancellationToken ct)
    {
        if (!AssistantSettings.SupportsTextTrial(settings.Model)) throw new InvalidDataException();
        if (settings.UseResponsesApi)
            return await TextAnswerResponses(messages, progress, ct);
        using var reply = await Send("chat/completions", ChatBody(new()
        {
            ["model"] = settings.Model, ["messages"] = messages, ["stream"] = MimoChat
        }), ct);
        if (!MimoChat || reply.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var json = JsonNode.Parse(await ReadBytes(reply, ct));
            if (json?["error"] != null || json?["choices"] is not JsonArray { Count: > 0 } choices)
                throw new InvalidDataException();
            var full = Text(choices[0]?["message"]?["content"]).Trim();
            if (full.Length is 0 or > 4096) throw new InvalidDataException();
            return full;
        }
        using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(ct));
        var answer = new System.Text.StringBuilder();
        int remaining = Limit;
        bool finished = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if ((remaining -= line.Length + 1) < 0) throw new InvalidDataException();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") { finished = true; break; }
            if (data.Length == 0) continue;
            var chunk = JsonNode.Parse(data);
            if (chunk?["error"] != null) throw new InvalidDataException();
            if (chunk?["choices"] is not JsonArray { Count: > 0 } items) continue;
            var item = items[0];
            if (Text(item?["finish_reason"]) == "stop") finished = true;
            var delta = Text(item?["delta"]?["content"]);
            if (answer.Length == 0) delta = delta.TrimStart();
            if (delta.Length == 0) continue;
            if (answer.Length + delta.Length > 4096) throw new InvalidDataException();
            answer.Append(delta);
            progress?.Invoke(answer.ToString());
        }
        if (!finished || answer.Length == 0) throw new InvalidDataException();
        return answer.ToString().TrimEnd();
    }

    async Task<string> TextAnswerResponses(JsonArray messages, Action<string>? progress, CancellationToken ct)
    {
        string instructions = "";
        var input = new JsonArray();
        foreach (var node in messages.OfType<JsonObject>())
        {
            var r = Text(node["role"]);
            if (r == "system") { instructions = Text(node["content"]); continue; }
            input.Add((JsonNode)new JsonObject { ["role"] = r, ["content"] = Text(node["content"]) });
        }
        var body = new JsonObject { ["model"] = settings.Model, ["input"] = input, ["stream"] = true };
        if (instructions.Length > 0) body["instructions"] = instructions;
        using var reply = await Send("responses", Body(body), ct);
        using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(ct));
        var answer = new StringBuilder();
        bool finished = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") { finished = true; break; }
            if (data.Length == 0) continue;
            var evt = JsonNode.Parse(data);
            var evType = Text(evt?["type"]);
            if (evType == "error" || evt?["error"] != null) throw new InvalidDataException();
            if (evType == "response.completed") { finished = true; break; }
            if (evType == "response.output_text.delta")
            {
                var delta = Text(evt?["delta"]);
                if (answer.Length == 0) delta = delta.TrimStart();
                if (delta.Length == 0) continue;
                answer.Append(delta);
                progress?.Invoke(answer.ToString());
            }
        }
        if (!finished || answer.Length == 0) throw new InvalidDataException();
        return answer.ToString().TrimEnd();
    }

    internal Task<byte[]> PreviewVoice(CancellationToken ct, Action<byte[]>? play = null) =>
        Synthesize("你好，我是你的桌面助手。今天有什么可以帮你的吗？", play, ct, 10);

    // Streams 24 kHz mono PCM16 via either Xiaomi MiMo SSE or OpenAI /audio/speech PCM.
    internal async Task<byte[]> Synthesize(string answer, Action<byte[]>? play, CancellationToken ct, int seconds = 60)
    {
        var key = settings.EffectiveTtsKey();
        if (key == "") throw new ArgumentException("请填写 TTS API Key");

        if (settings.IsOpenAiTts)
        {
            using var speechReply = await SendSpeechPost(
                new Uri(settings.TtsBaseUri(), "audio/speech"),
                key,
                Body(new()
                {
                    ["model"] = string.IsNullOrWhiteSpace(settings.TtsModel) ? "tts-1" : settings.TtsModel.Trim(),
                    ["input"] = answer,
                    ["voice"] = settings.EffectiveVoice(),
                    ["response_format"] = "pcm"
                }),
                ct);
            await using var s = await speechReply.Content.ReadAsStreamAsync(ct);
            using var outBuf = new MemoryStream();
            var buf = new byte[8192];
            byte? odd = null;
            int n;
            while ((n = await s.ReadAsync(buf, ct)) > 0)
            {
                int total = n + (odd.HasValue ? 1 : 0);
                int even = total & ~1;
                var chunk = new byte[even];
                int dst = 0;
                if (odd.HasValue && even > 0) { chunk[dst++] = odd.Value; odd = null; }
                int copy = even - dst;
                if (copy > 0) Buffer.BlockCopy(buf, 0, chunk, dst, copy);
                if ((total & 1) == 1) odd = buf[n - 1];
                if (outBuf.Length + chunk.Length > 48000 * seconds) throw new InvalidDataException();
                outBuf.Write(chunk);
                if (chunk.Length > 0) play?.Invoke(chunk);
            }
            if (outBuf.Length < 6) throw new InvalidDataException();
            return outBuf.ToArray();
        }

        using var reply = await SendSpeechPost(
            new Uri(settings.TtsBaseUri(), "chat/completions"),
            key,
            Body(new()
            {
                ["model"] = string.IsNullOrWhiteSpace(settings.TtsModel) ? "mimo-v2.5-tts" : settings.TtsModel.Trim(),
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = answer }),
                ["audio"] = new JsonObject { ["format"] = "pcm16", ["voice"] = settings.EffectiveVoice() },
                ["stream"] = true
            }),
            ct);
        using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(ct));
        using var audio = new MemoryStream();
        int remaining = Limit * 2;
        bool finished = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if ((remaining -= line.Length + 1) < 0) throw new InvalidDataException();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") { finished = true; break; }
            if (data.Length == 0) continue;
            var chunk = JsonNode.Parse(data);
            if (chunk?["error"] != null) throw new InvalidDataException();
            if (chunk?["choices"] is not JsonArray { Count: > 0 } choices) continue;
            var item = choices[0];
            if (Text(item?["finish_reason"]) == "stop") finished = true;
            string encoded = Text(item?["delta"]?["audio"]?["data"]);
            if (encoded.Length == 0) continue;
            byte[] pcm = Convert.FromBase64String(encoded);
            if (pcm.Length % 2 != 0 || audio.Length + pcm.Length > 48000 * seconds) throw new InvalidDataException();
            audio.Write(pcm);
            play?.Invoke(pcm);
        }
        if (!finished || audio.Length < 6) throw new InvalidDataException();
        return audio.ToArray();
    }
}
