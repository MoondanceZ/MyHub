#pragma warning disable OPENAI001 // OpenAI Responses API experimental API

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskHub.Assistant;
using DeskHub.Sessions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace DeskHub.Scheduling;

internal sealed record MafToolTrace(
    int Index,
    string ToolName,
    string ArgsSummary,
    string Status,
    long ElapsedMs,
    string ResultSummary);

internal sealed record GitCommitEntry(
    string RepoName,
    string Hash,
    string Author,
    string Email,
    DateTimeOffset LocalTime,
    string Subject,
    int AddedLines,
    int DeletedLines,
    int FilesChanged);

/// <summary>
/// Official Microsoft Agent Framework (MAF 1.29.0) Native AOT runtime for DeskHub scheduled AI tasks.
/// Provides universal built-in tools (Git, local files, shell command, generic HTTP, AI sessions)
/// with zero vendor lock-in and zero reflection.
/// </summary>
internal static class MafAgentRuntime
{
    const string CommitMarker = "@@@DESKHUB_COMMIT@@@";
    internal const string TraceHeaderLine = "MAF_TRACE_V1";
    internal const string OutputSeparatorLine = "--- MAF_OUTPUT ---";

    static readonly HttpClient SharedAgentHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(20)
    }) { Timeout = TimeSpan.FromSeconds(180) };

    static readonly HttpClient ToolHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = TimeSpan.FromSeconds(30) };

    internal sealed class TraceCollector(Action<string>? onProgress = null)
    {
        readonly object gate = new();
        readonly List<MafToolTrace> items = [];

        internal void Add(string toolName, string argsSummary, string status, long elapsedMs, string resultSummary)
        {
            MafToolTrace item;
            lock (gate)
            {
                item = new MafToolTrace(
                    items.Count + 1,
                    toolName,
                    DefaultScheduleActionRuntime.SanitizeText(argsSummary, 140),
                    status,
                    Math.Max(0, elapsedMs),
                    DefaultScheduleActionRuntime.SanitizeText(resultSummary, 160));
                items.Add(item);
            }
            string summaryPart = string.IsNullOrWhiteSpace(item.ResultSummary) ? "" : $" -> {item.ResultSummary}";
            onProgress?.Invoke($"[工具 #{item.Index}] {item.ToolName}({item.ArgsSummary}) [{item.Status} · {item.ElapsedMs}ms]{summaryPart}\n");
        }

        internal MafToolTrace[] Snapshot()
        {
            lock (gate) return [.. items];
        }

        internal int Count
        {
            get { lock (gate) return items.Count; }
        }
    }

    internal static async Task<(bool Ok, string Reason, string Output, string EngineLabel, MafToolTrace[] Traces)> RunMafAgentAsync(
        ScheduledTask task,
        AssistantSettings cfg,
        string[] modesToTry,
        bool isCustomApi,
        DateTime localDate,
        TimeZoneInfo tz,
        Func<Session[]> getSessions,
        HttpClient? httpClient,
        CancellationToken ct,
        Action<string>? onProgress = null)
    {
        var traces = new TraceCollector(onProgress);
        var allTools = BuildBuiltInTools(localDate, tz, getSessions, httpClient, traces);
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
        string systemPrompt = BuildMafSystemPrompt(task, nowLocal);
        string userPrompt = BuildEffectiveUserPrompt(task, localDate);

        var client = httpClient ?? SharedAgentHttpClient;
        var openAi = new OpenAIClient(
            new ApiKeyCredential(cfg.Key),
            new OpenAIClientOptions
            {
                Endpoint = new Uri(cfg.Endpoint.TrimEnd('/')),
                Transport = new HttpClientPipelineTransport(client)
            });

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        runCts.CancelAfter(TimeSpan.FromSeconds(180));

        Exception? lastErr = null;
        for (int i = 0; i < modesToTry.Length; i++)
        {
            string mode = modesToTry[i];
            int tracesBefore = traces.Count;
            onProgress?.Invoke($"[MAF] 正在连接模型 {cfg.Model}（{mode}）...\n");
            try
            {
                ChatClientAgent agent = mode == "responses"
                    ? openAi.GetResponsesClient().AsAIAgent(
                        model: cfg.Model,
                        instructions: systemPrompt,
                        name: "DeskHubScheduleAgent",
                        tools: allTools,
                        clientFactory: ConfigureFunctionPipeline)
                    : openAi.GetChatClient(cfg.Model).AsAIAgent(
                        instructions: systemPrompt,
                        name: "DeskHubScheduleAgent",
                        tools: allTools,
                        clientFactory: ConfigureFunctionPipeline);

                AgentResponse response = await agent.RunAsync(userPrompt, cancellationToken: runCts.Token);
                string text = (response.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(text) && traces.Count > 0)
                    text = "已完成工具调用与编排任务。";

                string protoTag = mode == "responses" ? "Responses" : "Chat";
                string engineLabel = isCustomApi
                    ? $"自定义 API · {cfg.Model} ({protoTag})"
                    : $"AI 助手 · {cfg.Model} ({protoTag})";
                return (true, "", text, engineLabel, traces.Snapshot());
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, "AI 编排执行超时", "", cfg.Model, traces.Snapshot());
            }
            catch (Exception ex) when (i + 1 < modesToTry.Length && traces.Count == tracesBefore && ShouldFallbackProtocol(ex))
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

        return (false, DescribeMafError(lastErr), "", cfg.Model, traces.Snapshot());
    }

    static IChatClient ConfigureFunctionPipeline(IChatClient inner)
    {
        return new ChatClientBuilder(inner)
            .UseFunctionInvocation(configure: fi =>
            {
                fi.MaximumIterationsPerRequest = 16;
                fi.AllowConcurrentInvocation = false;
            })
            .Build();
    }

    static bool ShouldFallbackProtocol(Exception ex)
    {
        if (ex is ClientResultException cre)
            return cre.Status is 400 or 404 or 405 or 422 or 501;
        if (ex is HttpRequestException hre)
            return hre.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented;
        return ex is InvalidDataException or JsonException;
    }

    static string DescribeMafError(Exception? ex) => ex switch
    {
        ClientResultException { Status: 401 } => "401 鉴权失败",
        ClientResultException { Status: 403 } => "403 无权限",
        ClientResultException { Status: 404 } => "404 接口或模型不存在",
        ClientResultException { Status: 429 } => "429 频率受限",
        ClientResultException cre when cre.Status > 0 => $"HTTP {cre.Status}",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "401 鉴权失败",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "403 无权限",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "404 接口或模型不存在",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "429 频率受限",
        HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
        HttpRequestException => "网络不可用",
        null => "模型调用失败",
        _ => DefaultScheduleActionRuntime.SanitizeText(ex.Message, 120)
    };

    internal static string BuildMafSystemPrompt(ScheduledTask task, DateTimeOffset nowLocal)
    {
        string[] weekNames = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
        string weekDay = weekNames[(int)nowLocal.DayOfWeek];
        var sb = new StringBuilder();
        sb.AppendLine("你是 DeskHub 定时任务 AI 编排 Agent（由 Microsoft Agent Framework 驱动），负责按用户指令自主规划并按需调用本机工具完成任务。");
        sb.AppendLine($"当前本机时间：{nowLocal:yyyy-MM-dd HH:mm}（{weekDay}），任务名称：「{task.Name}」。");
        sb.AppendLine("执行规范：");
        sb.AppendLine("1. 严格基于工具返回的真实结果进行整理，禁止编造未出现的提交、文件或数据；");
        sb.AppendLine("2. 若用户不需要外部数据，可直接回复；若用户要求无数据时跳过，则不要执行后续推送，直接简要说明即可；");
        sb.AppendLine("3. 最终回复请用简洁清晰的中文 Markdown 总结你完成的动作与关键结论。");
        return sb.ToString().Trim();
    }

    internal static string BuildEffectiveUserPrompt(ScheduledTask task, DateTime localDate)
    {
        string prompt = (task.Action.CustomPrompt ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(prompt))
            return prompt.Replace("{{date}}", localDate.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase);
        return $"请调用 get_ai_sessions 读取今日（{localDate:yyyy-MM-dd}）更新的 AI 会话状态，汇总待确认事项与活跃进展。";
    }

    static List<AITool> BuildBuiltInTools(
        DateTime localDate,
        TimeZoneInfo tz,
        Func<Session[]> getSessions,
        HttpClient? httpClient,
        TraceCollector traces)
    {
        return
        [
            new AotJsonTool(
                "git_fetch",
                "对本机 Git 仓库执行 git fetch，拉取远程分支最新提交（不修改工作区文件）。",
                """{"type":"object","properties":{"repo_path":{"type":"string","description":"本机 Git 仓库目录绝对路径"},"remote":{"type":"string","description":"可选远程名，留空默认 --all --prune"}},"required":["repo_path"]}""",
                async (args, ct) =>
                {
                    string repo = GetStringArg(args, "repo_path");
                    string remote = GetStringArg(args, "remote");
                    string argSummary = string.IsNullOrWhiteSpace(remote) ? $"repo=\"{ShortPath(repo)}\"" : $"repo=\"{ShortPath(repo)}\", remote={remote}";
                    var sw = Stopwatch.StartNew();
                    if (!IsGitRepository(repo))
                    {
                        sw.Stop();
                        traces.Add("git_fetch", argSummary, "失败", sw.ElapsedMilliseconds, "无效 Git 仓库");
                        return $"错误：目录「{repo}」不存在或不是有效的 Git 仓库。";
                    }
                    string[] gitArgs = string.IsNullOrWhiteSpace(remote)
                        ? ["fetch", "--all", "--prune", "--quiet"]
                        : ["fetch", remote, "--prune", "--quiet"];
                    var res = await RunGitRawAsync(repo, gitArgs, TimeSpan.FromSeconds(30), ct);
                    sw.Stop();
                    if (!res.Ok)
                    {
                        string err = DefaultScheduleActionRuntime.SanitizeText(string.IsNullOrWhiteSpace(res.Stderr) ? "git fetch 失败" : res.Stderr, 180);
                        traces.Add("git_fetch", argSummary, "失败", sw.ElapsedMilliseconds, err);
                        return $"git fetch 失败：{err}";
                    }
                    traces.Add("git_fetch", argSummary, "成功", sw.ElapsedMilliseconds, "已同步远程提交");
                    return $"已完成 git fetch（{ShortPath(repo)}）。";
                }),

            new AotJsonTool(
                "git_log",
                "查询本机 Git 仓库的提交记录，按作者汇总提交内容与增删行数统计。支持 since='today'|'24h'|'week'|'7d' 或任意 git --since 表达式。",
                """{"type":"object","properties":{"repo_path":{"type":"string","description":"本机 Git 仓库目录绝对路径"},"since":{"type":"string","description":"起始时间：today / 24h / week / 7d 或具体日期，默认 today"},"until":{"type":"string","description":"可选结束时间"},"all_branches":{"type":"boolean","description":"是否统计全部分支并自动去重，默认 true"},"exclude_merges":{"type":"boolean","description":"是否排除 merge commit，默认 true"},"author":{"type":"string","description":"可选：按作者筛选"},"include_stat":{"type":"boolean","description":"是否统计代码增删行数，默认 true"},"max_count":{"type":"integer","description":"最多返回条数，默认 100"}},"required":["repo_path"]}""",
                async (args, ct) =>
                {
                    string repo = GetStringArg(args, "repo_path");
                    string sinceRaw = GetStringArg(args, "since", "today");
                    string untilRaw = GetStringArg(args, "until");
                    bool allBranches = GetBoolArg(args, "all_branches", true);
                    bool excludeMerges = GetBoolArg(args, "exclude_merges", true);
                    string author = GetStringArg(args, "author");
                    bool includeStat = GetBoolArg(args, "include_stat", true);
                    int maxCount = Math.Clamp(GetIntArg(args, "max_count", 100), 1, 300);

                    string argSummary = $"repo=\"{ShortPath(repo)}\", since=\"{sinceRaw}\"" + (string.IsNullOrWhiteSpace(author) ? "" : $", author=\"{author}\"");
                    var sw = Stopwatch.StartNew();
                    if (!IsGitRepository(repo))
                    {
                        sw.Stop();
                        traces.Add("git_log", argSummary, "失败", sw.ElapsedMilliseconds, "无效 Git 仓库");
                        return $"错误：目录「{repo}」不存在或不是有效的 Git 仓库。";
                    }

                    string sinceArg = ResolveFlexibleSince(sinceRaw, tz);
                    List<string> gitArgs = ["log"];
                    if (allBranches) gitArgs.Add("--all");
                    if (excludeMerges) gitArgs.Add("--no-merges");
                    gitArgs.Add("--date=iso-strict");
                    gitArgs.Add("--since=" + sinceArg);
                    if (!string.IsNullOrWhiteSpace(untilRaw)) gitArgs.Add("--until=" + untilRaw);
                    if (!string.IsNullOrWhiteSpace(author)) gitArgs.Add("--author=" + author);
                    gitArgs.Add($"-n{maxCount}");
                    if (includeStat) gitArgs.Add("--numstat");
                    gitArgs.Add($"--pretty=format:{CommitMarker}%n%H%n%an%n%ae%n%ad%n%s");

                    var res = await RunGitRawAsync(repo, gitArgs, TimeSpan.FromSeconds(25), ct);
                    sw.Stop();
                    if (!res.Ok)
                    {
                        string err = DefaultScheduleActionRuntime.SanitizeText(res.Stderr, 180);
                        traces.Add("git_log", argSummary, "失败", sw.ElapsedMilliseconds, err);
                        return $"读取 git log 失败：{err}";
                    }

                    string repoName = ShortPath(repo);
                    var commits = ParseGitLogOutput(repoName, res.Stdout, tz)
                        .DistinctBy(c => c.Hash)
                        .OrderByDescending(c => c.LocalTime)
                        .ToArray();

                    if (commits.Length == 0)
                    {
                        traces.Add("git_log", argSummary, "成功", sw.ElapsedMilliseconds, "0 条提交");
                        return $"仓库「{repoName}」在条件（since={sinceRaw}）下没有找到提交记录。";
                    }

                    var byAuthor = commits
                        .GroupBy(c => string.IsNullOrWhiteSpace(c.Author) ? "未知作者" : c.Author.Trim(), StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(g => g.Count())
                        .ToArray();

                    var sb = new StringBuilder();
                    sb.AppendLine($"仓库「{repoName}」共 {commits.Length} 条提交，涉及 {byAuthor.Length} 位提交人：");
                    foreach (var g in byAuthor)
                    {
                        int add = g.Sum(x => x.AddedLines);
                        int del = g.Sum(x => x.DeletedLines);
                        int files = g.Sum(x => x.FilesChanged);
                        string stat = includeStat ? $"（+{add}/-{del} 行，{files} 个文件变更）" : "";
                        sb.AppendLine($"\n### {g.Key} · {g.Count()} 次提交{stat}");
                        foreach (var c in g.OrderBy(x => x.LocalTime).Take(50))
                        {
                            string delta = includeStat && (c.FilesChanged > 0 || c.AddedLines > 0 || c.DeletedLines > 0)
                                ? $" (+{c.AddedLines}/-{c.DeletedLines}, {c.FilesChanged} files)"
                                : "";
                            sb.AppendLine($"- [{c.LocalTime:MM-dd HH:mm}] {c.Hash[..Math.Min(7, c.Hash.Length)]} {c.Subject}{delta}");
                        }
                    }

                    traces.Add("git_log", argSummary, "成功", sw.ElapsedMilliseconds, $"{commits.Length} 条提交 · {byAuthor.Length} 位成员");
                    return TruncateToolResult(sb.ToString(), 12000);
                }),

            new AotJsonTool(
                "git_status",
                "查看本机 Git 仓库当前分支、未提交改动和远程同步状态。",
                """{"type":"object","properties":{"repo_path":{"type":"string","description":"本机 Git 仓库目录绝对路径"}},"required":["repo_path"]}""",
                async (args, ct) =>
                {
                    string repo = GetStringArg(args, "repo_path");
                    var sw = Stopwatch.StartNew();
                    if (!IsGitRepository(repo))
                    {
                        sw.Stop();
                        traces.Add("git_status", $"repo=\"{ShortPath(repo)}\"", "失败", sw.ElapsedMilliseconds, "无效 Git 仓库");
                        return $"错误：目录「{repo}」不是有效的 Git 仓库。";
                    }
                    var res = await RunGitRawAsync(repo, ["status", "--short", "--branch"], TimeSpan.FromSeconds(15), ct);
                    sw.Stop();
                    traces.Add("git_status", $"repo=\"{ShortPath(repo)}\"", res.Ok ? "成功" : "失败", sw.ElapsedMilliseconds, res.Ok ? "已获取状态" : "失败");
                    return res.Ok ? TruncateToolResult(res.Stdout, 4000) : $"git status 失败：{res.Stderr}";
                }),

            new AotJsonTool(
                "git_branches",
                "列出本机 Git 仓库的所有本地和远程分支及最新提交时间。",
                """{"type":"object","properties":{"repo_path":{"type":"string","description":"本机 Git 仓库目录绝对路径"}},"required":["repo_path"]}""",
                async (args, ct) =>
                {
                    string repo = GetStringArg(args, "repo_path");
                    var sw = Stopwatch.StartNew();
                    if (!IsGitRepository(repo))
                    {
                        sw.Stop();
                        traces.Add("git_branches", $"repo=\"{ShortPath(repo)}\"", "失败", sw.ElapsedMilliseconds, "无效 Git 仓库");
                        return $"错误：目录「{repo}」不是有效的 Git 仓库。";
                    }
                    var res = await RunGitRawAsync(repo, ["branch", "-a", "--sort=-committerdate", "--format=%(refname:short) | %(committerdate:short) | %(authorname) | %(subject)"], TimeSpan.FromSeconds(15), ct);
                    sw.Stop();
                    traces.Add("git_branches", $"repo=\"{ShortPath(repo)}\"", res.Ok ? "成功" : "失败", sw.ElapsedMilliseconds, res.Ok ? "已列出分支" : "失败");
                    return res.Ok ? TruncateToolResult(res.Stdout, 5000) : $"git branch 失败：{res.Stderr}";
                }),

            new AotJsonTool(
                "git_diff_stat",
                "查看本机 Git 仓库两个引用之间的文件变更统计（--stat）。",
                """{"type":"object","properties":{"repo_path":{"type":"string","description":"本机 Git 仓库目录绝对路径"},"base_ref":{"type":"string","description":"起始引用，如 HEAD~5 或 main"},"head_ref":{"type":"string","description":"目标引用，默认 HEAD"}},"required":["repo_path","base_ref"]}""",
                async (args, ct) =>
                {
                    string repo = GetStringArg(args, "repo_path");
                    string baseRef = GetStringArg(args, "base_ref");
                    string headRef = GetStringArg(args, "head_ref", "HEAD");
                    var sw = Stopwatch.StartNew();
                    if (!IsGitRepository(repo))
                    {
                        sw.Stop();
                        traces.Add("git_diff_stat", $"repo=\"{ShortPath(repo)}\"", "失败", sw.ElapsedMilliseconds, "无效 Git 仓库");
                        return $"错误：目录「{repo}」不是有效的 Git 仓库。";
                    }
                    var res = await RunGitRawAsync(repo, ["diff", "--stat", $"{baseRef}..{headRef}"], TimeSpan.FromSeconds(20), ct);
                    sw.Stop();
                    traces.Add("git_diff_stat", $"repo=\"{ShortPath(repo)}\", {baseRef}..{headRef}", res.Ok ? "成功" : "失败", sw.ElapsedMilliseconds, res.Ok ? "已统计差异" : "失败");
                    return res.Ok ? TruncateToolResult(res.Stdout, 6000) : $"git diff 失败：{res.Stderr}";
                }),

            new AotJsonTool(
                "get_ai_sessions",
                "读取 DeskHub 今日监控到的 AI 编程会话快照（工具来源、状态、更新时间，可选附带标题）。",
                """{"type":"object","properties":{"include_titles":{"type":"boolean","description":"是否包含会话标题，默认 true"}}}""",
                (args, _) =>
                {
                    bool includeTitles = GetBoolArg(args, "include_titles", true);
                    var sw = Stopwatch.StartNew();
                    var today = DefaultScheduleActionRuntime.CollectTodaySessions(getSessions(), localDate, tz);
                    sw.Stop();
                    if (today.Length == 0)
                    {
                        traces.Add("get_ai_sessions", "", "成功", sw.ElapsedMilliseconds, "0 条今日会话");
                        return ValueTask.FromResult<object?>("今日暂无更新的 AI 会话记录。");
                    }
                    string text = DefaultScheduleActionRuntime.BuildSessionBriefPrompt(today, includeTitles, "", tz);
                    traces.Add("get_ai_sessions", "", "成功", sw.ElapsedMilliseconds, $"{today.Length} 条今日会话");
                    return ValueTask.FromResult<object?>(text);
                }),

            new AotJsonTool(
                "read_file",
                "读取本机文本文件内容（如日志、Markdown、配置或文档）。",
                """{"type":"object","properties":{"path":{"type":"string","description":"本机文件绝对路径"},"max_chars":{"type":"integer","description":"最多读取字符数，默认 8000"}},"required":["path"]}""",
                async (args, ct) =>
                {
                    string path = GetStringArg(args, "path");
                    int maxChars = Math.Clamp(GetIntArg(args, "max_chars", 8000), 256, 32000);
                    var sw = Stopwatch.StartNew();
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    {
                        sw.Stop();
                        traces.Add("read_file", $"path=\"{ShortPath(path)}\"", "失败", sw.ElapsedMilliseconds, "文件不存在");
                        return $"错误：文件「{path}」不存在。";
                    }
                    try
                    {
                        string content = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
                        sw.Stop();
                        traces.Add("read_file", $"path=\"{ShortPath(path)}\"", "成功", sw.ElapsedMilliseconds, $"读取 {content.Length} 字符");
                        return TruncateToolResult(DefaultScheduleActionRuntime.SanitizeText(content, maxChars), maxChars);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        sw.Stop();
                        string err = DefaultScheduleActionRuntime.SanitizeText(ex.Message, 120);
                        traces.Add("read_file", $"path=\"{ShortPath(path)}\"", "失败", sw.ElapsedMilliseconds, err);
                        return $"读取文件失败：{err}";
                    }
                }),

            new AotJsonTool(
                "write_file",
                "将文本或 Markdown 内容写入本机文件（自动创建父目录）。",
                """{"type":"object","properties":{"path":{"type":"string","description":"目标文件绝对路径"},"content":{"type":"string","description":"要写入的文本内容"},"append":{"type":"boolean","description":"是否追加到末尾，默认 false"}},"required":["path","content"]}""",
                async (args, ct) =>
                {
                    string path = GetStringArg(args, "path");
                    string content = GetStringArg(args, "content");
                    bool append = GetBoolArg(args, "append", false);
                    var sw = Stopwatch.StartNew();
                    if (string.IsNullOrWhiteSpace(path) || IsProtectedSystemPath(path))
                    {
                        sw.Stop();
                        traces.Add("write_file", $"path=\"{ShortPath(path)}\"", "失败", sw.ElapsedMilliseconds, "拒绝写入受保护系统目录");
                        return "错误：路径为空或指向受保护的系统目录，已拒绝写入。";
                    }
                    try
                    {
                        string? dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                        if (append)
                            await File.AppendAllTextAsync(path, content, new UTF8Encoding(false), ct);
                        else
                            await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct);
                        sw.Stop();
                        traces.Add("write_file", $"path=\"{ShortPath(path)}\"", "成功", sw.ElapsedMilliseconds, $"写入 {content.Length} 字符");
                        return $"已成功写入文件：{path}";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        sw.Stop();
                        string err = DefaultScheduleActionRuntime.SanitizeText(ex.Message, 120);
                        traces.Add("write_file", $"path=\"{ShortPath(path)}\"", "失败", sw.ElapsedMilliseconds, err);
                        return $"写入文件失败：{err}";
                    }
                }),

            new AotJsonTool(
                "http_request",
                "发起通用 HTTP/HTTPS 请求（GET/POST/PUT/PATCH/DELETE），可用于查询外部接口或向任意 Webhook 推送消息。",
                """{"type":"object","properties":{"url":{"type":"string","description":"目标 HTTP/HTTPS URL"},"method":{"type":"string","description":"HTTP 方法，默认 GET"},"headers":{"type":"object","description":"可选请求头键值对"},"body":{"type":"string","description":"可选请求体字符串（JSON 或纯文本）"},"content_type":{"type":"string","description":"可选 Content-Type，默认 application/json"}},"required":["url"]}""",
                async (args, ct) =>
                {
                    string rawUrl = GetStringArg(args, "url");
                    string methodStr = GetStringArg(args, "method", "GET").ToUpperInvariant();
                    string body = GetStringArg(args, "body");
                    string contentType = GetStringArg(args, "content_type", "application/json");
                    var sw = Stopwatch.StartNew();

                    if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || !(uri.Scheme is "https" or "http"))
                    {
                        sw.Stop();
                        traces.Add("http_request", methodStr, "失败", sw.ElapsedMilliseconds, "URL 无效");
                        return "错误：请提供有效的 http 或 https URL。";
                    }

                    string safeTarget = $"{methodStr} {uri.Host}{uri.AbsolutePath}";
                    var method = methodStr switch
                    {
                        "POST" => HttpMethod.Post,
                        "PUT" => HttpMethod.Put,
                        "PATCH" => HttpMethod.Patch,
                        "DELETE" => HttpMethod.Delete,
                        _ => HttpMethod.Get
                    };

                    try
                    {
                        using var req = new HttpRequestMessage(method, uri);
                        if (args.TryGetValue("headers", out var hObj) && hObj is JsonElement { ValueKind: JsonValueKind.Object } hEl)
                        {
                            foreach (var prop in hEl.EnumerateObject())
                            {
                                if (prop.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                                req.Headers.TryAddWithoutValidation(prop.Name, prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.GetRawText());
                            }
                        }
                        if (!string.IsNullOrEmpty(body) && method != HttpMethod.Get)
                        {
                            req.Content = new StringContent(body, Encoding.UTF8, string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType);
                        }

                        using var resp = await (httpClient ?? ToolHttpClient).SendAsync(req, ct);
                        string respBody = await resp.Content.ReadAsStringAsync(ct);
                        sw.Stop();
                        string statusSummary = $"HTTP {(int)resp.StatusCode}";
                        traces.Add("http_request", safeTarget, resp.IsSuccessStatusCode ? "成功" : "失败", sw.ElapsedMilliseconds, statusSummary);
                        string safeBody = DefaultScheduleActionRuntime.SanitizeText(respBody, 4000);
                        return $"{statusSummary}\n{safeBody}";
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        sw.Stop();
                        traces.Add("http_request", safeTarget, "失败", sw.ElapsedMilliseconds, "请求超时");
                        return "HTTP 请求超时。";
                    }
                    catch (HttpRequestException ex)
                    {
                        sw.Stop();
                        string err = DefaultScheduleActionRuntime.SanitizeText(ex.Message, 120);
                        traces.Add("http_request", safeTarget, "失败", sw.ElapsedMilliseconds, err);
                        return $"HTTP 请求失败：{err}";
                    }
                }),

            new AotJsonTool(
                "run_script",
                "运行本机已有的程序或脚本文件（.ps1 / .py / .bat / .exe 等）并返回标准输出摘要。",
                """{"type":"object","properties":{"path":{"type":"string","description":"本机可执行文件或脚本的绝对路径"},"arguments":{"type":"array","items":{"type":"string"},"description":"可选命令行参数列表"},"working_dir":{"type":"string","description":"可选工作目录"},"timeout_seconds":{"type":"integer","description":"超时秒数（5～300），默认 60"}},"required":["path"]}""",
                async (args, ct) =>
                {
                    string path = GetStringArg(args, "path");
                    string[] cmdArgs = GetStringArrayArg(args, "arguments");
                    string workDir = GetStringArg(args, "working_dir");
                    int timeoutSec = Math.Clamp(GetIntArg(args, "timeout_seconds", 60), 5, 300);
                    string argSummary = $"path=\"{ShortPath(path)}\"";
                    var sw = Stopwatch.StartNew();
                    var outcome = await DefaultScheduleActionRuntime.ExecuteProcessAsync(new ScheduleAction
                    {
                        Kind = ActionKind.LaunchAppOrScript,
                        ExecutablePath = path,
                        Arguments = cmdArgs,
                        WorkingDirectory = workDir,
                        WaitForExit = true,
                        TimeoutSeconds = timeoutSec
                    }, ct);
                    sw.Stop();
                    bool ok = outcome.Status == RunStatus.Succeeded;
                    traces.Add("run_script", argSummary, ok ? "成功" : "失败", sw.ElapsedMilliseconds, ok ? outcome.Summary : outcome.Reason);
                    return outcome.Detail;
                }),

            new AotJsonTool(
                "mcp_list_tools",
                "连接任意标准 MCP 服务（HTTP/HTTPS 地址或本机 Stdio 启动命令）并列出其可用工具名称、描述与参数 Schema。",
                """{"type":"object","properties":{"target":{"type":"string","description":"MCP 服务地址（http:// 或 https://）或本机 Stdio 启动命令（如 npx -y @modelcontextprotocol/server-github）"},"headers":{"type":"object","description":"可选：HTTP MCP 请求头键值对（如 Authorization）"},"env":{"type":"object","description":"可选：Stdio MCP 进程环境变量键值对"},"working_dir":{"type":"string","description":"可选：Stdio MCP 工作目录"}},"required":["target"]}""",
                async (args, ct) =>
                {
                    string target = GetStringArg(args, "target");
                    var headers = GetStringMapArg(args, "headers");
                    var env = GetStringMapArg(args, "env");
                    string workDir = GetStringArg(args, "working_dir");
                    string safeTarget = DescribeMcpTarget(target);
                    var sw = Stopwatch.StartNew();
                    var res = await ListMcpToolsAsync(target, headers, env, workDir, httpClient, ct);
                    sw.Stop();
                    traces.Add("mcp_list_tools", safeTarget, res.Ok ? "成功" : "失败", sw.ElapsedMilliseconds, res.Summary);
                    return res.Ok ? TruncateToolResult(res.Content, 10000) : $"连接 MCP 失败：{res.Summary}";
                }),

            new AotJsonTool(
                "mcp_call_tool",
                "调用任意标准 MCP 服务（HTTP/HTTPS 地址或本机 Stdio 启动命令）暴露的指定工具并返回执行结果。",
                """{"type":"object","properties":{"target":{"type":"string","description":"MCP 服务地址（http:// 或 https://）或本机 Stdio 启动命令"},"tool_name":{"type":"string","description":"要调用的 MCP 工具名称"},"arguments":{"type":"object","description":"传给该 MCP 工具的参数 JSON 对象"},"headers":{"type":"object","description":"可选：HTTP MCP 请求头键值对"},"env":{"type":"object","description":"可选：Stdio MCP 进程环境变量键值对"},"working_dir":{"type":"string","description":"可选：Stdio MCP 工作目录"}},"required":["target","tool_name"]}""",
                async (args, ct) =>
                {
                    string target = GetStringArg(args, "target");
                    string toolName = GetStringArg(args, "tool_name");
                    JsonObject? toolArgs = GetJsonObjectArg(args, "arguments");
                    var headers = GetStringMapArg(args, "headers");
                    var env = GetStringMapArg(args, "env");
                    string workDir = GetStringArg(args, "working_dir");
                    string argSummary = $"{DescribeMcpTarget(target)} · {toolName}";
                    var sw = Stopwatch.StartNew();
                    var res = await CallMcpToolAsync(target, toolName, toolArgs, headers, env, workDir, httpClient, ct);
                    sw.Stop();
                    traces.Add("mcp_call_tool", argSummary, res.Ok ? "成功" : "失败", sw.ElapsedMilliseconds, res.Summary);
                    return res.Ok ? TruncateToolResult(res.Content, 12000) : $"MCP 工具调用失败：{res.Summary}";
                })
        ];
    }

    internal static async Task<(bool Ok, string Content, string Summary)> ListMcpToolsAsync(
        string target,
        Dictionary<string, string>? headers,
        Dictionary<string, string>? env,
        string? workingDir,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            await using var client = await CreateMcpClientAsync(target, headers, env, workingDir, httpClient, timeoutCts.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeoutCts.Token);
            if (tools.Count == 0)
                return (true, "该 MCP 服务连接成功，但未返回任何工具。", "0 个工具");

            var sb = new StringBuilder();
            sb.AppendLine($"MCP 服务共提供 {tools.Count} 个工具：");
            foreach (var t in tools)
            {
                string schema = t.JsonSchema.ValueKind != JsonValueKind.Undefined ? t.JsonSchema.GetRawText() : "{}";
                if (schema.Length > 600) schema = schema[..600] + "…";
                sb.AppendLine($"- {t.Name}: {t.Description}");
                sb.AppendLine($"  inputSchema: {schema}");
            }
            return (true, sb.ToString().Trim(), $"{tools.Count} 个工具");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "", "连接 MCP 服务超时");
        }
        catch (Exception ex)
        {
            return (false, "", DefaultScheduleActionRuntime.SanitizeText(ex.Message, 140));
        }
    }

    internal static async Task<(bool Ok, string Content, string Summary)> CallMcpToolAsync(
        string target,
        string toolName,
        JsonObject? toolArgs,
        Dictionary<string, string>? headers,
        Dictionary<string, string>? env,
        string? workingDir,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return (false, "", "缺少 tool_name 参数");

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            await using var client = await CreateMcpClientAsync(target, headers, env, workingDir, httpClient, timeoutCts.Token);

            var argDict = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (toolArgs != null)
            {
                using var doc = JsonDocument.Parse(toolArgs.ToJsonString());
                foreach (var prop in doc.RootElement.EnumerateObject())
                    argDict[prop.Name] = prop.Value.Clone();
            }

            var callRes = await client.CallToolAsync(toolName.Trim(), argDict, cancellationToken: timeoutCts.Token);
            var sb = new StringBuilder();
            if (callRes.Content != null)
            {
                foreach (var block in callRes.Content)
                {
                    if (block is TextContentBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
                        sb.AppendLine(tb.Text);
                    else
                        sb.AppendLine(block.Type);
                }
            }

            string safeText = DefaultScheduleActionRuntime.SanitizeText(sb.ToString().Trim(), 12000);
            if (callRes.IsError == true)
                return (false, safeText, string.IsNullOrWhiteSpace(safeText) ? "工具返回错误" : safeText);
            return (true, string.IsNullOrWhiteSpace(safeText) ? "调用成功（无文本输出）" : safeText, "已返回");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "", "调用 MCP 工具超时");
        }
        catch (Exception ex)
        {
            return (false, "", DefaultScheduleActionRuntime.SanitizeText(ex.Message, 140));
        }
    }

    static async Task<McpClient> CreateMcpClientAsync(
        string target,
        Dictionary<string, string>? headers,
        Dictionary<string, string>? env,
        string? workingDir,
        HttpClient? httpClient,
        CancellationToken ct)
    {
        string trimmed = (target ?? "").Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("缺少 MCP target 参数");

        IClientTransport transport;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var opts = new HttpClientTransportOptions
            {
                Name = uri.Host,
                Endpoint = uri,
                TransportMode = HttpTransportMode.AutoDetect,
                ConnectionTimeout = TimeSpan.FromSeconds(15)
            };
            if (headers is { Count: > 0 })
                opts.AdditionalHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
            transport = httpClient != null
                ? new HttpClientTransport(opts, httpClient, ownsHttpClient: false)
                : new HttpClientTransport(opts);
        }
        else
        {
            var (exe, cmdArgs) = ParseCommandLine(trimmed);
            if (string.IsNullOrWhiteSpace(exe))
                throw new ArgumentException("无效的 Stdio MCP 启动命令");

            var opts = new StdioClientTransportOptions
            {
                Name = ShortPath(exe),
                Command = exe,
                Arguments = cmdArgs
            };
            if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir.Trim()))
                opts.WorkingDirectory = workingDir.Trim();
            if (env is { Count: > 0 })
            {
                opts.EnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in env) opts.EnvironmentVariables[kv.Key] = kv.Value;
            }
            transport = new StdioClientTransport(opts);
        }

        return await McpClient.CreateAsync(transport, cancellationToken: ct);
    }

    static string[] GetStringArrayArg(AIFunctionArguments args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val is not JsonElement { ValueKind: JsonValueKind.Array } arr)
            return [];
        List<string> list = [];
        foreach (var el in arr.EnumerateArray())
        {
            string s = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.GetRawText();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
        }
        return [.. list];
    }

    static (string Command, string[] Args) ParseCommandLine(string rawCommand)
    {
        string raw = (rawCommand ?? "").Trim();
        if (raw.Length == 0) return ("", []);
        List<string> tokens = [];
        var cur = new StringBuilder();
        bool inQuotes = false;
        char quoteChar = '"';
        foreach (char ch in raw)
        {
            if (inQuotes)
            {
                if (ch == quoteChar) inQuotes = false;
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0) { tokens.Add(cur.ToString()); cur.Clear(); }
            }
            else
            {
                cur.Append(ch);
            }
        }
        if (cur.Length > 0) tokens.Add(cur.ToString());
        return tokens.Count == 0 ? ("", []) : (tokens[0], [.. tokens.Skip(1)]);
    }

    static string DescribeMcpTarget(string target)
    {
        string t = (target ?? "").Trim();
        if (Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return $"{uri.Host}{uri.AbsolutePath}";
        var (exe, _) = ParseCommandLine(t);
        return string.IsNullOrWhiteSpace(exe) ? DefaultScheduleActionRuntime.SanitizeText(t, 40) : ShortPath(exe);
    }

    static Dictionary<string, string>? GetStringMapArg(AIFunctionArguments args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val is not JsonElement { ValueKind: JsonValueKind.Object } el)
            return null;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in el.EnumerateObject())
            dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.GetRawText();
        return dict.Count > 0 ? dict : null;
    }

    static JsonObject? GetJsonObjectArg(AIFunctionArguments args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val == null) return null;
        if (val is JsonElement { ValueKind: JsonValueKind.Object } el)
            return JsonNode.Parse(el.GetRawText()) as JsonObject;
        if (val is string s && s.TrimStart().StartsWith('{'))
        {
            try { return JsonNode.Parse(s) as JsonObject; } catch { }
        }
        return null;
    }

    internal static bool IsGitRepository(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        string trimmed = dir.Trim();
        if (!Directory.Exists(trimmed)) return false;
        string dotGit = Path.Combine(trimmed, ".git");
        return Directory.Exists(dotGit) || File.Exists(dotGit);
    }

    internal static DateTimeOffset ResolveGitSinceLocal(string? range, DateTimeOffset nowLocal)
    {
        var dayStart = new DateTimeOffset(nowLocal.Year, nowLocal.Month, nowLocal.Day, 0, 0, 0, nowLocal.Offset);
        return (range ?? "today").Trim().ToLowerInvariant() switch
        {
            "24h" => nowLocal.AddHours(-24),
            "week" => dayStart.AddDays(-(ScheduleCalculator.ToIsoWeekday(nowLocal.DayOfWeek) - 1)),
            "7d" => dayStart.AddDays(-6),
            _ => dayStart
        };
    }

    internal static List<GitCommitEntry> ParseGitLogOutput(string repoName, string stdout, TimeZoneInfo tz)
    {
        List<GitCommitEntry> list = [];
        if (string.IsNullOrWhiteSpace(stdout)) return list;

        var lines = stdout.Replace("\r\n", "\n").Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            if (lines[i] != CommitMarker) { i++; continue; }
            if (i + 5 >= lines.Length) break;

            string hash = lines[i + 1].Trim();
            string author = lines[i + 2].Trim();
            string email = lines[i + 3].Trim();
            string dateRaw = lines[i + 4].Trim();
            string subject = lines[i + 5].Trim();
            i += 6;

            int added = 0, deleted = 0, files = 0;
            while (i < lines.Length && lines[i] != CommitMarker)
            {
                string statLine = lines[i].Trim();
                i++;
                if (statLine.Length == 0) continue;
                var parts = statLine.Split('\t');
                if (parts.Length >= 3)
                {
                    files++;
                    if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int a)) added += a;
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d)) deleted += d;
                }
            }

            var time = DateTimeOffset.TryParse(dateRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? TimeZoneInfo.ConvertTime(dto, tz)
                : TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);

            if (hash.Length > 0)
                list.Add(new GitCommitEntry(repoName, hash, author, email, time, subject, added, deleted, files));
        }
        return list;
    }

    internal static string FormatExecutionDetail(IReadOnlyList<MafToolTrace> traces, string engineLabel, string? output)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TraceHeaderLine);
        sb.AppendLine($"ENGINE\t{SanitizeSingleLine(engineLabel)}");
        foreach (var t in traces)
        {
            sb.Append("STEP\t")
              .Append(t.Index).Append('\t')
              .Append(SanitizeSingleLine(t.Status)).Append('\t')
              .Append(SanitizeSingleLine(t.ToolName)).Append('\t')
              .Append(SanitizeSingleLine(t.ArgsSummary)).Append('\t')
              .Append(t.ElapsedMs).Append('\t')
              .AppendLine(SanitizeSingleLine(t.ResultSummary));
        }
        sb.AppendLine(OutputSeparatorLine);
        if (!string.IsNullOrWhiteSpace(output))
            sb.Append(output.Trim());
        return sb.ToString().Trim();
    }

    internal static bool TryParseExecutionDetail(
        string? detail,
        out string engineLabel,
        out MafToolTrace[] traces,
        out string output)
    {
        engineLabel = "";
        traces = [];
        output = detail ?? "";
        if (string.IsNullOrWhiteSpace(detail) || !detail.StartsWith(TraceHeaderLine, StringComparison.Ordinal))
            return false;

        int sepIdx = detail.IndexOf(OutputSeparatorLine, StringComparison.Ordinal);
        string headerPart = sepIdx >= 0 ? detail[..sepIdx] : detail;
        output = sepIdx >= 0 ? detail[(sepIdx + OutputSeparatorLine.Length)..].Trim() : "";

        List<MafToolTrace> parsed = [];
        foreach (var rawLine in headerPart.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.StartsWith("ENGINE\t", StringComparison.Ordinal))
            {
                engineLabel = rawLine[7..].Trim();
            }
            else if (rawLine.StartsWith("STEP\t", StringComparison.Ordinal))
            {
                var parts = rawLine.Split('\t');
                if (parts.Length >= 7)
                {
                    int idx = int.TryParse(parts[1], out int i) ? i : parsed.Count + 1;
                    long ms = long.TryParse(parts[5], out long m) ? m : 0;
                    parsed.Add(new MafToolTrace(idx, parts[3], parts[4], parts[2], ms, parts[6]));
                }
            }
        }
        traces = [.. parsed];
        return true;
    }

    static string SanitizeSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return DefaultScheduleActionRuntime.SanitizeText(text, 200)
            .Replace('\t', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }

    static string ResolveFlexibleSince(string raw, TimeZoneInfo tz)
    {
        string trimmed = (raw ?? "today").Trim();
        if (trimmed.Length == 0 || trimmed.Equals("today", StringComparison.OrdinalIgnoreCase) || trimmed == "今日" || trimmed == "今天")
            return ResolveGitSinceLocal("today", TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz))
                .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        if (trimmed.Equals("24h", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("week", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("7d", StringComparison.OrdinalIgnoreCase))
            return ResolveGitSinceLocal(trimmed, TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz))
                .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        return trimmed;
    }

    static string ShortPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim().TrimEnd('\\', '/');
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    static bool IsProtectedSystemPath(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return (!string.IsNullOrEmpty(winDir) && full.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(progFiles) && full.StartsWith(progFiles, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(progFilesX86) && full.StartsWith(progFilesX86, StringComparison.OrdinalIgnoreCase));
        }
        catch { return true; }
    }

    static string TruncateToolResult(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + "\n…（输出过长已截断）";

    static string GetStringArg(AIFunctionArguments args, string key, string fallback = "")
    {
        if (!args.TryGetValue(key, out var val) || val == null) return fallback;
        string s = val is JsonElement el
            ? (el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.GetRawText())
            : (val.ToString() ?? "");
        return string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();
    }

    static bool GetBoolArg(AIFunctionArguments args, string key, bool fallback)
    {
        if (!args.TryGetValue(key, out var val) || val == null) return fallback;
        if (val is bool b) return b;
        if (val is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool parsed)) return parsed;
        }
        return bool.TryParse(val.ToString(), out bool p) ? p : fallback;
    }

    static int GetIntArg(AIFunctionArguments args, string key, int fallback)
    {
        if (!args.TryGetValue(key, out var val) || val == null) return fallback;
        if (val is int i) return i;
        if (val is long l) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (val is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int ni)) return ni;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int si)) return si;
        }
        return int.TryParse(val.ToString(), out int p) ? p : fallback;
    }

    static async Task<(bool Ok, string Stdout, string Stderr)> RunGitRawAsync(
        string repoPath,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = repoPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc == null) return (false, "", "无法启动 git");
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(timeout);

            var outTask = proc.StandardOutput.ReadToEndAsync(tCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(tCts.Token);
            try { await proc.WaitForExitAsync(tCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return (false, "", "git 执行超时");
            }
            return (proc.ExitCode == 0, await outTask, await errTask);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (false, "", DefaultScheduleActionRuntime.SanitizeText(ex.Message, 140));
        }
        finally
        {
            proc?.Dispose();
        }
    }

    sealed class AotJsonTool : AIFunction
    {
        readonly string name;
        readonly string description;
        readonly JsonElement schema;
        readonly Func<AIFunctionArguments, CancellationToken, ValueTask<object?>> handler;

        public AotJsonTool(
            string name,
            string description,
            string schemaJson,
            Func<AIFunctionArguments, CancellationToken, ValueTask<object?>> handler)
        {
            this.name = name;
            this.description = description;
            using var doc = JsonDocument.Parse(schemaJson);
            this.schema = doc.RootElement.Clone();
            this.handler = handler;
        }

        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => handler(arguments, cancellationToken);
    }
}
