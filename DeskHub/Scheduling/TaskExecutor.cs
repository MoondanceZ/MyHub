using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskHub.Assistant;
using DeskHub.Mobile;
using DeskHub.Sessions;

namespace DeskHub.Scheduling;

internal sealed record ActionOutcome(
    string Status,
    string Reason,
    string Summary,
    string Detail,
    string? NotifyTitle = null,
    string? NotifyBody = null);

internal interface IScheduleActionRuntime
{
    Task<ActionOutcome> ExecuteAsync(ScheduledTask task, string runId, DateTime localDate, CancellationToken ct);
    Task<ActionOutcome> ExecuteAsync(ScheduledTask task, string runId, DateTime localDate, Action<string>? onOutput, CancellationToken ct) =>
        ExecuteAsync(task, runId, localDate, ct);
    (bool Available, string Message) CheckAiCapability(ScheduleAction? action = null, bool hasPendingApiKey = false);
    Task<(bool Ok, string Message, string[] Models)> FetchAiModelsAsync(ScheduleAction action, string? pendingApiKey, CancellationToken ct);
}

internal sealed class DefaultScheduleActionRuntime(
    Func<Session[]> getSessions,
    Func<AssistantSettings?> loadAssistantSettings,
    ScheduleSecretStore secrets,
    TimeZoneInfo? timeZone = null,
    HttpClient? httpClient = null) : IScheduleActionRuntime
{
    readonly TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;

    internal static DefaultScheduleActionRuntime CreateDefault(SessionMonitor sessions, ScheduleSecretStore secrets) =>
        new(
            () => sessions.Rows,
            () =>
            {
                try { return File.Exists(AssistantSettings.Location) ? AssistantSettings.Load(AssistantSettings.Location) : null; }
                catch { return null; }
            },
            secrets);

    internal static string? ResolveCodexCliPath(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            string p = customPath.Trim();
            return File.Exists(p) ? p : null;
        }

        string? fromPath = FindOnPath("codex.exe", "codex.cmd", "codex.bat");
        if (fromPath != null) return fromPath;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] fallbacks =
        [
            Path.Combine(userProfile, ".codex", "bin", "codex.cmd"),
            Path.Combine(userProfile, ".codex", "bin", "codex.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codex.cmd")
        ];
        return fallbacks.FirstOrDefault(File.Exists);
    }

    internal static string? ResolveAgyCliPath(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            string p = customPath.Trim();
            return File.Exists(p) ? p : null;
        }

        string? fromPath = FindOnPath("agy.exe", "agy.cmd", "agy.bat");
        if (fromPath != null) return fromPath;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] fallbacks =
        [
            Path.Combine(localAppData, "agy", "bin", "agy.exe"),
            Path.Combine(localAppData, "Programs", "agy", "bin", "agy.exe")
        ];
        return fallbacks.FirstOrDefault(File.Exists);
    }

    static string? FindOnPath(params string[] names)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (dir.Length == 0 || !Directory.Exists(dir)) continue;
            foreach (var name in names)
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    public (bool Available, string Message) CheckAiCapability(ScheduleAction? action = null, bool hasPendingApiKey = false)
    {
        var provider = action?.AiProvider ?? AiBriefProvider.CustomApi;
        switch (provider)
        {
            case AiBriefProvider.CustomApi:
            {
                if (string.IsNullOrWhiteSpace(action?.AiEndpoint))
                    return (false, "请填写独立的自定义 API 接口地址（无需修改 AI 助手的站点配置）。");
                try { _ = AssistantSettings.ParseEndpoint(action.AiEndpoint, "接口地址", appendV1: true); }
                catch (ArgumentException ex) { return (false, ex.Message); }

                if (string.IsNullOrWhiteSpace(action.AiModel) || !AssistantSettings.SupportsTextTrial(action.AiModel))
                    return (false, "请填写支持纯文本对话的模型名称。");
                bool hasKey = hasPendingApiKey || secrets.HasSecret(action.AiSecretRef);
                if (!hasKey)
                    return (false, "请填写 API Key（将以 Windows DPAPI 加密独立保存，不写入明文数据库）。");

                var (firstMode, _) = InferApiModeOrder(action.AiEndpoint, action.AiModel);
                string modeLabel = firstMode == "responses" ? "自动识别 · 优先 Responses" : "自动识别 · 优先 Chat";
                return (true, $"独立自定义 API 就绪：{action.AiModel.Trim()}（{modeLabel}，密钥 DPAPI 加密）");
            }

            case AiBriefProvider.CodexCli:
            {
                string? path = ResolveCodexCliPath(action?.AiCliPath);
                if (path == null)
                    return (false, string.IsNullOrWhiteSpace(action?.AiCliPath)
                        ? "未在系统中检测到 codex CLI，可点击「选择文件」手动指定 codex.cmd 或 codex.exe。"
                        : "指定的 Codex CLI 路径不存在，请重新选择。");
                return (true, "Codex CLI 已就绪（自主工具执行，临时会话不写入历史）");
            }

            case AiBriefProvider.AgyCli:
            {
                string? path = ResolveAgyCliPath(action?.AiCliPath);
                if (path == null)
                    return (false, string.IsNullOrWhiteSpace(action?.AiCliPath)
                        ? "未在系统中检测到 agy CLI，可点击「选择文件」手动指定 agy.exe。"
                        : "指定的 AGY CLI 路径不存在，请重新选择。");
                return (true, "AGY CLI 已就绪（自主工具执行）");
            }

            case AiBriefProvider.Assistant:
            default:
            {
                var cfg = loadAssistantSettings();
                if (cfg == null)
                    return (false, "尚未配置 AI 助手。你可以直接切换上方「自定义 API」「Codex CLI」或「AGY CLI」，无需改动 AI 助手。");

                bool hasUsableCustomChat = !string.IsNullOrWhiteSpace(cfg.Endpoint) &&
                    !string.IsNullOrWhiteSpace(cfg.Key) &&
                    AssistantSettings.SupportsTextTrial(cfg.Model);

                if (hasUsableCustomChat)
                {
                    string extra = cfg.IsHubMode ? "（已自动读取 AI 助手保存的自定义对话配置，不影响站点模式）" : "（独立上下文，禁用工具调用）";
                    return (true, $"复用 AI 助手模型：{cfg.Model}{extra}");
                }

                if (cfg.IsHubMode)
                    return (false, "当前 AI 助手仅配置了 CloudHub 站点模式。无需切换 AI 助手，可直接选择上方「自定义 API」「Codex CLI」或「AGY CLI」。");

                return (false, "AI 助手的自定义对话接口、API Key 或模型尚未填写完整；也可以直接选择上方独立引擎。");
            }
        }
    }

    public async Task<(bool Ok, string Message, string[] Models)> FetchAiModelsAsync(
        ScheduleAction action,
        string? pendingApiKey,
        CancellationToken ct)
    {
        switch (action.AiProvider)
        {
            case AiBriefProvider.CustomApi:
            {
                if (string.IsNullOrWhiteSpace(action.AiEndpoint))
                    return (false, "请先填写自定义 API 接口地址", []);
                string? key = !string.IsNullOrWhiteSpace(pendingApiKey)
                    ? pendingApiKey.Trim()
                    : secrets.GetSecret(action.AiSecretRef);
                if (string.IsNullOrWhiteSpace(key))
                    return (false, "请先填写 API Key", []);

                AssistantSettings cfg;
                try
                {
                    cfg = new AssistantSettings
                    {
                        Mode = "custom",
                        ChatApiMode = string.Equals(action.AiApiMode, "responses", StringComparison.OrdinalIgnoreCase)
                            ? "responses" : "chat_completions",
                        Endpoint = AssistantSettings.ParseEndpoint(action.AiEndpoint, "接口地址", appendV1: true).AbsoluteUri.TrimEnd('/'),
                        Key = AssistantSettings.ValidSecret(key, "API Key"),
                        Model = ""
                    };
                }
                catch (ArgumentException ex)
                {
                    return (false, ex.Message, []);
                }

                var probe = new AssistantProbe(cfg);
                var res = await probe.Run(Capability.Models, ct);
                if (!res.Passed || res.Models is not { Length: > 0 })
                    return (false, string.IsNullOrWhiteSpace(res.Message) ? "未获取到可用模型" : res.Message, []);

                var filtered = res.Models
                    .Where(AssistantSettings.SupportsTextTrial)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return filtered.Length > 0
                    ? (true, $"已获取 {filtered.Length} 个文本模型", filtered)
                    : (false, "接口未返回支持纯文本的模型", []);
            }

            case AiBriefProvider.CodexCli:
            {
                string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") ?? "";
                if (string.IsNullOrWhiteSpace(codexHome))
                    codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                string cachePath = Path.Combine(codexHome, "models_cache.json");
                if (!File.Exists(cachePath))
                    return (false, "未找到本机 Codex 模型缓存（请先运行一次 codex 登录，或直接手动输入模型名）", []);
                try
                {
                    string json = await File.ReadAllTextAsync(cachePath, Encoding.UTF8, ct);
                    var models = ParseCodexModelsCacheJson(json);
                    return models.Length > 0
                        ? (true, $"已读取 {models.Length} 个 Codex 可用模型", models)
                        : (false, "Codex 模型缓存中未找到可用模型，可直接手动输入", []);
                }
                catch (Exception ex) when (ex is IOException or JsonException)
                {
                    return (false, "读取 Codex 模型缓存失败，可直接手动输入", []);
                }
            }

            case AiBriefProvider.AgyCli:
            {
                string? cliPath = ResolveAgyCliPath(action.AiCliPath);
                if (cliPath == null)
                    return (false, "未检测到本机 AGY CLI，请确认已安装或先选择 agy.exe", []);

                string ext = Path.GetExtension(cliPath).ToLowerInvariant();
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
                    psi.ArgumentList.Add(cliPath);
                }
                else
                {
                    psi.FileName = cliPath;
                }
                psi.ArgumentList.Add("models");

                var (started, exitCode, timedOut, stdout, stderr) = await RunCliProcessAsync(psi, stdinText: null, TimeSpan.FromSeconds(25), ct);
                if (timedOut) return (false, "获取 AGY 模型列表超时", []);
                if (!started) return (false, string.IsNullOrWhiteSpace(stderr) ? "无法启动 agy models" : stderr, []);

                var models = ParseAgyModelsOutput(stdout);
                if (models.Length > 0)
                    return (true, $"已获取 {models.Length} 个 AGY 可用模型", models);
                return (false, exitCode == 0 ? "未返回模型列表，可直接手动输入" : $"获取失败（退出码 {exitCode}），请确认 agy 已登录", []);
            }

            default:
                return (false, "当前模式复用 AI 助手模型，无需单独拉取", []);
        }
    }

    internal static string[] ParseCodexModelsCacheJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("models", out var modelsProp) || modelsProp.ValueKind != JsonValueKind.Array)
            return [];

        List<(string Slug, int Priority)> items = [];
        foreach (var item in modelsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("slug", out var slugProp) || slugProp.ValueKind != JsonValueKind.String) continue;
            string slug = (slugProp.GetString() ?? "").Trim();
            if (slug.Length == 0 || slug.Length > 160 || slug.Any(char.IsControl)) continue;

            if (item.TryGetProperty("visibility", out var visProp) && visProp.ValueKind == JsonValueKind.String &&
                string.Equals(visProp.GetString(), "hide", StringComparison.OrdinalIgnoreCase))
                continue;

            int priority = item.TryGetProperty("priority", out var priProp) && priProp.TryGetInt32(out int p) ? p : int.MaxValue;
            items.Add((slug, priority));
        }

        return [.. items
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Slug, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Slug)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    internal static string[] ParseAgyModelsOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        List<string> models = [];
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("Fetching ", StringComparison.OrdinalIgnoreCase)) continue;
            int tabIdx = line.IndexOf('\t');
            string id = (tabIdx > 0 ? line[..tabIdx] : line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]).Trim();
            if (id.Length is > 0 and <= 160 && !id.Any(char.IsControl) && !id.StartsWith('-'))
                models.Add(id);
        }
        return [.. models.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public Task<ActionOutcome> ExecuteAsync(ScheduledTask task, string runId, DateTime localDate, CancellationToken ct) =>
        ExecuteAsync(task, runId, localDate, onOutput: null, ct);

    public Task<ActionOutcome> ExecuteAsync(ScheduledTask task, string runId, DateTime localDate, Action<string>? onOutput, CancellationToken ct) =>
        task.Action.Kind switch
        {
            ActionKind.Reminder => Task.FromResult(ExecuteReminder(task)),
            ActionKind.PcControl => Task.FromResult(ExecutePcControl(task.Action)),
            ActionKind.LaunchAppOrScript => ExecuteProcessAsync(task.Action, ct, onOutput),
            ActionKind.AiBrief => ExecuteAiBriefAsync(task, localDate, ct, onOutput),
            _ => Task.FromResult(new ActionOutcome(RunStatus.Failed, "未知动作类型", "动作类型不受支持", ""))
        };

    static ActionOutcome ExecuteReminder(ScheduledTask task)
    {
        string title = string.IsNullOrWhiteSpace(task.Action.ReminderTitle) ? task.Name : task.Action.ReminderTitle.Trim();
        string body = string.IsNullOrWhiteSpace(task.Action.ReminderBody) ? "定时提醒时间到" : task.Action.ReminderBody.Trim();
        return new ActionOutcome(
            RunStatus.Succeeded,
            "",
            "已通知",
            $"提醒标题：{title}\n提醒内容：{body}",
            NotifyTitle: title,
            NotifyBody: body);
    }

    static ActionOutcome ExecutePcControl(ScheduleAction action)
    {
        switch (action.PcCommand)
        {
            case PcControlKind.LockScreen:
            {
                var (ok, alreadyLocked) = PcControlService.TryLockScreen();
                if (!ok) return new ActionOutcome(RunStatus.Failed, "系统拒绝锁屏", "锁屏失败", "Windows LockWorkStation 返回失败。");
                return alreadyLocked
                    ? new ActionOutcome(RunStatus.Succeeded, "", "已锁定", "系统已处于锁屏状态，无需重复操作。")
                    : new ActionOutcome(RunStatus.Succeeded, "", "已锁定", "已向 Windows 提交锁屏请求。");
            }

            case PcControlKind.TurnOffDisplay:
            {
                bool ok = PcControlService.TryTurnOffDisplay();
                return ok
                    ? new ActionOutcome(RunStatus.Succeeded, "", "已关屏", "已向系统发送关闭显示器指令。")
                    : new ActionOutcome(RunStatus.Failed, "关闭显示器失败", "关屏失败", "系统未能接受关闭显示器消息。");
            }

            case PcControlKind.SetMute:
            {
                var (ok, _, _) = PcControlService.SetMute(true);
                return ok
                    ? new ActionOutcome(RunStatus.Succeeded, "", "已静音", "已显式将系统主音量设为静音。")
                    : new ActionOutcome(RunStatus.Failed, "音量设备不可用", "静音失败", "未能设置默认音频输出静音状态。");
            }

            case PcControlKind.SetVolume:
            {
                int target = Math.Clamp(action.VolumePercent, 0, 100);
                var (ok, actual, _) = PcControlService.TrySetMasterVolume(target);
                return ok
                    ? new ActionOutcome(RunStatus.Succeeded, "", $"音量 {actual}%", $"已将系统主音量调整为 {actual}%。")
                    : new ActionOutcome(RunStatus.Failed, "音量设备不可用", "调音量失败", "未能设置默认音频输出音量。");
            }

            default:
                return new ActionOutcome(RunStatus.Failed, "未知控制命令", "控制失败", "");
        }
    }

    internal static async Task<ActionOutcome> ExecuteProcessAsync(ScheduleAction action, CancellationToken ct, Action<string>? onOutput = null)
    {
        string rawPath = (action.ExecutablePath ?? "").Trim();
        if (rawPath.Length >= 2 && rawPath[0] == '"' && rawPath[^1] == '"')
            rawPath = rawPath[1..^1].Trim();
        if (string.IsNullOrEmpty(rawPath))
            return new ActionOutcome(RunStatus.Failed, "未配置路径", "未选择程序或脚本", "请在任务编辑中选择本机文件。");

        if (!File.Exists(rawPath))
        {
            string fileName = Path.GetFileName(rawPath);
            return new ActionOutcome(RunStatus.Failed, "文件不存在", $"未找到 {fileName}", $"目标文件已移动或删除，请在任务编辑中重新选择（文件名：{fileName}）。");
        }

        string? workDir = string.IsNullOrWhiteSpace(action.WorkingDirectory)
            ? Path.GetDirectoryName(rawPath)
            : action.WorkingDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(workDir) && !Directory.Exists(workDir))
        {
            return new ActionOutcome(RunStatus.Failed, "工作目录不存在", "工作目录无效", "指定的工作目录不存在，请检查任务配置。");
        }

        string ext = Path.GetExtension(rawPath).ToLowerInvariant();
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (ext == ".ps1")
        {
            psi.FileName = "powershell.exe";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(rawPath);
        }
        else if (ext == ".py")
        {
            psi.FileName = "python";
            psi.ArgumentList.Add(rawPath);
        }
        else if (ext is ".bat" or ".cmd")
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(rawPath);
        }
        else
        {
            psi.FileName = rawPath;
        }

        if (action.Arguments != null)
        {
            foreach (var arg in action.Arguments)
            {
                if (!string.IsNullOrWhiteSpace(arg))
                    psi.ArgumentList.Add(arg);
            }
        }

        string displayName = Path.GetFileName(rawPath);
        Process? proc = null;
        try
        {
            onOutput?.Invoke(FormatCommandBanner(psi));
            proc = Process.Start(psi);
            if (proc == null)
                return new ActionOutcome(RunStatus.Failed, "启动失败", $"未能启动 {displayName}", "系统未能创建进程。");

            int timeoutSec = Math.Clamp(action.TimeoutSeconds, 5, 3600);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            var stdoutTask = StreamAndDrainAsync(proc.StandardOutput, 2048, keepTail: false, onOutput, timeoutCts.Token);
            var stderrTask = StreamAndDrainAsync(proc.StandardError, 2048, keepTail: true, onOutput, timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryKillProcessTree(proc);
                throw;
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(proc);
                onOutput?.Invoke($"\n[执行超时] 脚本运行超过 {timeoutSec} 秒已强制终止。\n");
                return new ActionOutcome(
                    RunStatus.Failed,
                    "执行超时",
                    $"执行超时（{timeoutSec}s）",
                    $"脚本运行超过 {timeoutSec} 秒已强制终止。");
            }

            string stdout = "";
            string stderr = "";
            try { stdout = SanitizeText(await stdoutTask); } catch { }
            try { stderr = SanitizeText(await stderrTask); } catch { }

            int code = proc.ExitCode;
            if (code == 0)
            {
                string detail = string.IsNullOrWhiteSpace(stdout)
                    ? $"脚本 {displayName} 正常退出（退出码 0）。"
                    : $"脚本 {displayName} 正常退出（退出码 0）。\n输出摘要：\n{stdout}";
                return new ActionOutcome(RunStatus.Succeeded, "", "执行完成", detail);
            }

            string errDetail = !string.IsNullOrWhiteSpace(stderr)
                ? $"脚本 {displayName} 异常退出（退出码 {code}）。\n错误摘要：\n{stderr}"
                : !string.IsNullOrWhiteSpace(stdout)
                    ? $"脚本 {displayName} 异常退出（退出码 {code}）。\n输出摘要：\n{stdout}"
                    : $"脚本 {displayName} 异常退出（退出码 {code}）。";
            return new ActionOutcome(RunStatus.Failed, $"退出码 {code}", $"失败 · 退出码 {code}", errDetail);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new ActionOutcome(RunStatus.Failed, "启动异常", $"无法运行 {displayName}", SanitizeText(ex.Message));
        }
        finally
        {
            proc?.Dispose();
        }
    }

    async Task<ActionOutcome> ExecuteAiBriefAsync(ScheduledTask task, DateTime localDate, CancellationToken ct, Action<string>? onOutput = null)
    {
        var action = task.Action;

        // Legacy session-only tasks (WorkflowVersion == 0 with empty CustomPrompt) skip cleanly when no sessions updated today.
        if (action.WorkflowVersion == 0 && string.IsNullOrWhiteSpace(action.CustomPrompt))
        {
            var todaySessions = CollectTodaySessions(getSessions(), localDate, tz);
            if (todaySessions.Length == 0)
            {
                return new ActionOutcome(RunStatus.Skipped, "今日无更新会话", "无更新会话 · 已跳过",
                    "今日没有更新的 AI 会话，本次简报已跳过且未调用模型。");
            }
        }

        return await ExecuteMafAgentTaskAsync(task, localDate, ct, onOutput);
    }

    async Task<ActionOutcome> ExecuteMafAgentTaskAsync(ScheduledTask task, DateTime localDate, CancellationToken ct, Action<string>? onOutput = null)
    {
        var action = task.Action;
        if (action.AiProvider is AiBriefProvider.CodexCli or AiBriefProvider.AgyCli)
            return await ExecuteCliAgentTaskAsync(task, localDate, ct, onOutput);

        // Resolve Custom API or Assistant config for official MAF ChatClientAgent
        AssistantSettings cfg;
        string[] modesToTry;
        bool isCustomApi = action.AiProvider == AiBriefProvider.CustomApi;

        if (isCustomApi)
        {
            string? key = secrets.GetSecret(action.AiSecretRef);
            if (string.IsNullOrWhiteSpace(action.AiEndpoint) || string.IsNullOrWhiteSpace(key) ||
                !AssistantSettings.SupportsTextTrial(action.AiModel))
            {
                return new ActionOutcome(RunStatus.Failed, "自定义 API 未配置完整", "失败 · 配置不完整",
                    "请检查任务中的自定义接口地址、API Key 和模型名称。");
            }
            try
            {
                var (primary, fallback) = InferApiModeOrder(action.AiEndpoint, action.AiModel);
                modesToTry = [primary, fallback];
                cfg = new AssistantSettings
                {
                    Mode = "custom",
                    ChatApiMode = primary,
                    Endpoint = AssistantSettings.ParseEndpoint(action.AiEndpoint, "接口地址", appendV1: true).AbsoluteUri.TrimEnd('/'),
                    Key = AssistantSettings.ValidSecret(key, "API Key"),
                    Model = action.AiModel.Trim()
                };
            }
            catch (ArgumentException ex)
            {
                return new ActionOutcome(RunStatus.Failed, "自定义 API 参数无效", "失败 · 参数无效", SanitizeText(ex.Message));
            }
        }
        else
        {
            var loaded = loadAssistantSettings();
            if (loaded == null)
                return new ActionOutcome(RunStatus.Failed, "模型未配置", "失败 · 模型未配置",
                    "尚未配置 AI 助手。可直接将本任务切换为「自定义 API」「Codex CLI」或「AGY CLI」。");
            bool hasCustomChat = !string.IsNullOrWhiteSpace(loaded.Endpoint) &&
                !string.IsNullOrWhiteSpace(loaded.Key) &&
                AssistantSettings.SupportsTextTrial(loaded.Model);
            if (!hasCustomChat)
            {
                return loaded.IsHubMode
                    ? new ActionOutcome(RunStatus.Failed, "站点模式未开放", "失败 · 站点模式暂不支持",
                        "CloudHub 站点模式暂未开放定时纯文本接口。请在本任务中改用「自定义 API」「Codex CLI」或「AGY CLI」。")
                    : new ActionOutcome(RunStatus.Failed, "模型未配置", "失败 · 模型配置不完整",
                        "请检查 AI 助手的自定义接口地址、API Key 和模型设置。");
            }
            cfg = loaded with { Mode = "custom" };
            var (primary, fallback) = cfg.UseResponsesApi ? ("responses", "chat_completions") : ("chat_completions", "responses");
            modesToTry = [primary, fallback];
        }

        var res = await MafAgentRuntime.RunMafAgentAsync(
            task, cfg, modesToTry, isCustomApi, localDate, tz,
            getSessions, httpClient, ct, onOutput);

        string safeOutput = SanitizeText(res.Output, maxLen: 4000);
        string detail = MafAgentRuntime.FormatExecutionDetail(res.Traces, res.EngineLabel, safeOutput);
        if (!res.Ok)
        {
            return new ActionOutcome(
                RunStatus.Failed,
                res.Reason,
                $"失败 · {res.Reason}",
                detail,
                NotifyTitle: $"{task.Name} · 执行失败",
                NotifyBody: $"{res.Reason}，点击查看执行详情。");
        }

        string summary = res.Traces.Length > 0 ? $"执行完成（{res.Traces.Length} 步）" : "执行完成";
        return new ActionOutcome(
            RunStatus.Succeeded,
            "",
            summary,
            detail,
            NotifyTitle: $"{task.Name} · 执行完成",
            NotifyBody: $"{summary}，点击打开 DeskHub 查看详情。");
    }

    async Task<ActionOutcome> ExecuteCliAgentTaskAsync(ScheduledTask task, DateTime localDate, CancellationToken ct, Action<string>? onOutput = null)
    {
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
        string systemPrompt = MafAgentRuntime.BuildMafSystemPrompt(task, nowLocal);
        string userPrompt = MafAgentRuntime.BuildEffectiveUserPrompt(task, localDate);

        ActionOutcome rawOutcome = task.Action.AiProvider == AiBriefProvider.CodexCli
            ? await ExecuteCodexCliBriefAsync(task, 0, systemPrompt, userPrompt, ct, allowFullAuto: true, onOutput: onOutput)
            : await ExecuteAgyCliBriefAsync(task, 0, systemPrompt, userPrompt, ct, allowToolExecution: true, onOutput: onOutput);

        string engineLabel = task.Action.AiProvider == AiBriefProvider.CodexCli
            ? (string.IsNullOrWhiteSpace(task.Action.AiModel) ? "Codex CLI" : $"Codex CLI · {task.Action.AiModel.Trim()}")
            : (string.IsNullOrWhiteSpace(task.Action.AiModel) ? "AGY CLI" : $"AGY CLI · {task.Action.AiModel.Trim()}");

        if (rawOutcome.Status != RunStatus.Succeeded)
        {
            string errDetail = MafAgentRuntime.FormatExecutionDetail([], engineLabel, rawOutcome.Detail);
            return new ActionOutcome(RunStatus.Failed, rawOutcome.Reason, rawOutcome.Summary, errDetail,
                NotifyTitle: $"{task.Name} · 执行失败", NotifyBody: $"{rawOutcome.Reason}，点击查看详情。");
        }

        string body = ExtractBriefBody(rawOutcome.Detail);
        string detail = MafAgentRuntime.FormatExecutionDetail([], engineLabel, SanitizeText(body, 4000));
        return new ActionOutcome(RunStatus.Succeeded, "", "执行完成", detail,
            NotifyTitle: $"{task.Name} · 执行完成",
            NotifyBody: "执行完成，点击打开 DeskHub 查看详情。");
    }

    static string ExtractBriefBody(string detail)
    {
        int split = detail.IndexOf("\n\n", StringComparison.Ordinal);
        return split >= 0 ? detail[(split + 2)..].Trim() : detail.Trim();
    }

    internal static (string Primary, string Fallback) InferApiModeOrder(string? rawEndpoint, string? model)
    {
        string url = (rawEndpoint ?? "").Trim().TrimEnd('/');
        if (url.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            return ("responses", "chat_completions");
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return ("chat_completions", "responses");

        string m = (model ?? "").Trim();
        if (m.Contains("codex", StringComparison.OrdinalIgnoreCase))
            return ("responses", "chat_completions");

        return ("chat_completions", "responses");
    }

    static bool ShouldFallbackApiProtocol(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented } => true,
        InvalidDataException => true,
        _ => false
    };

    async Task<ActionOutcome> ExecuteHttpAiBriefAsync(
        ScheduledTask task,
        int sessionCount,
        string systemPrompt,
        string userPrompt,
        bool useTaskCustomConfig,
        CancellationToken ct)
    {
        AssistantSettings cfg;
        string[] modesToTry;
        if (useTaskCustomConfig)
        {
            string? key = secrets.GetSecret(task.Action.AiSecretRef);
            if (string.IsNullOrWhiteSpace(task.Action.AiEndpoint) || string.IsNullOrWhiteSpace(key) ||
                !AssistantSettings.SupportsTextTrial(task.Action.AiModel))
            {
                return new ActionOutcome(RunStatus.Failed, "自定义 API 未配置完整", "失败 · 配置不完整",
                    "请检查任务中的自定义接口地址、API Key 和模型名称。");
            }

            try
            {
                var (primary, fallback) = InferApiModeOrder(task.Action.AiEndpoint, task.Action.AiModel);
                modesToTry = [primary, fallback];
                cfg = new AssistantSettings
                {
                    Mode = "custom",
                    ChatApiMode = primary,
                    Endpoint = AssistantSettings.ParseEndpoint(task.Action.AiEndpoint, "接口地址", appendV1: true).AbsoluteUri.TrimEnd('/'),
                    Key = AssistantSettings.ValidSecret(key, "API Key"),
                    Model = task.Action.AiModel.Trim()
                };
            }
            catch (ArgumentException ex)
            {
                return new ActionOutcome(RunStatus.Failed, "自定义 API 参数无效", "失败 · 参数无效", SanitizeText(ex.Message));
            }
        }
        else
        {
            var loaded = loadAssistantSettings();
            if (loaded == null)
                return new ActionOutcome(RunStatus.Failed, "模型未配置", "失败 · 模型未配置",
                    "尚未配置 AI 助手。可直接将本任务切换为「自定义 API」「Codex CLI」或「AGY CLI」。");

            bool hasCustomChat = !string.IsNullOrWhiteSpace(loaded.Endpoint) &&
                !string.IsNullOrWhiteSpace(loaded.Key) &&
                AssistantSettings.SupportsTextTrial(loaded.Model);

            if (!hasCustomChat)
            {
                if (loaded.IsHubMode)
                    return new ActionOutcome(RunStatus.Failed, "站点模式未开放", "失败 · 站点模式暂不支持",
                        "CloudHub 站点模式暂未开放定时纯文本接口。无需切换 AI 助手，请在本任务中改用「自定义 API」「Codex CLI」或「AGY CLI」。");
                return new ActionOutcome(RunStatus.Failed, "模型未配置", "失败 · 模型配置不完整",
                    "请检查 AI 助手的自定义接口地址、API Key 和纯文本模型设置。");
            }

            // Use the saved custom LLM config directly without altering Assistant's active Hub mode.
            cfg = loaded with { Mode = "custom" };
            modesToTry = [cfg.UseResponsesApi ? "responses" : "chat_completions"];
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(50));

        Exception? lastErr = null;
        for (int i = 0; i < modesToTry.Length; i++)
        {
            string mode = modesToTry[i];
            try
            {
                var attemptCfg = cfg with { ChatApiMode = mode };
                var probe = new AssistantProbe(attemptCfg);
                string brief = (await probe.AskOnceAsync(systemPrompt, userPrompt, timeoutCts.Token)).Trim();
                string protoTag = mode == "responses" ? "Responses" : "Chat";
                string engineLabel = useTaskCustomConfig
                    ? $"自定义 API · {attemptCfg.Model} ({protoTag})"
                    : $"AI 助手 · {attemptCfg.Model}";
                return BuildBriefSuccessOutcome(task, sessionCount, brief, engineLabel);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ActionOutcome(RunStatus.Failed, "模型请求超时", "失败 · 请求超时", "模型响应超过 50 秒，已取消本次调用。");
            }
            catch (Exception ex) when (i + 1 < modesToTry.Length && ShouldFallbackApiProtocol(ex))
            {
                lastErr = ex;
                continue;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                break;
            }
        }

        return lastErr switch
        {
            NotSupportedException ex => new ActionOutcome(RunStatus.Failed, "模型不支持", "失败 · 能力未开放", SanitizeText(ex.Message)),
            HttpRequestException ex => BuildHttpErrorOutcome(ex),
            _ => new ActionOutcome(RunStatus.Failed, "调用失败", "失败 · 模型响应异常", "模型返回格式异常或连接中断，未记录原始请求内容。")
        };
    }

    static ActionOutcome BuildHttpErrorOutcome(HttpRequestException ex)
    {
        string reason = ex.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "401 鉴权失败",
            HttpStatusCode.Forbidden => "403 无权限",
            HttpStatusCode.NotFound => "404 接口或模型不存在",
            HttpStatusCode.TooManyRequests => "429 频率受限",
            { } code => $"HTTP {(int)code}",
            _ => "网络不可用"
        };
        return new ActionOutcome(RunStatus.Failed, reason, $"失败 · {reason}", $"调用模型接口失败（{reason}），请检查网络或任务 API 配置。");
    }

    internal static async Task<ActionOutcome> ExecuteCodexCliBriefAsync(
        ScheduledTask task,
        int sessionCount,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct,
        bool allowFullAuto = false,
        Action<string>? onOutput = null)
    {
        string? cliPath = ResolveCodexCliPath(task.Action.AiCliPath);
        if (cliPath == null)
            return new ActionOutcome(RunStatus.Failed, "未找到 Codex CLI", "失败 · 未找到 codex",
                "未检测到本机 Codex CLI，请在任务编辑中检查路径或确认已安装 codex。");

        string tempOut = Path.Combine(Path.GetTempPath(), $"deskhub-codex-{Guid.NewGuid():N}.txt");
        string combinedPrompt = $"{systemPrompt}\n\n{userPrompt}";
        string ext = Path.GetExtension(cliPath).ToLowerInvariant();
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (ext is ".cmd" or ".bat")
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(cliPath);
        }
        else
        {
            psi.FileName = cliPath;
        }

        psi.ArgumentList.Add("exec");
        if (allowFullAuto)
        {
            // Newer Codex CLI (e.g. 0.180+) removed --full-auto; bypass approvals & sandbox so
            // scheduled headless runs (git pull, multi-repo summaries, etc.) execute non-interactively.
            psi.ArgumentList.Add("--dangerously-bypass-approvals-and-sandbox");
        }
        else
        {
            psi.ArgumentList.Add("--sandbox");
            psi.ArgumentList.Add("read-only");
        }
        psi.ArgumentList.Add("--ephemeral");
        psi.ArgumentList.Add("--skip-git-repo-check");
        psi.ArgumentList.Add("--color");
        psi.ArgumentList.Add("never");
        if (!allowFullAuto)
        {
            psi.ArgumentList.Add("--no-subagents");
            psi.ArgumentList.Add("--no-read-memories");
        }
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(tempOut);
        if (!string.IsNullOrWhiteSpace(task.Action.AiModel))
        {
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(task.Action.AiModel.Trim());
        }
        psi.ArgumentList.Add("-");

        try
        {
            var timeout = allowFullAuto ? TimeSpan.FromSeconds(300) : TimeSpan.FromSeconds(90);
            var (ok, exitCode, timedOut, stdout, stderr) = await RunCliProcessAsync(psi, combinedPrompt, timeout, ct, onOutput);
            if (timedOut)
                return new ActionOutcome(RunStatus.Failed, "Codex CLI 超时", "失败 · Codex 超时", $"Codex CLI 运行超过 {(int)timeout.TotalSeconds} 秒已强制终止。");
            if (!ok)
                return new ActionOutcome(RunStatus.Failed, "启动 Codex CLI 失败", "失败 · 无法启动 Codex", stderr);

            string output = "";
            if (File.Exists(tempOut))
            {
                try { output = (await File.ReadAllTextAsync(tempOut, Encoding.UTF8, ct)).Trim(); } catch { }
            }
            if (string.IsNullOrWhiteSpace(output)) output = stdout.Trim();

            if (exitCode != 0 && string.IsNullOrWhiteSpace(output))
            {
                string errText = string.IsNullOrWhiteSpace(stderr)
                    ? $"Codex CLI 异常退出（退出码 {exitCode}）。"
                    : $"Codex CLI 异常退出（退出码 {exitCode}）：\n{stderr}";
                return new ActionOutcome(RunStatus.Failed, $"退出码 {exitCode}", $"失败 · Codex 退出码 {exitCode}", errText);
            }

            string engineLabel = string.IsNullOrWhiteSpace(task.Action.AiModel)
                ? "Codex CLI" : $"Codex CLI · {task.Action.AiModel.Trim()}";
            return BuildBriefSuccessOutcome(task, sessionCount, output, engineLabel);
        }
        finally
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
        }
    }

    internal static async Task<ActionOutcome> ExecuteAgyCliBriefAsync(
        ScheduledTask task,
        int sessionCount,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct,
        bool allowToolExecution = false,
        Action<string>? onOutput = null)
    {
        string? cliPath = ResolveAgyCliPath(task.Action.AiCliPath);
        if (cliPath == null)
            return new ActionOutcome(RunStatus.Failed, "未找到 AGY CLI", "失败 · 未找到 agy",
                "未检测到本机 Antigravity CLI（agy），请在任务编辑中检查路径或确认已安装 agy。");

        string combinedPrompt = $"{systemPrompt}\n\n{userPrompt}";
        string ext = Path.GetExtension(cliPath).ToLowerInvariant();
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
            psi.ArgumentList.Add(cliPath);
        }
        else
        {
            psi.FileName = cliPath;
        }

        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(combinedPrompt);
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("text");
        psi.ArgumentList.Add("--disable-slash-commands");
        if (!allowToolExecution)
        {
            psi.ArgumentList.Add("--mode");
            psi.ArgumentList.Add("plan");
            psi.ArgumentList.Add("--print-timeout");
            psi.ArgumentList.Add("90s");
        }
        else
        {
            psi.ArgumentList.Add("--print-timeout");
            psi.ArgumentList.Add("180s");
        }
        if (!string.IsNullOrWhiteSpace(task.Action.AiModel))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(task.Action.AiModel.Trim());
        }

        var timeout = allowToolExecution ? TimeSpan.FromSeconds(185) : TimeSpan.FromSeconds(95);
        var (ok, exitCode, timedOut, stdout, stderr) = await RunCliProcessAsync(psi, stdinText: null, timeout, ct, onOutput);
        if (timedOut)
            return new ActionOutcome(RunStatus.Failed, "AGY CLI 超时", "失败 · AGY 超时", $"AGY CLI 运行超过 {(int)timeout.TotalSeconds} 秒已强制终止。");
        if (!ok)
            return new ActionOutcome(RunStatus.Failed, "启动 AGY CLI 失败", "失败 · 无法启动 AGY", stderr);

        string output = stdout.Trim();
        if (exitCode != 0 && string.IsNullOrWhiteSpace(output))
        {
            string errText = string.IsNullOrWhiteSpace(stderr)
                ? $"AGY CLI 异常退出（退出码 {exitCode}）。"
                : $"AGY CLI 异常退出（退出码 {exitCode}）：\n{stderr}";
            return new ActionOutcome(RunStatus.Failed, $"退出码 {exitCode}", $"失败 · AGY 退出码 {exitCode}", errText);
        }

        string engineLabel = string.IsNullOrWhiteSpace(task.Action.AiModel)
            ? "AGY CLI" : $"AGY CLI · {task.Action.AiModel.Trim()}";
        return BuildBriefSuccessOutcome(task, sessionCount, output, engineLabel);
    }

    static async Task<(bool Started, int ExitCode, bool TimedOut, string Stdout, string Stderr)> RunCliProcessAsync(
        ProcessStartInfo psi,
        string? stdinText,
        TimeSpan timeout,
        CancellationToken ct,
        Action<string>? onOutput = null)
    {
        Process? proc = null;
        try
        {
            onOutput?.Invoke(FormatCommandBanner(psi));
            proc = Process.Start(psi);
            if (proc == null) return (false, -1, false, "", "系统未能创建 CLI 进程。");

            if (stdinText != null)
            {
                await proc.StandardInput.WriteAsync(stdinText);
                await proc.StandardInput.FlushAsync();
                proc.StandardInput.Close();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            // Always drain both stdout and stderr completely to EOF so child processes never deadlock on a full Windows pipe buffer.
            var stdoutTask = StreamAndDrainAsync(proc.StandardOutput, 8192, keepTail: false, onOutput, timeoutCts.Token);
            var stderrTask = StreamAndDrainAsync(proc.StandardError, 2048, keepTail: true, onOutput, timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryKillProcessTree(proc);
                throw;
            }
            catch (OperationCanceledException)
            {
                onOutput?.Invoke($"\n[超时] 进程运行超过 {(int)timeout.TotalSeconds} 秒，已强制终止。\n");
                TryKillProcessTree(proc);
                return (true, -1, true, "", "");
            }

            string stdout = "";
            string stderr = "";
            try { stdout = await stdoutTask; } catch { }
            try { stderr = SanitizeText(await stderrTask, 1200); } catch { }
            onOutput?.Invoke($"\n[结束] 进程已退出（退出码 {proc.ExitCode}）\n");
            return (true, proc.ExitCode, false, stdout, stderr);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (false, -1, false, "", SanitizeText(ex.Message));
        }
        finally
        {
            proc?.Dispose();
        }
    }

    static ActionOutcome BuildBriefSuccessOutcome(ScheduledTask task, int sessionCount, string brief, string engineLabel)
    {
        if (string.IsNullOrWhiteSpace(brief))
            return new ActionOutcome(RunStatus.Failed, "模型返回为空", "失败 · 简报为空", $"引擎（{engineLabel}）未返回有效简报文本。");

        string safeBrief = SanitizeText(brief, maxLen: 2000);
        string scopeNote = task.Action.IncludeTitles
            ? $"引擎：{engineLabel} · 数据范围：{sessionCount} 个当日更新会话（来源、时间、状态、标题；未发送正文/剪贴板）"
            : $"引擎：{engineLabel} · 数据范围：{sessionCount} 个当日更新会话（仅来源、时间、状态；未发送标题/正文/剪贴板）";

        // Lock-screen safe notification: hide brief body in toast banner.
        return new ActionOutcome(
            RunStatus.Succeeded,
            "",
            $"已生成简报（{sessionCount} 条）",
            $"{scopeNote}\n\n{safeBrief}",
            NotifyTitle: $"{task.Name} · 简报已生成",
            NotifyBody: $"共汇总 {sessionCount} 个今日会话，点击打开 DeskHub 查看详情。");
    }

    internal static Session[] CollectTodaySessions(Session[] rows, DateTime localDate, TimeZoneInfo tz)
    {
        if (rows is not { Length: > 0 }) return [];
        return rows
            .Where(s => s.Time > 0 && TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(s.Time), tz).Date == localDate.Date)
            .OrderByDescending(s => s.Time)
            .Take(30)
            .ToArray();
    }

    internal static string BuildSessionBriefPrompt(Session[] sessions, bool includeTitles, string customPrompt, TimeZoneInfo tz)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"以下是今日更新的 {sessions.Length} 个 AI 会话快照（仅包含可见状态元数据）：");
        foreach (var s in sessions)
        {
            string clock = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(s.Time), tz).ToString("HH:mm");
            if (includeTitles && !string.IsNullOrWhiteSpace(s.Title))
            {
                string title = SanitizeText(s.Title, maxLen: 80);
                sb.AppendLine($"- [{clock}] {s.Label} | 状态：{s.State} | 标题：{title}");
            }
            else
            {
                sb.AppendLine($"- [{clock}] {s.Label} | 状态：{s.State}");
            }
        }
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            sb.AppendLine();
            sb.Append("补充关注点：").AppendLine(SanitizeText(customPrompt, maxLen: 200));
        }
        return sb.ToString();
    }

    static string FormatCommandBanner(ProcessStartInfo psi)
    {
        var parts = new List<string>(psi.ArgumentList.Count + 1) { psi.FileName };
        for (int i = 0; i < psi.ArgumentList.Count; i++)
        {
            string a = psi.ArgumentList[i];
            if (a.Length > 140) a = a[..137] + "...";
            if (a.Contains(' ') || a.Contains('\t')) a = $"\"{a}\"";
            parts.Add(a);
        }
        return "$ " + RedactSecrets(string.Join(" ", parts)) + "\n";
    }

    static async Task<string> StreamAndDrainAsync(
        StreamReader reader,
        int maxChars,
        bool keepTail,
        Action<string>? onChunk,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[512];
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct);
            if (n <= 0) break;
            if (onChunk != null)
            {
                try { onChunk(new string(buf, 0, n)); } catch { }
            }
            if (keepTail)
            {
                sb.Append(buf, 0, n);
                if (sb.Length > maxChars * 2)
                    sb.Remove(0, sb.Length - maxChars);
            }
            else if (sb.Length < maxChars)
            {
                sb.Append(buf, 0, Math.Min(n, maxChars - sb.Length));
            }
        }
        if (keepTail && sb.Length > maxChars)
            sb.Remove(0, sb.Length - maxChars);
        return sb.ToString().Trim();
    }

    static void TryKillProcessTree(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
        catch { }
    }

    internal static string RedactSecrets(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string text = Regex.Replace(input, @"(?i)(Bearer\s+)[A-Za-z0-9._\-]+", "$1[REDACTED]");
        text = Regex.Replace(text, @"(?i)(sk-|pk-|token=|api[_-]?key=|apikey=|password=|secret=)[A-Za-z0-9._\-:/]+", "$1[REDACTED]");
        return text;
    }

    internal static string CleanConsoleChunk(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        // Strip ANSI escape codes (CSI / OSC) and normalize CR/LF for readable console display.
        string clean = Regex.Replace(raw, @"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", "");
        clean = clean.Replace("\r\n", "\n").Replace('\r', '\n');
        return RedactSecrets(clean);
    }

    internal static string SanitizeText(string? input, int maxLen = 600)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string text = RedactSecrets(input.Trim());
        if (text.Length > maxLen) text = text[..maxLen] + "…";
        return text;
    }
}
