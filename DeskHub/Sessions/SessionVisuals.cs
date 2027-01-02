using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskHub.Sessions;

internal static class SessionVisuals
{
    internal const int MaxHtmlBytes = 1024 * 1024;
    const int MaxInlineImageBytes = 1024 * 1024;
    const int MaxInlineImages = 16;
    const string DirectivePrefix = "::orca-visual{";

    static readonly Regex AttrRegex = new(@"^([a-z]+)=""([^""]*)""", RegexOptions.Compiled);
    static readonly Regex FileNameRegex = new(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N}._-]{0,127}\.html$", RegexOptions.Compiled);
    static readonly Regex WinDeviceRegex = new(@"^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ImgSrcRegex = new(@"(<img\b[^>]*?\bsrc\s*=\s*)([""'])([^""']+)\2", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MdLinkLineRegex = new(@"^\[([^\]]+)\]\((.+)\)$", RegexOptions.Compiled);

    internal static string FormatAttachmentReference(bool isOrca, string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        bool isImage = ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";
        if (isOrca && isImage)
        {
            try
            {
                string fileName = Path.GetFileName(filePath).Replace("[", "").Replace("]", "");
                string uri = new Uri(Path.GetFullPath(filePath)).AbsoluteUri
                    .Replace("(", "%28", StringComparison.Ordinal)
                    .Replace(")", "%29", StringComparison.Ordinal);
                return $"![{fileName}]({uri})";
            }
            catch { }
        }
        return "@" + filePath;
    }

    internal static bool TryParseDirective(string rawLine, out string file, out string title)
    {
        file = "";
        title = "";
        if (string.IsNullOrEmpty(rawLine) || rawLine.Length > 512) return false;
        string line = rawLine.TrimEnd('\r', '\n');
        int indent = 0;
        while (indent < line.Length && line[indent] == ' ') indent++;
        if (indent > 3) return false;
        if (!line.AsSpan(indent).StartsWith(DirectivePrefix, StringComparison.Ordinal)) return false;
        string trimmedEnd = line.TrimEnd(' ', '\t');
        if (!trimmedEnd.EndsWith('}')) return false;

        string body = trimmedEnd[(indent + DirectivePrefix.Length)..^1].Trim();
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        while (body.Length > 0)
        {
            var m = AttrRegex.Match(body);
            if (!m.Success) return false;
            string k = m.Groups[1].Value;
            string v = m.Groups[2].Value;
            if (attrs.ContainsKey(k) || v.IndexOf('\\') >= 0) return false;
            attrs[k] = v;
            body = body[m.Length..];
            if (body.Length > 0)
            {
                if (body[0] != ' ' && body[0] != '\t') return false;
                body = body.TrimStart(' ', '\t');
            }
        }

        if (!attrs.TryGetValue("file", out var f) || !IsValidVisualFileName(f)) return false;
        file = f;
        if (attrs.TryGetValue("title", out var t))
            title = t.Length > 120 ? t[..120] : t;
        return true;
    }

    internal static bool IsValidVisualFileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128) return false;
        if (name.Contains("..", StringComparison.Ordinal) || name.IndexOfAny(['/', '\\', ':']) >= 0) return false;
        if (!FileNameRegex.IsMatch(name)) return false;
        int dot = name.IndexOf('.');
        if (dot <= 0) return false;
        return !WinDeviceRegex.IsMatch(name[..dot]);
    }

    static string GetScratchRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "orca", "chat-scratch");

    static string ComputeScratchFolderName(string sessionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    internal static string? ResolveVisualFilePath(string? sessionKey, string fileName)
    {
        if (!IsValidVisualFileName(fileName)) return null;
        string root = Path.GetFullPath(GetScratchRoot());
        if (!Directory.Exists(root)) return null;
        string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        static bool IsSafeRegularFile(string path, string allowedPrefix)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (!full.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase)) return false;
                if (!File.Exists(full)) return false;
                var attr = File.GetAttributes(full);
                if ((attr & FileAttributes.ReparsePoint) != 0) return false;
                return true;
            }
            catch { return false; }
        }

        if (!string.IsNullOrWhiteSpace(sessionKey))
        {
            string key = sessionKey.Trim();
            string orcaId = key.StartsWith("orca/", StringComparison.OrdinalIgnoreCase)
                ? key["orca/".Length..]
                : key.StartsWith("orca:", StringComparison.OrdinalIgnoreCase)
                    ? key["orca:".Length..]
                    : key;
            if (!string.IsNullOrWhiteSpace(orcaId))
            {
                string exact = Path.Combine(root, ComputeScratchFolderName(orcaId.Trim()), fileName);
                if (IsSafeRegularFile(exact, rootPrefix)) return Path.GetFullPath(exact);
            }
        }

        // Safe fallback across chat-scratch/* (most recently written match)
        string? bestPath = null;
        DateTime bestTime = DateTime.MinValue;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                string folder = Path.GetFileName(dir);
                if (folder.Length != 32) continue;
                string candidate = Path.Combine(dir, fileName);
                if (!IsSafeRegularFile(candidate, rootPrefix)) continue;
                var wt = File.GetLastWriteTimeUtc(candidate);
                if (wt > bestTime)
                {
                    bestTime = wt;
                    bestPath = Path.GetFullPath(candidate);
                }
            }
        }
        catch { }

        return bestPath;
    }

    internal static bool TryParseStandaloneHtmlLinkLine(string rawLine, out string filePath, out string title)
    {
        filePath = "";
        title = "";
        if (string.IsNullOrWhiteSpace(rawLine) || rawLine.Length > 1024) return false;
        string trimmed = rawLine.Trim();

        // Strip optional outer bold/italic wrappers such as **[打开预览](file:///...)**
        while (trimmed.Length > 4)
        {
            if ((trimmed.StartsWith("**", StringComparison.Ordinal) && trimmed.EndsWith("**", StringComparison.Ordinal)) ||
                (trimmed.StartsWith("__", StringComparison.Ordinal) && trimmed.EndsWith("__", StringComparison.Ordinal)))
            {
                trimmed = trimmed[2..^2].Trim();
                continue;
            }
            if ((trimmed.StartsWith('*') && trimmed.EndsWith('*') && !trimmed.StartsWith("**", StringComparison.Ordinal)) ||
                (trimmed.StartsWith('_') && trimmed.EndsWith('_') && !trimmed.StartsWith("__", StringComparison.Ordinal)))
            {
                trimmed = trimmed[1..^1].Trim();
                continue;
            }
            break;
        }

        string target = "";
        if (trimmed.StartsWith('@') && trimmed.Length > 4)
        {
            target = trimmed[1..].Trim().Trim('"');
        }
        else if (trimmed.StartsWith('[') && trimmed.EndsWith(')'))
        {
            var m = MdLinkLineRegex.Match(trimmed);
            if (!m.Success) return false;
            title = m.Groups[1].Value.Trim();
            target = m.Groups[2].Value.Trim().Trim('<', '>');
        }
        else
        {
            return false;
        }

        if (!TryNormalizeLocalHtmlTarget(target, out string resolved)) return false;
        filePath = resolved;
        if (string.IsNullOrWhiteSpace(title))
            title = Path.GetFileName(resolved);
        return true;
    }

    static bool TryNormalizeLocalHtmlTarget(string rawTarget, out string localPath)
    {
        localPath = "";
        if (string.IsNullOrWhiteSpace(rawTarget)) return false;
        string target = rawTarget.Trim().Trim('"', '<', '>');
        int queryOrHash = target.IndexOfAny(['?', '#']);
        if (queryOrHash >= 0) target = target[..queryOrHash];

        if (target.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsFile) return false;
            target = uri.LocalPath;
        }

        bool looksLikeLocal = (target.Length >= 4 && char.IsLetter(target[0]) && target[1] == ':' && (target[2] == '\\' || target[2] == '/'))
            || target.StartsWith('/');
        if (!looksLikeLocal) return false;

        string ext = Path.GetExtension(target).ToLowerInvariant();
        if (ext is not (".html" or ".htm")) return false;
        localPath = target;
        return true;
    }

    internal static bool TryResolveLocalHtmlPath(string? rawPath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        if (!TryNormalizeLocalHtmlTarget(rawPath, out string candidate)) return false;
        try
        {
            if (candidate.StartsWith(@"\\", StringComparison.Ordinal) || candidate.StartsWith("//", StringComparison.Ordinal))
                return false;
            string normalized = Path.GetFullPath(candidate);
            if (normalized.Length < 4 || !char.IsLetter(normalized[0]) || normalized[1] != ':' || normalized[2] != '\\')
                return false;
            if (!File.Exists(normalized)) return false;
            if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
                return false;

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string progFiles86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            bool inSystemDir =
                (!string.IsNullOrEmpty(winDir) && normalized.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(progFiles) && normalized.StartsWith(progFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(progFiles86) && normalized.StartsWith(progFiles86 + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                normalized.Contains(@"\.ssh\", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(@"\.aws\", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(@"\.gnupg\", StringComparison.OrdinalIgnoreCase);
            if (inSystemDir) return false;

            fullPath = normalized;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static (bool Ok, string Html, string FullPath, long Size, string Error) ReadVisualHtml(string? sessionKey, string fileName)
    {
        string? fullPath = null;
        if (IsValidVisualFileName(fileName))
        {
            fullPath = ResolveVisualFilePath(sessionKey, fileName);
            if (string.IsNullOrEmpty(fullPath))
                return (false, "", "", 0, "未找到该交互预览页面（可能已清理）");
        }
        else if (TryResolveLocalHtmlPath(fileName, out string localHtmlPath))
        {
            fullPath = localHtmlPath;
        }
        else
        {
            return (false, "", "", 0, "未找到该网页文件或路径不受支持");
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length <= 0) return (false, "", fullPath, 0, "预览页面内容为空");
            if (info.Length > MaxHtmlBytes)
                return (false, "", fullPath, info.Length, "预览页面超过 1 MB 限制");

            string html = File.ReadAllText(fullPath, Encoding.UTF8);
            string baseDir = Path.GetDirectoryName(fullPath) ?? "";
            if (!string.IsNullOrEmpty(baseDir))
                html = InlineScratchImages(html, baseDir);

            return (true, html, fullPath, info.Length, "");
        }
        catch (Exception ex)
        {
            return (false, "", fullPath, 0, $"读取预览页面失败: {ex.Message}");
        }
    }

    static string InlineScratchImages(string html, string scratchDir)
    {
        string dirPrefix = Path.GetFullPath(scratchDir);
        if (!dirPrefix.EndsWith(Path.DirectorySeparatorChar)) dirPrefix += Path.DirectorySeparatorChar;
        int count = 0;

        return ImgSrcRegex.Replace(html, m =>
        {
            if (count >= MaxInlineImages) return m.Value;
            string src = m.Groups[3].Value.Trim();
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ||
                src.Contains("..", StringComparison.Ordinal))
                return m.Value;

            try
            {
                string candidate = Path.GetFullPath(Path.Combine(scratchDir, src.TrimStart('/', '\\')));
                if (!candidate.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                    return m.Value;
                var info = new FileInfo(candidate);
                if (info.Length <= 0 || info.Length > MaxInlineImageBytes) return m.Value;
                string? mime = info.Extension.ToLowerInvariant() switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    ".gif" => "image/gif",
                    ".svg" => "image/svg+xml",
                    _ => null
                };
                if (mime == null) return m.Value;
                string b64 = Convert.ToBase64String(File.ReadAllBytes(candidate));
                count++;
                return $"{m.Groups[1].Value}{m.Groups[2].Value}data:{mime};base64,{b64}{m.Groups[2].Value}";
            }
            catch
            {
                return m.Value;
            }
        });
    }

    internal static string WriteThemedBrowserPreview(string rawHtml, string fileName, bool dark)
    {
        string dir = Path.Combine(Path.GetTempPath(), "DeskHub-Visuals");
        Directory.CreateDirectory(dir);
        string outPath = Path.Combine(dir, fileName);

        string themeCss = dark
            ? "<style data-deskhub-theme>:root{color-scheme:dark;--background:#0b0b0d;--foreground:#f3f3f5;--card:#151518;--card-foreground:#f3f3f5;--popover:#151518;--popover-foreground:#f3f3f5;--primary:#3b82f6;--primary-foreground:#ffffff;--secondary:#27272c;--secondary-foreground:#60a5fa;--muted:#1e1e22;--muted-foreground:#909098;--accent:#27272c;--accent-foreground:#f3f3f5;--border:#2c2c32;--input:#2c2c32;--ring:#3b82f6;--radius:12px;}body{background:var(--background);color:var(--foreground);padding:20px;max-width:960px;margin:0 auto;}</style>"
            : "<style data-deskhub-theme>:root{color-scheme:light;--background:#f5f8fd;--foreground:#0f172a;--card:#ffffff;--card-foreground:#0f172a;--popover:#ffffff;--popover-foreground:#0f172a;--primary:#1a68ff;--primary-foreground:#ffffff;--secondary:#eaf2ff;--secondary-foreground:#1d4ed8;--muted:#eef3fa;--muted-foreground:#64748b;--accent:#e8f0fc;--accent-foreground:#0f172a;--border:#d8e3f2;--input:#d8e3f2;--ring:#1a68ff;--radius:12px;}body{background:var(--background);color:var(--foreground);padding:20px;max-width:960px;margin:0 auto;}</style>";

        int headClose = rawHtml.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        string wrapped = headClose >= 0
            ? rawHtml.Insert(headClose, themeCss)
            : themeCss + rawHtml;

        File.WriteAllText(outPath, wrapped, Encoding.UTF8);
        return outPath;
    }
}
