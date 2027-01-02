using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskHub.Assistant;
using DeskHub.Scheduling;

namespace DeskHub.Sessions;

/// <summary>
/// Generates genuine context-aware next-prompt suggestions using an LLM (reusing DeskHub's
/// configured Assistant Chat API when available, or falling back to local `agy` low-effort CLI).
/// Results are strictly cached by (sessionKey, contextSignature) so 2.5s polling never re-invokes the LLM.
/// </summary>
internal static class SessionPromptPredictor
{
    sealed record CacheEntry(string Signature, string[] Suggestions, long CreatedTick);

    static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, Task<string[]>> InFlight = new(StringComparer.Ordinal);

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = TimeSpan.FromSeconds(18) };

    const string SystemPrompt = """
        你是一个 AI 编程助手会话的“下一次提问联想器”。
        根据提供的最近真实对话上下文（用户消息、AI 回复、待确认问题、变更文件名），站在用户视角，预测用户下一句最可能发出的 3 条简短、具体、自然的中文消息。
        严格要求：
        1. 必须紧扣最近 1~3 轮的真实话题、功能名、文件或报错，禁止输出“继续下一步”“总结一下进展”等泛泛套话。
        2. 模仿用户口吻：简短直接、口语化，每条 6~22 个汉字。
        3. 3 条建议尽量覆盖不同方向（例如：确认或推进当前方案、补充一个相关细节/优化、排查或测试验证）。
        4. 只输出合法的 JSON 字符串数组，例如 ["把桌面端也同步加上","切云端再测一下发图","检查断线重连时的边界"]，不要 Markdown 代码块、不要序号、不要任何解释。
        """;

    internal static string ComputeSignature(Session session, SessionActivityEntry[] items, SessionFileDiff[] files)
    {
        var sb = new StringBuilder();
        sb.Append(session.Key).Append('|').Append(session.State).Append('|').Append(files.Length).Append('|');
        int count = 0;
        for (int i = items.Length - 1; i >= 0 && count < 6; i--)
        {
            var e = items[i];
            if (e.Kind is not ("user" or "message" or "question")) continue;
            sb.Append(e.Kind).Append(':').Append(e.Detail.Length).Append(':');
            string tail = e.Detail.Length > 120 ? e.Detail[^120..] : e.Detail;
            sb.Append(tail).Append('\n');
            count++;
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16];
    }

    internal static void Invalidate(string sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey)) return;
        Cache.TryRemove(sessionKey, out _);
    }

    internal static string[] TryGetCached(Session session, SessionActivityEntry[] items, SessionFileDiff[] files)
    {
        if (!session.CanReply || session.State == Session.Running || items.Length == 0) return [];
        string sig = ComputeSignature(session, items, files);
        if (Cache.TryGetValue(session.Key, out var entry) && entry.Signature == sig)
            return entry.Suggestions;

        // If waiting on a structured question with explicit numbered options, surface those real options immediately.
        var latestQ = items.LastOrDefault(e => e.Kind == "question" && e.Status == "waiting");
        if (latestQ != null && !string.IsNullOrWhiteSpace(latestQ.Output))
        {
            var opts = latestQ.Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.Length > 26 ? s[..26] + "…" : s)
                .Take(3)
                .ToArray();
            if (opts.Length > 0) return opts;
        }
        return [];
    }

    internal static Task<string[]> PredictAsync(
        Session session,
        SessionActivityEntry[] items,
        SessionFileDiff[] files,
        CancellationToken ct)
    {
        if (!session.CanReply || items.Length == 0 || session.State == Session.Running)
            return Task.FromResult<string[]>([]);

        string sig = ComputeSignature(session, items, files);
        if (Cache.TryGetValue(session.Key, out var cached) && cached.Signature == sig)
            return Task.FromResult(cached.Suggestions);

        string flightKey = $"{session.Key}|{sig}";
        return InFlight.GetOrAdd(flightKey, _ => RunPredictionCoreAsync(session, items, files, sig, flightKey, ct));
    }

    static async Task<string[]> RunPredictionCoreAsync(
        Session session,
        SessionActivityEntry[] items,
        SessionFileDiff[] files,
        string sig,
        string flightKey,
        CancellationToken ct)
    {
        try
        {
            string contextPrompt = BuildContextPrompt(session, items, files);
            if (string.IsNullOrWhiteSpace(contextPrompt)) return [];

            string? raw = await TryCallConfiguredAssistantLlmAsync(contextPrompt, ct);
            if (string.IsNullOrWhiteSpace(raw))
                raw = await TryCallAgyFastCliAsync(contextPrompt, ct);

            var parsed = ParseSuggestionsJson(raw);
            if (parsed.Length > 0)
            {
                if (Cache.Count > 32) Cache.Clear();
                Cache[session.Key] = new CacheEntry(sig, parsed, Environment.TickCount64);
                return parsed;
            }
            return TryGetCached(session, items, files);
        }
        catch
        {
            return [];
        }
        finally
        {
            InFlight.TryRemove(flightKey, out _);
        }
    }

    static string BuildContextPrompt(Session session, SessionActivityEntry[] items, SessionFileDiff[] files)
    {
        var sb = new StringBuilder();
        sb.Append("会话标题：").Append(SessionActivityReader.SanitizeOneLine(session.Title, 80)).Append('\n');
        sb.Append("当前状态：").Append(session.State).Append('\n');
        if (files.Length > 0)
        {
            sb.Append("最近修改文件：")
              .Append(string.Join(", ", files.Take(8).Select(f => f.FileName)))
              .Append('\n');
        }
        sb.Append("\n最近对话（按时间顺序）：\n");

        var recent = items
            .Where(e => e.Kind is "user" or "message" or "question" || (e.Kind == "command" && e.Status == "failed"))
            .TakeLast(8)
            .ToArray();

        if (recent.Length == 0) return "";

        foreach (var e in recent)
        {
            string role = e.Kind switch
            {
                "user" => "用户",
                "message" => "AI",
                "question" => "待确认问题",
                _ => "失败命令"
            };
            string body = e.Detail;
            if (body.Length > 520)
                body = body[..240] + " … " + body[^240..];
            sb.Append('[').Append(role).Append("] ").Append(body.Trim()).Append('\n');
            if (e.Kind == "question" && !string.IsNullOrWhiteSpace(e.Output))
                sb.Append("[选项] ").Append(SessionActivityReader.SanitizeOneLine(e.Output, 220)).Append('\n');
        }
        return sb.ToString();
    }

    static async Task<string?> TryCallConfiguredAssistantLlmAsync(string contextPrompt, CancellationToken ct)
    {
        AssistantSettings? cfg;
        try
        {
            cfg = File.Exists(AssistantSettings.Location) ? AssistantSettings.Load(AssistantSettings.Location) : null;
        }
        catch
        {
            return null;
        }
        if (cfg == null) return null;
        if (string.IsNullOrWhiteSpace(cfg.Endpoint) ||
            string.IsNullOrWhiteSpace(cfg.Key) ||
            !AssistantSettings.SupportsTextTrial(cfg.Model))
            return null;

        try
        {
            var baseUri = cfg.BaseUri();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(14));

            if (cfg.UseResponsesApi)
            {
                var reqObj = new JsonObject
                {
                    ["model"] = cfg.Model.Trim(),
                    ["instructions"] = SystemPrompt,
                    ["input"] = contextPrompt,
                    ["max_output_tokens"] = 180
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "responses"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Key.Trim());
                req.Content = new StringContent(reqObj.ToJsonString(), Encoding.UTF8, "application/json");
                using var res = await Http.SendAsync(req, timeoutCts.Token);
                if (!res.IsSuccessStatusCode) return null;
                string body = await res.Content.ReadAsStringAsync(timeoutCts.Token);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("output_text", out var ot) && ot.ValueKind == JsonValueKind.String)
                    return ot.GetString();
                if (doc.RootElement.TryGetProperty("output", out var outArr) && outArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in outArr.EnumerateArray())
                    {
                        if (item.TryGetProperty("content", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in cArr.EnumerateArray())
                            {
                                if (c.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                                    return tEl.GetString();
                            }
                        }
                    }
                }
                return null;
            }
            else
            {
                var reqObj = new JsonObject
                {
                    ["model"] = cfg.Model.Trim(),
                    ["temperature"] = 0.4,
                    ["max_tokens"] = 180,
                    ["messages"] = new JsonArray(
                        new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
                        new JsonObject { ["role"] = "user", ["content"] = contextPrompt })
                };
                bool isMimo = baseUri.Host.Equals("api.xiaomimimo.com", StringComparison.OrdinalIgnoreCase) ||
                    cfg.Model[(cfg.Model.LastIndexOf('/') + 1)..].StartsWith("mimo-", StringComparison.OrdinalIgnoreCase);
                if (isMimo) reqObj["thinking"] = new JsonObject { ["type"] = "disabled" };

                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "chat/completions"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Key.Trim());
                req.Content = new StringContent(reqObj.ToJsonString(), Encoding.UTF8, "application/json");
                using var res = await Http.SendAsync(req, timeoutCts.Token);
                if (!res.IsSuccessStatusCode) return null;
                string body = await res.Content.ReadAsStringAsync(timeoutCts.Token);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    return content.GetString();
                }
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    static async Task<string?> TryCallAgyFastCliAsync(string contextPrompt, CancellationToken ct)
    {
        string? agyCli = DefaultScheduleActionRuntime.ResolveAgyCliPath();
        if (string.IsNullOrWhiteSpace(agyCli)) return null;

        string fullPrompt = SystemPrompt + "\n\n" + contextPrompt;
        string ext = Path.GetExtension(agyCli).ToLowerInvariant();
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (ext is ".cmd" or ".bat")
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(agyCli);
        }
        else
        {
            psi.FileName = agyCli;
        }
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add("Gemini Hydrogen (Low)");
        psi.ArgumentList.Add("--disable-slash-commands");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(fullPrompt);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(16));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            _ = await errTask;
            if (proc.ExitCode != 0) return null;
            return (await outTask).Trim();
        }
        catch
        {
            return null;
        }
    }

    internal static string[] ParseSuggestionsJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        string s = raw.Trim();
        int start = s.IndexOf('[');
        int end = s.LastIndexOf(']');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(s[start..(end + 1)]);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var result = new List<string>(3);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.String) continue;
                        string item = (el.GetString() ?? "").Replace("\r", " ").Replace("\n", " ").Trim().Trim('"', '“', '”');
                        if (item.Length is >= 2 and <= 36 &&
                            !result.Any(x => string.Equals(x, item, StringComparison.OrdinalIgnoreCase)))
                        {
                            result.Add(item);
                            if (result.Count >= 3) break;
                        }
                    }
                    if (result.Count > 0) return [.. result];
                }
            }
            catch { }
        }
        return [];
    }
}
