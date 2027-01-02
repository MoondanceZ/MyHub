using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub.Assistant;

internal enum Capability { Models, Chat, Stream, Audio, Transcribe, Speak, Tool, Hub }
internal record ProbeResult(bool Passed, string Message, string[]? Models = null);

internal sealed partial class AssistantProbe(AssistantSettings settings, HttpClient? mimoClient = null)
{
    // Only send the bearer to the configured service. Do not follow login/CDN redirects.
    static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };
    static readonly Lazy<byte[]> Sample = new(() =>
    {
        using var input = typeof(AssistantProbe).Assembly.GetManifestResourceStream("DeskHub.Assistant.Digits.wav")!;
        using var data = new MemoryStream();
        input.CopyTo(data);
        return data.ToArray();
    });
    const int Limit = 2 * 1024 * 1024;
    static readonly ProbeResult Passed = new(true, "通过");
    static ProbeResult Fail(string reason) => new(false, reason);

    internal async Task<ProbeResult> Run(Capability test, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        try
        {
            if (test == Capability.Hub)
            {
                if (string.IsNullOrWhiteSpace(settings.HubEndpoint)) return Fail("请填站点地址");
                if (string.IsNullOrWhiteSpace(settings.HubToken)) return Fail("请填设备 Token");
                return await ProbeHub(ct);
            }
            if (test == Capability.Speak)
            {
                if (settings.EffectiveTtsKey() == "") return Fail("请填 TTS 密钥");
                await PreviewVoice(ct);
                return Passed;
            }
            if (test == Capability.Transcribe)
            {
                if (settings.EffectiveAsrKey() == "") return Fail("请填 ASR 密钥");
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = CheckDigits(await RecognizeMimo(Sample.Value, ct));
                return result.Passed ? new(true, $"通过 {watch.Elapsed.TotalSeconds:0.00}s") : result;
            }
            if (settings.Key.Length == 0) return Fail("请填写 API Key");
            switch (test)
            {
                case Capability.Models:
                    var list = await ReadJson("models", null, ct);
                    if (list?["data"] is not JsonArray data) return Fail("模型列表格式不符");
                    var models = data.OfType<JsonObject>().Select(x => Text(x["id"]))
                        .Where(s => s.Length is > 0 and <= 160 && !s.Any(char.IsControl))
                        .Distinct().Order(StringComparer.OrdinalIgnoreCase).Take(1000).ToArray();
                    return models.Length > 0 ? new(true, $"已连接 · {models.Length} 个模型", models) : Fail("未返回模型");
                default:
                    return settings.Model == "" ? Fail("未填对话模型") : await Chat(test, ct);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Fail("请求超时"); }
        catch (HttpRequestException e)
        {
            return Fail(e.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "401 密钥无效",
                HttpStatusCode.Forbidden => "403 无权限",
                HttpStatusCode.NotFound => "404 路径或模型",
                HttpStatusCode.TooManyRequests => "429 限流或额度",
                { } code => $"HTTP {(int)code}",
                _ => "连接失败"
            });
        }
        catch (InvalidDataException) { return Fail("无效响应"); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        { return Fail("返回格式不符"); }
        catch (IOException) { return Fail("连接中断"); }
    }

    static string Text(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static ProbeResult CheckDigits(string value)
    {
        var digits = value.ToLowerInvariant().Replace("seven", "7").Replace("two", "2").Replace("nine", "9")
            .Replace("七", "7").Replace("二", "2").Replace("九", "9");
        return string.Concat(digits.Where(char.IsAsciiDigit)) == "729" ? Passed : Fail("数字未识别");
    }

    static StringContent Body(JsonObject obj)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms)) obj.WriteTo(writer);
        return new StringContent(Encoding.UTF8.GetString(ms.ToArray()), Encoding.UTF8, "application/json");
    }

    async Task<HttpResponseMessage> Send(string route, HttpContent? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(settings.BaseUri(), route));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
        req.Content = body;
        var res = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.IsSuccessStatusCode) return res;
        using (res) throw new HttpRequestException(null, null, res.StatusCode);
    }

    static async Task<byte[]> ReadBytes(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength > Limit) throw new InvalidDataException();
        await res.Content.LoadIntoBufferAsync(Limit, ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    async Task<JsonNode?> ReadJson(string route, HttpContent? body, CancellationToken ct)
    {
        using var reply = await Send(route, body, ct);
        return JsonNode.Parse(await ReadBytes(reply, ct));
    }

    async Task<ProbeResult> ProbeHub(CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.HubBaseUri(), "api/device/probe"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.HubToken.Trim());
        using var reply = await (mimoClient ?? Client).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!reply.IsSuccessStatusCode) throw new HttpRequestException(null, null, reply.StatusCode);
        var json = JsonNode.Parse(await ReadBytes(reply, ct));
        if (json?["ok"]?.GetValue<bool>() != true) return Fail("站点返回异常");
        var dev = Text(json["deviceName"]);
        var model = Text(json["chatModel"]);
        var voice = Text(json["ttsVoice"]);
        return new(true, $"已连接 · {dev} ({model} / {voice}) {watch.ElapsedMilliseconds}ms");
    }

    bool MimoChat => !settings.UseResponsesApi && (
        settings.BaseUri().Host.Equals("api.xiaomimimo.com", StringComparison.OrdinalIgnoreCase) ||
        settings.Model[(settings.Model.LastIndexOf('/') + 1)..].StartsWith("mimo-", StringComparison.OrdinalIgnoreCase));

    StringContent ChatBody(JsonObject request)
    {
        if (MimoChat) request["thinking"] = new JsonObject { ["type"] = "disabled" };
        return Body(request);
    }

    async Task<ProbeResult> Chat(Capability test, CancellationToken ct)
    {
        if (settings.UseResponsesApi && test is Capability.Chat or Capability.Stream)
        {
            JsonObject reqObj = new()
            {
                ["model"] = settings.Model,
                ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply only with OK." }),
                ["stream"] = test == Capability.Stream
            };
            using var resReply = await Send("responses", Body(reqObj), ct);
            var resBytes = await ReadBytes(resReply, ct);
            if (test == Capability.Stream)
            {
                bool found = false;
                foreach (var line in Encoding.UTF8.GetString(resBytes).Split('\n'))
                {
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var chunk = line[5..].Trim();
                    if (chunk is "" or "[DONE]") continue;
                    var evt = JsonNode.Parse(chunk);
                    if (evt?["error"] != null) return Fail("流返回错误");
                    if (Text(evt?["type"]) == "response.output_text.delta" && Text(evt?["delta"]).Length > 0) found = true;
                }
                return found ? Passed : Fail("未收到流式内容");
            }
            var resRoot = JsonNode.Parse(resBytes);
            var outText = Text(resRoot?["output_text"]).Trim();
            if (outText.Length == 0 && resRoot?["output"] is JsonArray outs)
            {
                foreach (var o in outs)
                    if (o?["content"] is JsonArray parts)
                        foreach (var p in parts)
                            outText += Text(p?["text"]);
            }
            return outText.Trim().Length > 0 ? Passed : Fail("未收到文字");
        }
        JsonObject user = new() { ["role"] = "user", ["content"] = "Reply only with OK." };
        JsonObject request = new() { ["model"] = settings.Model, ["messages"] = new JsonArray(user), ["stream"] = test == Capability.Stream };
        if (test == Capability.Audio)
        {
            user["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = "Transcribe the spoken numbers as digits only." },
                new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject
                    { ["format"] = "wav", ["data"] = Convert.ToBase64String(Sample.Value) } });
        }
        if (test == Capability.Tool)
        {
            user["content"] = "Call deskhub_ping once. Do not reply in text.";
            request["tools"] = JsonNode.Parse("""[{"type":"function","function":{"name":"deskhub_ping","parameters":{"type":"object","properties":{}}}}]""");
        }
        using var reply = await Send("chat/completions", ChatBody(request), ct);
        var bytes = await ReadBytes(reply, ct);
        if (test == Capability.Stream)
        {
            var found = false;
            foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n'))
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var chunk = line[5..].Trim();
                if (chunk == "[DONE]") break;
                if (chunk == "") continue;
                var evt = JsonNode.Parse(chunk);
                if (evt?["error"] != null) return Fail("流返回错误");
                if (evt?["choices"] is JsonArray { Count: > 0 } items && Text(items[0]?["delta"]?["content"]).Length > 0) found = true;
            }
            return found ? Passed : Fail("未收到流式内容");
        }
        var root = JsonNode.Parse(bytes);
        if (root?["choices"] is not JsonArray { Count: > 0 } choices) return Fail("未收到回答");
        var message = choices[0]?["message"];
        if (test == Capability.Tool)
            return message?["tool_calls"] is JsonArray calls && calls.Any(x => Text(x?["function"]?["name"]) == "deskhub_ping")
                ? Passed : Fail("未返回工具调用");
        var content = Text(message?["content"]).Trim();
        return test == Capability.Audio ? CheckDigits(content) : content.Length > 0 ? Passed : Fail("未收到文字");
    }
}
