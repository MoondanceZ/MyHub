using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeskHub.Sessions;

internal sealed record LaunchWorkspaceOption(string Id, string Name, string Path, string Branch);
internal sealed record LaunchModelOption(string Id, string Label, bool IsDefault, string[] Efforts, string DefaultEffort);
internal sealed record LaunchAgentOption(string Id, string Name, bool IsDefault, LaunchModelOption[] Models);
internal sealed record SessionLaunchCatalog(
    bool OrcaAvailable,
    bool CodexAvailable,
    bool AntigravityAvailable,
    LaunchWorkspaceOption[] Workspaces,
    LaunchAgentOption[] OrcaAgents,
    LaunchModelOption[] CodexModels,
    LaunchModelOption[] AntigravityModels);

internal sealed record SessionLaunchRequest(
    string Mode,        // orca | codex | antigravity
    string Agent,       // codex | antigravity | ... (for orca mode)
    string WorkspacePath,
    string WorkspaceId,
    string Model,
    string Effort,
    string Prompt);

internal static class SessionLauncher
{
    static readonly object CacheGate = new();
    static SessionLaunchCatalog? cachedCatalog;
    static long cachedCatalogTick;

    static readonly LaunchModelOption[] FallbackCodexModels =
    [
        new("gpt-6.3-astra", "GPT-6.3-Astra", true, ["low", "medium", "high", "xhigh"], "medium"),
        new("gpt-6.2-sol", "GPT-6.2-Sol", false, ["low", "medium", "high"], "medium")
    ];

    static readonly LaunchModelOption[] FallbackAgyModels =
    [
        new("gemini-4-neon", "Gemini Neon", true, ["low", "medium", "high", "xhigh"], "high"),
        new("gemini-4-carbon", "Gemini Carbon", false, ["low", "medium", "high"], "medium"),
        new("claude-opus-5-5", "Claude Opus 5.5", false, ["low", "medium", "high"], "high"),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", false, ["low", "medium", "high"], "medium")
    ];

    internal static string FormatModelDisplay(string? rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel)) return "";
        string s = rawModel.Trim();
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < s.Length) s = s[(slash + 1)..];
        string lower = s.ToLowerInvariant();
        if (lower.StartsWith("gemini-4-neon", StringComparison.Ordinal))
            return FormatWithEffort("Gemini Neon", lower["gemini-4-neon".Length..]);
        if (lower.StartsWith("gemini-4-carbon", StringComparison.Ordinal))
            return FormatWithEffort("Gemini Carbon", lower["gemini-4-carbon".Length..]);
        if (lower.StartsWith("gemini-helium", StringComparison.Ordinal))
            return FormatWithEffort("Gemini Helium", lower["gemini-helium".Length..]);
        if (lower.StartsWith("gemini-4-hydrogen", StringComparison.Ordinal))
            return FormatWithEffort("Gemini Hydrogen", lower["gemini-4-hydrogen".Length..]);
        if (lower.StartsWith("claude-opus-5-5", StringComparison.Ordinal))
            return FormatWithEffort("Claude Opus 5.5", lower["claude-opus-5-5".Length..]);
        if (lower.StartsWith("claude-sonnet-5-5", StringComparison.Ordinal))
            return FormatWithEffort("Claude Sonnet 5.5", lower["claude-sonnet-5-5".Length..]);
        if (lower.StartsWith("gpt-", StringComparison.Ordinal))
        {
            var segs = s.Split('-');
            segs[0] = "GPT";
            for (int i = 1; i < segs.Length; i++)
            {
                if (segs[i].Length > 0 && char.IsLetter(segs[i][0]))
                    segs[i] = char.ToUpperInvariant(segs[i][0]) + segs[i][1..];
            }
            return string.Join('-', segs);
        }
        return s.Length > 28 ? s[..28] : s;

        static string FormatWithEffort(string baseName, string suffix)
        {
            string ef = suffix.TrimStart('-', '_', ' ').ToLowerInvariant() switch
            {
                "low" => "Low",
                "medium" => "Medium",
                "high" => "High",
                "xhigh" => "Extra",
                "max" => "Max",
                _ => ""
            };
            return ef.Length > 0 ? $"{baseName} · {ef}" : baseName;
        }
    }

    internal static async Task<SessionLaunchCatalog> GetCatalogAsync(Session[] currentRows, bool forceRefresh = false, CancellationToken ct = default)
    {
        long now = Environment.TickCount64;
        lock (CacheGate)
        {
            if (!forceRefresh && cachedCatalog != null && now - cachedCatalogTick < 30_000)
                return cachedCatalog;
        }

        string? orcaCli = SessionActivityReader.ResolveOrcaCliPath();
        string? codexCli = SessionActivityReader.ResolveCodexCliPath();
        string? agyCli = SessionActivityReader.ResolveAgyCliPath();

        Task<LaunchWorkspaceOption[]> wtTask = orcaCli != null
            ? ReadOrcaWorktreesAsync(orcaCli, ct)
            : Task.FromResult(Array.Empty<LaunchWorkspaceOption>());
        Task<LaunchAgentOption[]> orcaAgentsTask = orcaCli != null
            ? ReadOrcaAgentsAndModelsAsync(orcaCli, ct)
            : Task.FromResult(Array.Empty<LaunchAgentOption>());
        Task<LaunchModelOption[]> agyModelsTask = agyCli != null
            ? ReadAgyModelsAsync(agyCli, ct)
            : Task.FromResult(Array.Empty<LaunchModelOption>());

        await Task.WhenAll(wtTask, orcaAgentsTask, agyModelsTask);

        var workspaces = MergeWorkspaces(await wtTask, currentRows);
        var orcaAgents = await orcaAgentsTask;
        var agyModels = await agyModelsTask;

        LaunchModelOption[] codexModels = orcaAgents
            .FirstOrDefault(a => string.Equals(a.Id, "codex", StringComparison.OrdinalIgnoreCase))?.Models is { Length: > 0 } om
            ? om
            : FallbackCodexModels;

        if (agyModels.Length == 0)
        {
            agyModels = orcaAgents
                .FirstOrDefault(a => string.Equals(a.Id, "antigravity", StringComparison.OrdinalIgnoreCase))?.Models is { Length: > 0 } am
                ? am
                : FallbackAgyModels;
        }

        var catalog = new SessionLaunchCatalog(
            OrcaAvailable: orcaCli != null,
            CodexAvailable: codexCli != null,
            AntigravityAvailable: agyCli != null,
            Workspaces: workspaces,
            OrcaAgents: orcaAgents,
            CodexModels: codexModels,
            AntigravityModels: agyModels);

        lock (CacheGate)
        {
            cachedCatalog = catalog;
            cachedCatalogTick = Environment.TickCount64;
        }
        return catalog;
    }

    static LaunchWorkspaceOption[] MergeWorkspaces(LaunchWorkspaceOption[] orcaWorktrees, Session[] rows)
    {
        var list = new List<LaunchWorkspaceOption>(orcaWorktrees);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in list)
        {
            if (!string.IsNullOrWhiteSpace(w.Path))
            {
                try { seen.Add(Path.GetFullPath(w.Path)); } catch { seen.Add(w.Path); }
            }
        }
        // Add current D:\Workspace folders or active cwd if Orca returned empty
        if (list.Count == 0)
        {
            string wsRoot = @"D:\Workspace";
            if (Directory.Exists(wsRoot))
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(wsRoot).Take(8))
                    {
                        string full = Path.GetFullPath(dir);
                        if (seen.Add(full))
                            list.Add(new("path:" + full, Path.GetFileName(full), full, "local"));
                    }
                }
                catch { }
            }
        }
        return list.ToArray();
    }

    static async Task<LaunchWorkspaceOption[]> ReadOrcaWorktreesAsync(string orcaCli, CancellationToken ct)
    {
        var (ok, stdout) = await RunCliJsonAsync(orcaCli, ["worktree", "list", "--json"], 10, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return [];
        var result = new List<LaunchWorkspaceOption>();
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (!doc.RootElement.TryGetProperty("result", out var res) ||
                !res.TryGetProperty("worktrees", out var wts) ||
                wts.ValueKind != JsonValueKind.Array)
                return [];
            foreach (var wt in wts.EnumerateArray())
            {
                if (wt.TryGetProperty("isArchived", out var arch) && arch.ValueKind == JsonValueKind.True) continue;
                string id = Str(wt, "id");
                string path = Str(wt, "path");
                string name = Str(wt, "displayName");
                string branch = Str(wt, "branch");
                if (branch.StartsWith("refs/heads/", StringComparison.Ordinal)) branch = branch["refs/heads/".Length..];
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (string.IsNullOrWhiteSpace(name) || name is "main" or "master")
                {
                    string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    if (!string.IsNullOrWhiteSpace(folder)) name = folder;
                }
                result.Add(new(id, name, path, string.IsNullOrWhiteSpace(branch) ? "local" : branch));
            }
        }
        catch { }
        return result.ToArray();
    }

    static async Task<LaunchAgentOption[]> ReadOrcaAgentsAndModelsAsync(string orcaCli, CancellationToken ct)
    {
        var instTask = RunCliJsonAsync(orcaCli, ["agent", "installed", "--json"], 10, ct);
        var modTask = RunCliJsonAsync(orcaCli, ["agent", "models", "--json"], 12, ct);
        await Task.WhenAll(instTask, modTask);

        var agentsMeta = new Dictionary<string, (string Name, bool IsDefault)>(StringComparer.OrdinalIgnoreCase);
        var (okInst, outInst) = await instTask;
        if (okInst && !string.IsNullOrWhiteSpace(outInst))
        {
            try
            {
                using var doc = JsonDocument.Parse(outInst);
                if (doc.RootElement.TryGetProperty("result", out var res) &&
                    res.TryGetProperty("agents", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in arr.EnumerateArray())
                    {
                        string id = Str(a, "id");
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        string name = Str(a, "name");
                        bool def = a.TryGetProperty("default", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                        agentsMeta[id] = (string.IsNullOrWhiteSpace(name) ? id : name, def);
                    }
                }
            }
            catch { }
        }

        var result = new List<LaunchAgentOption>();
        var (okMod, outMod) = await modTask;
        if (okMod && !string.IsNullOrWhiteSpace(outMod))
        {
            try
            {
                using var doc = JsonDocument.Parse(outMod);
                if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in arr.EnumerateArray())
                    {
                        string agentId = Str(entry, "agent");
                        if (string.IsNullOrWhiteSpace(agentId)) continue;
                        var models = new List<LaunchModelOption>();
                        if (entry.TryGetProperty("models", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var m in mArr.EnumerateArray())
                            {
                                string mid = Str(m, "id");
                                if (string.IsNullOrWhiteSpace(mid)) continue;
                                string label = Str(m, "label");
                                if (string.IsNullOrWhiteSpace(label)) label = FormatModelDisplay(mid);
                                bool isDef = m.TryGetProperty("isDefault", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                                string defEff = Str(m, "defaultEffort");
                                var efforts = new List<string>();
                                if (m.TryGetProperty("efforts", out var eArr) && eArr.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var e in eArr.EnumerateArray())
                                    {
                                        string val = Str(e, "value");
                                        if (!string.IsNullOrWhiteSpace(val)) efforts.Add(val);
                                    }
                                }
                                if (string.IsNullOrWhiteSpace(defEff) && efforts.Count > 0)
                                    defEff = efforts.Contains("high") ? "high" : efforts[0];
                                models.Add(new(mid, label, isDef, efforts.ToArray(), defEff));
                            }
                        }
                        if (models.Count == 0) continue;
                        (string Name, bool IsDefault) meta = agentsMeta.TryGetValue(agentId, out var mInfo) ? mInfo : (agentId, false);
                        result.Add(new(agentId, meta.Name, meta.IsDefault, models.ToArray()));
                    }
                }
            }
            catch { }
        }

        // Order preferred agents first: antigravity, codex, then others
        return result
            .OrderBy(a => a.Id.Equals("antigravity", StringComparison.OrdinalIgnoreCase) ? 0
                : a.Id.Equals("codex", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ToArray();
    }

    static async Task<LaunchModelOption[]> ReadAgyModelsAsync(string agyCli, CancellationToken ct)
    {
        var (ok, stdout) = await RunCliJsonAsync(agyCli, ["models"], 10, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return [];

        var groups = new Dictionary<string, (string BaseId, string Label, List<string> Efforts)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var rawLine in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            var parts = rawLine.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2) continue;
            string id = parts[0];
            string label = parts[1];
            string baseId = id;
            string effort = "";
            foreach (var ef in new[] { "xhigh", "medium", "high", "low", "max" })
            {
                if (id.EndsWith("-" + ef, StringComparison.OrdinalIgnoreCase))
                {
                    baseId = id[..^(ef.Length + 1)];
                    effort = ef;
                    break;
                }
            }
            string cleanLabel = label;
            int lp = label.LastIndexOf('(');
            if (lp > 0 && label.EndsWith(')') && effort.Length > 0)
                cleanLabel = label[..lp].Trim();

            if (!groups.TryGetValue(baseId, out var g))
            {
                g = (baseId, cleanLabel, []);
                groups[baseId] = g;
                order.Add(baseId);
            }
            if (effort.Length > 0 && !g.Efforts.Contains(effort, StringComparer.OrdinalIgnoreCase))
                g.Efforts.Add(effort);
        }

        static int EffortRank(string e) => e.ToLowerInvariant() switch
        {
            "low" => 0, "medium" => 1, "high" => 2, "xhigh" => 3, "max" => 4, _ => 5
        };

        var list = new List<LaunchModelOption>();
        for (int i = 0; i < order.Count; i++)
        {
            var g = groups[order[i]];
            var effs = g.Efforts.OrderBy(EffortRank).ToArray();
            string defEff = effs.Contains("high") ? "high" : effs.Length > 0 ? effs[0] : "";
            list.Add(new(g.BaseId, g.Label, i == 0, effs, defEff));
        }
        return list.ToArray();
    }

    internal static async Task<(bool Ok, string Message, string SessionKey)> LaunchAsync(SessionLaunchRequest req, CancellationToken ct = default)
    {
        string mode = (req.Mode ?? "orca").Trim().ToLowerInvariant();
        string wsPath = (req.WorkspacePath ?? "").Trim();
        string model = (req.Model ?? "").Trim();
        string effort = (req.Effort ?? "").Trim();
        string prompt = (req.Prompt ?? "").Trim();

        if (mode == "orca")
            return await LaunchOrcaAsync(req.Agent, wsPath, req.WorkspaceId, model, effort, prompt, ct);
        if (mode == "codex")
            return await LaunchStandaloneCodexAsync(wsPath, model, effort, prompt, ct);
        if (mode == "antigravity")
            return await LaunchStandaloneAntigravityAsync(wsPath, model, effort, prompt, ct);
        return (false, $"不支持的启动模式：{mode}", "");
    }

    static async Task<(bool Ok, string Message, string SessionKey)> LaunchOrcaAsync(
        string agent, string wsPath, string wsId, string model, string effort, string prompt, CancellationToken ct)
    {
        string? orcaCli = SessionActivityReader.ResolveOrcaCliPath();
        if (orcaCli == null) return (false, "本机未找到 orca CLI，请确认 Orca 已安装", "");

        string cleanAgent = string.IsNullOrWhiteSpace(agent) ? "antigravity" : agent.Trim();
        var args = new List<string> { "agent", "launch", "--agent", cleanAgent, "--surface", "chat" };
        if (!string.IsNullOrWhiteSpace(wsId) && !wsId.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--worktree");
            args.Add("id:" + wsId);
        }
        else if (!string.IsNullOrWhiteSpace(wsPath) && Directory.Exists(wsPath))
        {
            args.Add("--worktree");
            args.Add("path:" + wsPath);
        }
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
            if (!string.IsNullOrWhiteSpace(effort))
            {
                args.Add("--effort");
                args.Add(effort);
            }
        }
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            args.Add("--prompt");
            args.Add(prompt.Length > 2000 ? prompt[..2000] : prompt);
        }
        args.Add("--json");

        var (ok, stdout, errText) = await RunCliFullAsync(orcaCli, args, 25, wsPath, ct);
        if (!ok)
            return (false, string.IsNullOrWhiteSpace(errText) ? "启动 Orca 会话失败" : errText, "");

        string sessionKey = "";
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.TryGetProperty("result", out var res))
            {
                string sid = Str(res, "orcaSessionId");
                if (string.IsNullOrEmpty(sid) && res.TryGetProperty("session", out var sEl))
                    sid = Str(sEl, "orcaSessionId");
                if (string.IsNullOrEmpty(sid) && res.TryGetProperty("outcome", out var oEl))
                    sid = Str(oEl, "orcaSessionId");
                if (!string.IsNullOrEmpty(sid))
                    sessionKey = "orca/" + sid;
            }
        }
        catch { }

        return (true, $"已启动 Orca ({cleanAgent}) 会话", sessionKey);
    }

    static Task<(bool Ok, string Message, string SessionKey)> LaunchStandaloneCodexAsync(
        string wsPath, string model, string effort, string prompt, CancellationToken ct)
    {
        string? codexCli = SessionActivityReader.ResolveCodexCliPath();
        if (codexCli == null) return Task.FromResult((false, "本机未找到 codex CLI", ""));

        string workDir = !string.IsNullOrWhiteSpace(wsPath) && Directory.Exists(wsPath)
            ? wsPath
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string finalPrompt = string.IsNullOrWhiteSpace(prompt)
            ? "请先简要了解当前目录结构并确认你已准备就绪。"
            : (prompt.Length > 2000 ? prompt[..2000] : prompt);

        var args = new List<string> { "exec", "-C", workDir };
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("-m");
            args.Add(model);
        }
        if (!string.IsNullOrWhiteSpace(effort))
        {
            args.Add("-c");
            args.Add($"model_reasoning_effort={effort}");
        }
        args.Add(finalPrompt);

        return StartBackgroundCliAsync(codexCli, args, workDir, "已启动独立 Codex 会话，几秒后将同步至看板");
    }

    static Task<(bool Ok, string Message, string SessionKey)> LaunchStandaloneAntigravityAsync(
        string wsPath, string model, string effort, string prompt, CancellationToken ct)
    {
        string? agyCli = SessionActivityReader.ResolveAgyCliPath();
        if (agyCli == null) return Task.FromResult((false, "本机未找到 agy CLI", ""));

        string workDir = !string.IsNullOrWhiteSpace(wsPath) && Directory.Exists(wsPath)
            ? wsPath
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string finalPrompt = string.IsNullOrWhiteSpace(prompt)
            ? "请先简要了解当前工作区目录并确认你已准备就绪。"
            : (prompt.Length > 2000 ? prompt[..2000] : prompt);

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(model))
        {
            string fullModel = !string.IsNullOrWhiteSpace(effort) && !model.EndsWith("-" + effort, StringComparison.OrdinalIgnoreCase)
                ? $"{model}-{effort}"
                : model;
            args.Add("--model");
            args.Add(fullModel);
            if (!string.IsNullOrWhiteSpace(effort))
            {
                args.Add("--effort");
                args.Add(effort);
            }
        }
        if (Directory.Exists(workDir))
        {
            args.Add("--add-dir");
            args.Add(workDir);
        }
        args.Add("-p");
        args.Add(finalPrompt);

        return StartBackgroundCliAsync(agyCli, args, workDir, "已启动独立 Antigravity 会话，几秒后将同步至看板");
    }

    static Task<(bool Ok, string Message, string SessionKey)> StartBackgroundCliAsync(
        string cliPath, List<string> args, string workDir, string successMsg)
    {
        try
        {
            string ext = Path.GetExtension(cliPath).ToLowerInvariant();
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Directory.Exists(workDir) ? workDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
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
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc == null) return Task.FromResult((false, "无法启动 CLI 进程", ""));
            return Task.FromResult((true, successMsg, ""));
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"启动失败: {ex.Message}", ""));
        }
    }

    static async Task<(bool Ok, string Stdout)> RunCliJsonAsync(string cliPath, IEnumerable<string> args, int timeoutSec, CancellationToken ct)
    {
        var (ok, stdout, _) = await RunCliFullAsync(cliPath, args, timeoutSec, "", ct);
        return (ok, stdout);
    }

    static async Task<(bool Ok, string Stdout, string Error)> RunCliFullAsync(
        string cliPath, IEnumerable<string> args, int timeoutSec, string workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
            psi.WorkingDirectory = workDir;
        string ext = Path.GetExtension(cliPath).ToLowerInvariant();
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
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "", "无法启动命令行进程");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return (false, "", "启动超时，请确认目标工具已运行");
            }
            string stdout = (await outTask).Trim();
            string stderr = (await errTask).Trim();
            if (proc.ExitCode == 0) return (true, stdout, "");
            string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            if (err.Length > 180) err = err[..180];
            return (false, stdout, err);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    static string Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "").Trim()
            : "";
}
