using System.Collections.Concurrent;
using System.Text.Json;

namespace DeskHub.Sessions;

internal sealed record SessionCompletionItem(
    string Kind,        // command | skill | bot | file
    string Section,     // 命令 | 技能 | Bots | 文件
    string Label,
    string Description,
    string InsertText,
    string Badge = "");

internal sealed record SessionCompletionResult(
    string Key,
    string Mode,
    string Query,
    string Workspace,
    SessionCompletionItem[] Items);

internal static class SessionCompletion
{
    sealed record CachedSkill(string Name, string Description, string SourceBadge);
    sealed record CachedBot(string Id, string Name, string Agent, string Description);
    sealed record CachedWorkspaceFiles(long LoadedTick, string[] RelativePaths, string[] FileNames, long[] ModifiedTicks);

    static readonly object CacheLock = new();
    static long skillsLoadedTick;
    static string skillsCacheKey = "";
    static CachedSkill[] cachedGlobalSkills = [];
    static long botsLoadedTick;
    static string botsCacheKey = "";
    static CachedBot[] cachedBots = [];
    static readonly ConcurrentDictionary<string, CachedWorkspaceFiles> WorkspaceFileCache = new(StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj", "build", "out", "dist", "target",
        ".dart_tool", ".gradle", ".idea", ".vs", ".vscode", "__pycache__", ".venv", "venv",
        ".next", ".nuxt", "Pods", ".pub-cache", "packages", "coverage", ".cache", ".tmp"
    };

    static readonly HashSet<string> HighlightRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", "AGENTS.md", "CLAUDE.md", "README.md", "pubspec.yaml", "package.json",
        "Cargo.toml", "go.mod", "pyproject.toml", "docker-compose.yml", "Dockerfile"
    };

    internal static SessionCompletionResult Query(Session session, SessionSources sources, string mode, string query, int limit = 28)
    {
        string normMode = (mode ?? "slash").Trim().ToLowerInvariant();
        if (normMode is not ("slash" or "mention" or "skill")) normMode = "slash";
        string q = (query ?? "").Trim();
        string workspace = sources.ResolveWorkspacePath(session) ?? "";

        List<SessionCompletionItem> items = normMode switch
        {
            "mention" => QueryMentions(session, sources, workspace, q, limit),
            "skill" => QuerySkillsOnly(session, sources, workspace, q, limit),
            _ => QuerySlash(session, sources, workspace, q, limit)
        };

        return new SessionCompletionResult(session.Key, normMode, q, workspace, [.. items]);
    }

    static List<SessionCompletionItem> QuerySlash(Session session, SessionSources sources, string workspace, string query, int limit)
    {
        var result = new List<SessionCompletionItem>(limit);
        bool preferDollarForSkill = string.Equals(session.Source, "Codex", StringComparison.OrdinalIgnoreCase);

        // 1. Provider-aware slash commands
        var commands = GetSlashCommandsForSession(session);
        var scoredCmds = new List<(int Score, SessionCompletionItem Item)>();
        foreach (var (name, desc, badge) in commands)
        {
            string label = "/" + name;
            int score = ScoreMatch(query, name, label, desc);
            if (score <= 0) continue;
            scoredCmds.Add((score, new SessionCompletionItem("command", "命令", label, desc, label + " ", badge)));
        }
        scoredCmds.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : string.Compare(a.Item.Label, b.Item.Label, StringComparison.OrdinalIgnoreCase));
        int cmdCap = string.IsNullOrEmpty(query) ? Math.Min(14, limit) : Math.Min(16, limit);
        foreach (var (_, item) in scoredCmds.Take(cmdCap))
            result.Add(item);

        // 2. Installed + workspace skills
        int remain = limit - result.Count;
        if (remain > 0)
        {
            var skills = LoadSkills(sources, workspace);
            var scoredSkills = new List<(int Score, SessionCompletionItem Item)>();
            string prefix = preferDollarForSkill ? "$" : "/";
            foreach (var sk in skills)
            {
                string label = prefix + sk.Name;
                int score = ScoreMatch(query, sk.Name, label, sk.Description);
                if (score <= 0) continue;
                scoredSkills.Add((score, new SessionCompletionItem("skill", "技能", label, sk.Description, label + " ", sk.SourceBadge)));
            }
            scoredSkills.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : string.Compare(a.Item.Label, b.Item.Label, StringComparison.OrdinalIgnoreCase));
            foreach (var (_, item) in scoredSkills.Take(remain))
                result.Add(item);
        }

        return result;
    }

    static List<SessionCompletionItem> QuerySkillsOnly(Session session, SessionSources sources, string workspace, string query, int limit)
    {
        var skills = LoadSkills(sources, workspace);
        var scored = new List<(int Score, SessionCompletionItem Item)>();
        foreach (var sk in skills)
        {
            string label = "$" + sk.Name;
            int score = ScoreMatch(query, sk.Name, label, sk.Description);
            if (score <= 0) continue;
            scored.Add((score, new SessionCompletionItem("skill", "技能", label, sk.Description, label + " ", sk.SourceBadge)));
        }
        scored.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : string.Compare(a.Item.Label, b.Item.Label, StringComparison.OrdinalIgnoreCase));
        return scored.Take(limit).Select(x => x.Item).ToList();
    }

    static List<SessionCompletionItem> QueryMentions(Session session, SessionSources sources, string workspace, string query, int limit)
    {
        var result = new List<SessionCompletionItem>(limit);

        // 1. Orca Bots (~/.orca/bots) when in an Orca session
        if (string.Equals(session.Source, "Orca", StringComparison.OrdinalIgnoreCase))
        {
            var bots = LoadOrcaBots(sources);
            var scoredBots = new List<(int Score, SessionCompletionItem Item)>();
            foreach (var b in bots)
            {
                int score = ScoreMatch(query, b.Name, "@" + b.Name, b.Description + " " + b.Agent);
                if (score <= 0) continue;
                scoredBots.Add((score, new SessionCompletionItem("bot", "Bots", b.Name, b.Description, $"@{b.Name} ", "聊天")));
            }
            scoredBots.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : string.Compare(a.Item.Label, b.Item.Label, StringComparison.OrdinalIgnoreCase));
            foreach (var (_, item) in scoredBots.Take(Math.Min(8, limit)))
                result.Add(item);
        }

        // 2. Workspace files
        int remain = limit - result.Count;
        if (remain > 0 && !string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace))
        {
            var index = LoadWorkspaceFiles(workspace);
            var scoredFiles = new List<(int Score, long Mtime, SessionCompletionItem Item)>();
            for (int i = 0; i < index.RelativePaths.Length; i++)
            {
                string rel = index.RelativePaths[i];
                string fileName = index.FileNames[i];
                long mtime = index.ModifiedTicks[i];
                int score;
                if (string.IsNullOrEmpty(query))
                {
                    bool isRoot = !rel.Contains('/');
                    score = isRoot
                        ? (HighlightRootFiles.Contains(fileName) ? 500 : 350)
                        : 150;
                }
                else
                {
                    score = ScorePathMatch(query, fileName, rel);
                    if (score <= 0) continue;
                }
                string parentDir = "";
                int slash = rel.LastIndexOf('/');
                if (slash > 0) parentDir = rel[..slash];
                scoredFiles.Add((score, mtime, new SessionCompletionItem("file", "文件", fileName, parentDir, $"@{rel} ", Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant())));
            }
            scoredFiles.Sort((a, b) =>
            {
                if (b.Score != a.Score) return b.Score.CompareTo(a.Score);
                if (string.IsNullOrEmpty(query) && a.Score == 500)
                    return string.Compare(a.Item.Label, b.Item.Label, StringComparison.OrdinalIgnoreCase);
                if (b.Mtime != a.Mtime) return b.Mtime.CompareTo(a.Mtime);
                return string.Compare(a.Item.InsertText, b.Item.InsertText, StringComparison.OrdinalIgnoreCase);
            });
            foreach (var (_, _, item) in scoredFiles.Take(remain))
                result.Add(item);
        }

        return result;
    }

    static (string Name, string Desc, string Badge)[] GetSlashCommandsForSession(Session session)
    {
        string providerLower = (session.Provider ?? "").Trim().ToLowerInvariant();
        if (string.Equals(session.Source, "Orca", StringComparison.OrdinalIgnoreCase))
        {
            var common = new List<(string, string, string)>
            {
                ("compact", "压缩整理当前对话上下文，释放窗口空间", "Orca"),
                ("plan", "先制定分步实施计划，确认后再修改代码", "Orca"),
                ("grill-me", "交互式追问设计细节，收敛方案决策", "Orca"),
                ("goal", "设定长时自主目标，持续推进直至完成", "Orca"),
                ("boost", "深度思考、多视角规划与严格验证", "Orca"),
                ("browser", "启用浏览器搜索、查看页面或交互操作", "Orca"),
                ("teamwork", "多代理并行拆分推进复杂任务", "Orca"),
                ("learn", "将本次经验与规则沉淀为长期记忆", "Orca"),
                ("schedule", "设置一次性定时提醒或周期任务", "Orca"),
                ("fork", "从最新回复为此聊天创建分支", "Orca"),
                ("usage", "显示此聊天的账户和用量", "Orca"),
                ("mcp", "查看或管理 MCP 服务器", "Orca"),
                ("model", "查看或切换模型", "Orca"),
                ("new", "开始新聊天", "Orca")
            };
            if (providerLower == "codex")
            {
                common.Insert(2, ("review", "审阅当前改动并指出风险与遗漏测试", "Codex"));
                common.Insert(3, ("diff", "查看当前工作区 Git 变更差异", "Codex"));
            }
            return [.. common];
        }

        if (string.Equals(session.Source, "Codex", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                ("compact", "压缩当前上下文并释放 Token 窗口", "Codex"),
                ("review", "审阅当前代码变更并检查潜在问题", "Codex"),
                ("diff", "查看当前工作区 Git 差异", "Codex"),
                ("plan", "进入计划模式，先给出方案再动手", "Codex"),
                ("status", "查看会话状态、模型配置与剩余额度", "Codex"),
                ("model", "切换推理模型或思考强度", "Codex"),
                ("mcp", "查看已接入的 MCP 服务器", "Codex"),
                ("permissions", "查看或调整终端审批权限策略", "Codex"),
                ("init", "生成或更新工作区 AGENTS.md 指南", "Codex"),
                ("new", "开始新的 Codex 会话", "Codex")
            ];
        }

        if (string.Equals(session.Source, "Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                ("compact", "压缩整理上下文，释放窗口空间", "AGY"),
                ("plan", "先做分步规划，确认后再实施", "AGY"),
                ("grill-me", "交互追问需求与设计分支", "AGY"),
                ("goal", "设定长时目标自主推进直至完成", "AGY"),
                ("boost", "深度思考与严谨验证模式", "AGY"),
                ("browser", "启用网页检索与页面自动化能力", "AGY"),
                ("learn", "沉淀本次纠偏与配置经验", "AGY"),
                ("schedule", "设置一次性定时或周期任务", "AGY")
            ];
        }

        return
        [
            ("compact", "压缩整理上下文", session.Source),
            ("plan", "先规划方案再执行", session.Source),
            ("review", "审阅当前改动", session.Source),
            ("clear", "清空当前会话上下文", session.Source)
        ];
    }

    static CachedSkill[] LoadSkills(SessionSources sources, string workspace)
    {
        long now = Environment.TickCount64;
        string cacheKey = sources.HomeDir + "|" + sources.CodexDir + "|" + sources.GeminiDir;
        CachedSkill[] global;
        lock (CacheLock)
        {
            if (skillsCacheKey == cacheKey && now - skillsLoadedTick < 30_000 && cachedGlobalSkills.Length > 0)
            {
                global = cachedGlobalSkills;
            }
            else
            {
                var found = new List<CachedSkill>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ScanSkillDir(Path.Combine(sources.HomeDir, ".agents", "skills"), "全局", found, seen);
                ScanSkillDir(Path.Combine(sources.CodexDir, "skills"), "Codex", found, seen);
                ScanSkillDir(Path.Combine(sources.GeminiDir, "config", "skills"), "AGY", found, seen);
                ScanSkillDir(Path.Combine(sources.HomeDir, ".claude", "skills"), "Claude", found, seen);
                global = [.. found];
                cachedGlobalSkills = global;
                skillsCacheKey = cacheKey;
                skillsLoadedTick = now;
            }
        }

        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            return global;

        var local = new List<CachedSkill>();
        var localSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ScanSkillDir(Path.Combine(workspace, ".agents", "skills"), "项目", local, localSeen);
        ScanSkillDir(Path.Combine(workspace, ".codex", "skills"), "项目", local, localSeen);
        ScanSkillDir(Path.Combine(workspace, ".claude", "skills"), "项目", local, localSeen);
        if (local.Count == 0) return global;

        var combined = new List<CachedSkill>(local.Count + global.Length);
        combined.AddRange(local);
        foreach (var g in global)
        {
            if (localSeen.Add(g.Name)) combined.Add(g);
        }
        return [.. combined];
    }

    static void ScanSkillDir(string rootDir, string badge, List<CachedSkill> outList, HashSet<string> seen)
    {
        if (!Directory.Exists(rootDir)) return;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(rootDir))
            {
                string folder = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(folder) || folder.StartsWith('.')) continue;
                string skillMd = Path.Combine(sub, "SKILL.md");
                if (!File.Exists(skillMd)) continue;
                var (name, desc) = ParseSkillFrontmatter(skillMd, folder);
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) continue;
                outList.Add(new CachedSkill(name, desc, badge));
            }
        }
        catch { }
    }

    static (string Name, string Description) ParseSkillFrontmatter(string skillMdPath, string fallbackName)
    {
        string name = fallbackName;
        string desc = "";
        try
        {
            using var fs = new FileStream(skillMdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            string? first = sr.ReadLine();
            if (first?.Trim() == "---")
            {
                bool readingDescBlock = false;
                for (int i = 0; i < 40; i++)
                {
                    string? line = sr.ReadLine();
                    if (line == null || line.Trim() == "---") break;
                    if (readingDescBlock)
                    {
                        if (line.Length > 0 && char.IsWhiteSpace(line[0]))
                        {
                            string chunk = line.Trim();
                            if (chunk.Length > 0)
                                desc = desc.Length > 0 ? $"{desc} {chunk}" : chunk;
                            if (desc.Length >= 120) readingDescBlock = false;
                            continue;
                        }
                        readingDescBlock = false;
                    }
                    if (line.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = line[5..].Trim().Trim('"', '\'');
                        if (v.Length > 0) name = v;
                    }
                    else if (line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = line[12..].Trim().Trim('"', '\'');
                        if (v is ">" or "|" or ">-" or "|-")
                            readingDescBlock = true;
                        else if (v.Length > 0)
                            desc = v;
                    }
                }
            }
        }
        catch { }
        return (SessionActivityReader.SanitizeOneLine(name, 48), SessionActivityReader.SanitizeOneLine(desc, 110));
    }

    static CachedBot[] LoadOrcaBots(SessionSources sources)
    {
        long now = Environment.TickCount64;
        string botsDir = Path.Combine(sources.HomeDir, ".orca", "bots");
        lock (CacheLock)
        {
            if (botsCacheKey == botsDir && now - botsLoadedTick < 30_000)
                return cachedBots;
        }

        var list = new List<CachedBot>();
        if (Directory.Exists(botsDir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(botsDir))
                {
                    string botJson = Path.Combine(dir, "bot.json");
                    if (!File.Exists(botJson)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(botJson));
                        var root = doc.RootElement;
                        string id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                        string name = root.TryGetProperty("name", out var nmEl) && nmEl.ValueKind == JsonValueKind.String ? nmEl.GetString() ?? "" : "";
                        string agent = root.TryGetProperty("agent", out var agEl) && agEl.ValueKind == JsonValueKind.String ? agEl.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        string desc = "";
                        string soulPath = Path.Combine(dir, "SOUL.md");
                        if (File.Exists(soulPath))
                        {
                            foreach (var raw in File.ReadLines(soulPath).Take(12))
                            {
                                string t = raw.Trim();
                                if (t.Length == 0 || t.StartsWith('#')) continue;
                                desc = SessionActivityReader.SanitizeOneLine(t, 90);
                                break;
                            }
                        }
                        if (desc.Length == 0 && agent.Length > 0)
                            desc = $"Orca Bot · {agent}";
                        list.Add(new CachedBot(id, name.Trim(), agent, desc));
                    }
                    catch { }
                }
            }
            catch { }
        }

        var arr = list.ToArray();
        lock (CacheLock)
        {
            cachedBots = arr;
            botsCacheKey = botsDir;
            botsLoadedTick = now;
        }
        return arr;
    }

    static CachedWorkspaceFiles LoadWorkspaceFiles(string workspaceRoot)
    {
        string normRoot;
        try { normRoot = Path.GetFullPath(workspaceRoot); }
        catch { normRoot = workspaceRoot; }

        long now = Environment.TickCount64;
        if (WorkspaceFileCache.TryGetValue(normRoot, out var cached) && now - cached.LoadedTick < 20_000)
            return cached;

        var relPaths = new List<string>(256);
        var fileNames = new List<string>(256);
        var mtimes = new List<long>(256);
        const int maxFiles = 3500;
        const int maxDepth = 7;

        var stack = new Stack<(string Dir, string RelPrefix, int Depth)>();
        stack.Push((normRoot, "", 0));

        while (stack.Count > 0 && relPaths.Count < maxFiles)
        {
            var (dir, prefix, depth) = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
            catch { continue; }

            var subDirs = new List<(string Dir, string RelPrefix, int Depth)>();
            foreach (var entry in entries)
            {
                if (relPaths.Count >= maxFiles) break;
                string name = entry.Name;
                if (entry is DirectoryInfo)
                {
                    if (depth >= maxDepth) continue;
                    if (IgnoredDirs.Contains(name)) continue;
                    if (name.StartsWith('.') && name is not (".agents" or ".github" or ".codex" or ".claude")) continue;
                    string nextPrefix = prefix.Length == 0 ? name : $"{prefix}/{name}";
                    subDirs.Add((entry.FullName, nextPrefix, depth + 1));
                }
                else
                {
                    if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string rel = prefix.Length == 0 ? name : $"{prefix}/{name}";
                    relPaths.Add(rel);
                    fileNames.Add(name);
                    long ticks = 0;
                    try { ticks = entry.LastWriteTimeUtc.Ticks; } catch { }
                    mtimes.Add(ticks);
                }
            }
            for (int i = subDirs.Count - 1; i >= 0; i--)
                stack.Push(subDirs[i]);
        }

        var next = new CachedWorkspaceFiles(now, [.. relPaths], [.. fileNames], [.. mtimes]);
        if (WorkspaceFileCache.Count > 16) WorkspaceFileCache.Clear();
        WorkspaceFileCache[normRoot] = next;
        return next;
    }

    static int ScoreMatch(string query, string primary, string label, string desc)
    {
        if (string.IsNullOrEmpty(query)) return 100;
        if (string.Equals(primary, query, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(label, query, StringComparison.OrdinalIgnoreCase))
            return 1000;
        if (primary.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 700 - Math.Min(primary.Length, 80);
        int idx = primary.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return 500 - idx;
        int dIdx = desc.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (dIdx >= 0) return 260;
        if (IsSubsequence(query, primary)) return 180;
        return 0;
    }

    static int ScorePathMatch(string query, string fileName, string relPath)
    {
        if (string.Equals(fileName, query, StringComparison.OrdinalIgnoreCase)) return 1000;
        if (fileName.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 800 - Math.Min(fileName.Length, 80);
        int fnIdx = fileName.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (fnIdx >= 0) return 600 - fnIdx;
        int relIdx = relPath.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (relIdx >= 0) return 420 - Math.Min(relIdx, 120);
        if (IsSubsequence(query, fileName)) return 260;
        if (IsSubsequence(query, relPath)) return 140;
        return 0;
    }

    static bool IsSubsequence(string needle, string haystack)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length) return false;
        int ni = 0;
        for (int hi = 0; hi < haystack.Length && ni < needle.Length; hi++)
        {
            if (char.ToLowerInvariant(haystack[hi]) == char.ToLowerInvariant(needle[ni]))
                ni++;
        }
        return ni == needle.Length;
    }
}
