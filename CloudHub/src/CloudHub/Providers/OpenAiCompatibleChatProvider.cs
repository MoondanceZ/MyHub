using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CloudHub.Models;
using static CloudHub.Providers.ProviderHttp;

namespace CloudHub.Providers;

/// <summary>
/// OpenAI-compatible Chat LLM provider supporting both /v1/chat/completions and /v1/responses
/// (works with OpenAI, CLIProxyAPI, Xiaomi MiMo, new-api, DeepSeek, etc.).
/// </summary>
public sealed class OpenAiCompatibleChatProvider(HttpClient? httpClient = null) : IChatProvider
{
    private readonly HttpClient _http = httpClient ?? CreateDefaultClient();

    public async Task<ChatStreamResult> StreamChatAsync(
        AiSettings settings,
        JsonArray messages,
        JsonArray? tools,
        Action<string> onFullTextUpdate,
        CancellationToken ct)
    {
        if (settings.UseResponsesApi())
            return await StreamResponsesAsync(settings, messages, tools, onFullTextUpdate, ct);

        var key = settings.EffectiveChatKey();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("未配置对话 API Key");

        var request = new JsonObject
        {
            ["model"] = settings.ChatModel.Trim(),
            ["messages"] = JsonNode.Parse(messages.ToJsonString())!.AsArray(),
            ["stream"] = true
        };
        if (settings.IsMimoChat())
            request["thinking"] = new JsonObject { ["type"] = "disabled" };
        if (tools is { Count: > 0 })
            request["tools"] = JsonNode.Parse(tools.ToJsonString())!.AsArray();

        var endpoint = new Uri(settings.ChatBaseUri(), "chat/completions");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = JsonContent(request);

        var sw = Stopwatch.StartNew();
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Chat 失败 HTTP {(int)resp.StatusCode}: {Truncate(errBody, 200)}", null, resp.StatusCode);
        }

        if (resp.Content.Headers.ContentType?.MediaType?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (root?["error"] != null)
                throw new InvalidOperationException($"Chat 错误: {root["error"]?.ToJsonString()}");
            var msg = FirstChoice(root)?["message"];
            var calls = ParseNonStreamToolCalls(msg?["tool_calls"] as JsonArray);
            var text = Str(msg?["content"]).Trim();
            if (text.Length > 0) onFullTextUpdate(text);
            return new ChatStreamResult(text, calls, (int)sw.ElapsedMilliseconds);
        }

        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        var fullText = new StringBuilder();
        var toolAccum = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        int firstTokenMs = 0;

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0) continue;
            if (payload == "[DONE]") break;

            var chunk = JsonNode.Parse(payload);
            if (chunk?["error"] != null)
                throw new InvalidOperationException($"Chat 流错误: {chunk["error"]?.ToJsonString()}");

            var delta = FirstChoice(chunk)?["delta"];
            if (delta == null) continue;

            var piece = Str(delta["content"]);
            if (fullText.Length == 0) piece = piece.TrimStart();
            if (piece.Length > 0)
            {
                if (firstTokenMs == 0) firstTokenMs = (int)sw.ElapsedMilliseconds;
                fullText.Append(piece);
                onFullTextUpdate(fullText.ToString());
            }

            if (delta["tool_calls"] is JsonArray tcDelta)
            {
                foreach (var item in tcDelta.OfType<JsonObject>())
                {
                    int idx = item["index"]?.GetValue<int>() ?? 0;
                    if (!toolAccum.TryGetValue(idx, out var state))
                        state = ("", "", new StringBuilder());
                    var id = Str(item["id"]);
                    var fn = item["function"] as JsonObject;
                    var name = Str(fn?["name"]);
                    var argPart = Str(fn?["arguments"]);
                    if (id.Length > 0) state.Id = id;
                    if (name.Length > 0) state.Name += name;
                    if (argPart.Length > 0) state.Args.Append(argPart);
                    toolAccum[idx] = state;
                }
            }
        }

        var toolCalls = toolAccum.Values
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => new ChatToolCall(
                string.IsNullOrEmpty(t.Id) ? $"call_{Guid.NewGuid():N}"[..12] : t.Id,
                t.Name,
                string.IsNullOrWhiteSpace(t.Args.ToString()) ? "{}" : t.Args.ToString()))
            .ToList();

        return new ChatStreamResult(fullText.ToString().TrimEnd(), toolCalls, firstTokenMs);
    }

    private async Task<ChatStreamResult> StreamResponsesAsync(
        AiSettings settings,
        JsonArray messages,
        JsonArray? tools,
        Action<string> onFullTextUpdate,
        CancellationToken ct)
    {
        var key = settings.EffectiveChatKey();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("未配置对话 API Key");

        string instructions = "";
        var input = new JsonArray();
        foreach (var node in messages.OfType<JsonObject>())
        {
            var role = Str(node["role"]);
            if (role == "system")
            {
                instructions = Str(node["content"]);
                continue;
            }
            if (role == "tool")
            {
                input.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = Str(node["tool_call_id"]),
                    ["output"] = Str(node["content"])
                });
                continue;
            }
            if (role == "assistant" && node["tool_calls"] is JsonArray tcs && tcs.Count > 0)
            {
                foreach (var tc in tcs.OfType<JsonObject>())
                {
                    var fn = tc["function"] as JsonObject;
                    input.Add(new JsonObject
                    {
                        ["type"] = "function_call",
                        ["call_id"] = Str(tc["id"]),
                        ["name"] = Str(fn?["name"]),
                        ["arguments"] = string.IsNullOrWhiteSpace(Str(fn?["arguments"])) ? "{}" : Str(fn?["arguments"])
                    });
                }
                continue;
            }
            input.Add(new JsonObject
            {
                ["role"] = role,
                ["content"] = Str(node["content"])
            });
        }

        var request = new JsonObject
        {
            ["model"] = settings.ChatModel.Trim(),
            ["input"] = input,
            ["stream"] = true
        };
        if (!string.IsNullOrWhiteSpace(instructions))
            request["instructions"] = instructions;
        if (tools is { Count: > 0 })
        {
            var respTools = new JsonArray();
            foreach (var t in tools.OfType<JsonObject>())
            {
                var fn = t["function"] as JsonObject;
                if (fn == null) continue;
                respTools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = Str(fn["name"]),
                    ["description"] = Str(fn["description"]),
                    ["parameters"] = fn["parameters"]?.DeepClone() ?? new JsonObject()
                });
            }
            if (respTools.Count > 0) request["tools"] = respTools;
        }

        var endpoint = new Uri(settings.ChatBaseUri(), "responses");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = JsonContent(request);

        var sw = Stopwatch.StartNew();
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Responses API 失败 HTTP {(int)resp.StatusCode}: {Truncate(errBody, 200)}", null, resp.StatusCode);
        }

        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        var fullText = new StringBuilder();
        var toolCalls = new List<ChatToolCall>();
        int firstTokenMs = 0;

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]") continue;

            var evt = JsonNode.Parse(payload);
            var evtType = Str(evt?["type"]);
            if (evtType == "error" || evt?["error"] != null)
                throw new InvalidOperationException($"Responses 流错误: {(evt?["error"] ?? evt)?.ToJsonString()}");

            if (evtType == "response.output_text.delta")
            {
                var piece = Str(evt?["delta"]);
                if (fullText.Length == 0) piece = piece.TrimStart();
                if (piece.Length > 0)
                {
                    if (firstTokenMs == 0) firstTokenMs = (int)sw.ElapsedMilliseconds;
                    fullText.Append(piece);
                    onFullTextUpdate(fullText.ToString());
                }
            }
            else if (evtType == "response.output_item.done" && evt?["item"] is JsonObject item && Str(item["type"]) == "function_call")
            {
                var name = Str(item["name"]);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var callId = Str(item["call_id"]);
                    var args = Str(item["arguments"]);
                    toolCalls.Add(new ChatToolCall(
                        string.IsNullOrEmpty(callId) ? $"call_{Guid.NewGuid():N}"[..12] : callId,
                        name,
                        string.IsNullOrWhiteSpace(args) ? "{}" : args));
                }
            }
        }

        return new ChatStreamResult(fullText.ToString().TrimEnd(), toolCalls, firstTokenMs);
    }

    public async Task<ModelListResult> ListModelsAsync(AiSettings settings, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var key = settings.EffectiveChatKey();
            if (string.IsNullOrEmpty(key)) return new ModelListResult(false, [], "未配置对话 API Key", 0);

            var endpoint = new Uri(settings.ChatBaseUri(), "models");
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                return new ModelListResult(false, [], $"HTTP {(int)resp.StatusCode}: {Truncate(errBody, 140)}", (int)sw.ElapsedMilliseconds);
            }

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (root?["data"] is not JsonArray arr)
                return new ModelListResult(false, [], "返回格式不含 data 数组", (int)sw.ElapsedMilliseconds);

            var models = arr.OfType<JsonObject>()
                .Select(x => Str(x["id"]).Trim())
                .Where(id => id.Length is > 0 and <= 160)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return models.Length > 0
                ? new ModelListResult(true, models, $"已拉取 {models.Length} 个模型", (int)sw.ElapsedMilliseconds)
                : new ModelListResult(false, [], "接口未返回任何模型", (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new ModelListResult(false, [], ex.Message, (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<ProbeStatus> ProbeAsync(AiSettings settings, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var msgs = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "只回复OK" });
            var res = await StreamChatAsync(settings, msgs, null, _ => { }, ct);
            return string.IsNullOrWhiteSpace(res.Text)
                ? new ProbeStatus(false, "未返回内容", (int)sw.ElapsedMilliseconds)
                : new ProbeStatus(true, $"对话连通: {Truncate(res.Text, 30)}", (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new ProbeStatus(false, ex.Message, (int)sw.ElapsedMilliseconds);
        }
    }

    private static List<ChatToolCall> ParseNonStreamToolCalls(JsonArray? arr)
    {
        var list = new List<ChatToolCall>();
        if (arr == null) return list;
        foreach (var item in arr.OfType<JsonObject>())
        {
            var fn = item["function"] as JsonObject;
            var name = Str(fn?["name"]);
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new ChatToolCall(Str(item["id"]), name, Str(fn?["arguments"])));
        }
        return list;
    }
}
