using System.Text.Json;

namespace DeskHub.Sessions;

internal sealed class CodexTail
{
    long offset, modified, time;
    string state = Session.Unknown, turn = "", activity = "", model = "";
    string pendingAsyncQuestionCallId = "";
    int pendingAsyncQuestionCount;
    // Retain only a prefix of a partial line. Tool output can span many MB.
    readonly byte[] prefix = new byte[4096];
    int length;
    bool skip;
    internal readonly Dictionary<int, (long Time, double Used, long Reset)> Limits = [];

    void ReadLimits(ReadOnlySpan<byte> line, long at)
    {
        if (at <= 0 || at / 1000 > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return;
        using var doc = JsonDocument.Parse(line.ToArray());
        if (!doc.RootElement.TryGetProperty("payload", out var payload) ||
            !payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object ||
            !limits.TryGetProperty("limit_id", out var id) || !id.ValueEquals("codex")) return;
        foreach (var field in limits.EnumerateObject())
        {
            var w = field.Value;
            if (field.Name is not ("primary" or "secondary") || w.ValueKind != JsonValueKind.Object ||
                !w.TryGetProperty("window_minutes", out var minutes) || !minutes.TryGetInt32(out int duration) ||
                duration is not (300 or 10080) || !w.TryGetProperty("used_percent", out var used) ||
                !used.TryGetDouble(out double percent) || percent is < 0 or > 100 ||
                !w.TryGetProperty("resets_at", out var reset) || !reset.TryGetInt64(out long end)) continue;
            if (!Limits.TryGetValue(duration, out var last) || at / 1000 >= last.Time)
                Limits[duration] = (at / 1000, percent, end);
        }
    }

    internal Session Read(string path, string key, string title, byte[] buffer)
    {
        var info = new FileInfo(path);
        if (info.Length != offset || info.LastWriteTimeUtc.Ticks != modified)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long end = file.Length;
            if (offset >= end || offset == 0)
            {
                Limits.Clear();
                state = Session.Unknown;
                turn = "";
                activity = "";
                pendingAsyncQuestionCallId = "";
                pendingAsyncQuestionCount = 0;
                time = length = 0;
                offset = Math.Max(0, end - 1024 * 1024);
                skip = offset != 0;
            }
            file.Position = offset;
            while (offset < end)
            {
                int n = file.Read(buffer, 0, (int)Math.Min(end - offset, buffer.Length));
                if (n == 0) break;
                Consume(buffer.AsSpan(0, n));
                offset += n;
            }
            modified = info.LastWriteTimeUtc.Ticks;
        }
        int activeQuestions = state is Session.Running or Session.Waiting ? pendingAsyncQuestionCount : 0;
        string displayActivity = state is Session.Running or Session.Waiting
            ? (activity.Length > 0 ? activity : (activeQuestions > 0 ? "等待你的确认" : ""))
            : "";
        return new("Codex", key, title, state, time, turn, Questions: activeQuestions, Activity: displayActivity,
            Model: SessionLauncher.FormatModelDisplay(model));
    }

    void Consume(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int newline = data.IndexOf((byte)'\n');
            var part = newline < 0 ? data : data[..newline];
            int take = Math.Min(part.Length, prefix.Length - length);
            part[..take].CopyTo(prefix.AsSpan(length));
            length += take;
            if (newline < 0) return;
            if (!skip) Parse(prefix.AsSpan(0, length));
            skip = false;
            length = 0;
            data = data[(newline + 1)..];
        }
    }

    void Parse(ReadOnlySpan<byte> line)
    {
        if (line.IndexOf("\"turn_context\""u8) >= 0 && line.IndexOf("\"model\""u8) >= 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(line.ToArray());
                if (doc.RootElement.TryGetProperty("payload", out var p) &&
                    p.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                {
                    string m = (mEl.GetString() ?? "").Trim();
                    if (m.Length > 0) model = m;
                }
            }
            catch { }
            return;
        }
        if (line.IndexOf("\"response_item\""u8) >= 0 &&
            (line.IndexOf("\"function_call\""u8) >= 0 || line.IndexOf("\"custom_tool_call\""u8) >= 0))
        {
            ParseToolActivity(line);
            return;
        }
        if (line.IndexOf("send_user_message_question_reply"u8) >= 0)
        {
            pendingAsyncQuestionCallId = "";
            pendingAsyncQuestionCount = 0;
            return;
        }
        if (line.IndexOf("\"event_msg\""u8) < 0) return;
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: false, default);
            long at = 0;
            bool envelope = false, payload = false;
            string? next = null;
            string? id = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                int depth = reader.CurrentDepth;
                if (depth == 1 && reader.ValueTextEquals("timestamp"u8) && reader.Read() && reader.TryGetDateTimeOffset(out var date))
                    at = date.ToUnixTimeMilliseconds();
                else if (depth == 1 && reader.ValueTextEquals("payload"u8)) payload = true;
                else if (depth == 1 && reader.ValueTextEquals("type"u8) && reader.Read())
                    envelope = reader.ValueTextEquals("event_msg"u8);
                else if (depth == 2 && payload && reader.ValueTextEquals("type"u8) && reader.Read())
                {
                    if (envelope && reader.ValueTextEquals("token_count"u8))
                    {
                        ReadLimits(line, at);
                        return;
                    }
                    next = reader.GetString() switch
                    {
                        "task_started" or "user_message" => Session.Running,
                        "task_complete" => Session.Complete,
                        "turn_aborted" or "task_aborted" => Session.Stopped,
                        "task_failed" => Session.Failed,
                        "exec_approval_request" or "apply_patch_approval_request" or "request_user_input" => Session.Waiting,
                        "item_completed" when state is Session.Unknown or Session.Waiting or Session.Running => Session.Running,
                        _ => null
                    };
                    if (next == null) return;
                }
                else if (depth == 2 && payload && reader.ValueTextEquals("turn_id"u8) && reader.Read())
                {
                    id = reader.GetString();
                    if (envelope && next != null && at != 0) break;
                }
            }
            if (!envelope || next == null || at <= 0) return;
            state = next;
            time = at;
            turn = id ?? at.ToString();
            if (next is Session.Complete or Session.Stopped or Session.Failed)
            {
                activity = "";
                pendingAsyncQuestionCallId = "";
                pendingAsyncQuestionCount = 0;
            }
            else if (next == Session.Waiting)
                activity = line.IndexOf("\"request_user_input\""u8) >= 0 ? "等待你的确认" : "等待执行审批";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
    }

    void ParseToolActivity(ReadOnlySpan<byte> line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tEl) || !tEl.ValueEquals("response_item")) return;
            if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
            if (!p.TryGetProperty("type", out var ptEl) || ptEl.ValueKind != JsonValueKind.String) return;
            string? pt = ptEl.GetString();
            if (pt is not ("function_call" or "custom_tool_call")) return;
            string? name = p.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : "";
            if (string.Equals(name, "request_user_input_async", StringComparison.OrdinalIgnoreCase))
            {
                string? cid = p.TryGetProperty("call_id", out var cidEl) && cidEl.ValueKind == JsonValueKind.String ? cidEl.GetString() : "";
                pendingAsyncQuestionCallId = cid ?? "";
                int qCount = 1;
                if (p.TryGetProperty("arguments", out var qaEl))
                {
                    try
                    {
                        if (qaEl.ValueKind == JsonValueKind.String)
                        {
                            using var qDoc = JsonDocument.Parse(qaEl.GetString() ?? "{}");
                            if (qDoc.RootElement.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array && qArr.GetArrayLength() > 0)
                                qCount = qArr.GetArrayLength();
                        }
                        else if (qaEl.ValueKind == JsonValueKind.Object && qaEl.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array && qArr.GetArrayLength() > 0)
                        {
                            qCount = qArr.GetArrayLength();
                        }
                    }
                    catch { }
                }
                pendingAsyncQuestionCount = qCount;
            }
            string detail = p.TryGetProperty("arguments", out var argsEl)
                ? SessionActivityReader.ExtractToolDetail(name, argsEl)
                : p.TryGetProperty("input", out var inpEl) ? SessionActivityReader.ExtractToolDetail(name, inpEl) : "";
            string summary = SessionActivityReader.FormatToolSummary(name, detail);
            if (!string.IsNullOrWhiteSpace(summary)) activity = summary;
        }
        catch
        {
            if (line.IndexOf("\"request_user_input_async\""u8) >= 0)
            {
                pendingAsyncQuestionCount = Math.Max(1, pendingAsyncQuestionCount);
                activity = "等待你的确认";
            }
        }
    }
}
