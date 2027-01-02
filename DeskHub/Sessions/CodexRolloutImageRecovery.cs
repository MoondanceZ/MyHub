using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace DeskHub.Sessions;

/// <summary>
/// Recovers deleted temporary Codex <c>ImageView</c> screenshots (e.g. UI audit PNGs cleaned up
/// after a run) strictly in memory from the session's Codex rollout JSONL without writing any
/// recovered image files to disk.
/// Only stores lightweight byte offsets (typically a few KB per rollout) in a bounded LRU cache.
/// </summary>
internal static class CodexRolloutImageRecovery
{
    readonly record struct ImageOffset(long LineOffset, int LineLength, int ImageIndex);

    sealed class RolloutIndex
    {
        public required string RolloutPath;
        public required long FileLength;
        public long LastUsedTick;
        public required Dictionary<string, ImageOffset> ByPath;
    }

    const int MaxIndexedRollouts = 6;
    const int MaxPathHints = 2000;
    const int MaxSingleLineBytes = 24 * 1024 * 1024;

    static readonly object CacheLock = new();
    static readonly Dictionary<string, RolloutIndex> IndexCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> PathToRolloutHints = new(StringComparer.OrdinalIgnoreCase);

    static readonly byte[] MarkerImageView = "\"ImageView\""u8.ToArray();
    static readonly byte[] MarkerDataImage = "data:image/"u8.ToArray();

    internal static string NormalizeLookupPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim().Trim('"');
        if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.IsFile)
                    s = uri.LocalPath;
                else
                {
                    s = s["file://".Length..].TrimStart('/');
                    s = Uri.UnescapeDataString(s);
                }
            }
            catch
            {
                s = s["file://".Length..].TrimStart('/');
            }
        }
        else if (s.Contains('%'))
        {
            try { s = Uri.UnescapeDataString(s); } catch { }
        }
        s = s.Replace('/', '\\').Trim();
        // Strip accidental leading slash before Windows drive letter (e.g. "\D:\foo.png")
        if (s.Length >= 4 && s[0] == '\\' && char.IsLetter(s[1]) && s[2] == ':' && s[3] == '\\')
            s = s[1..];
        try
        {
            if (s.Length >= 3 && char.IsLetter(s[0]) && s[1] == ':')
                s = Path.GetFullPath(s);
        }
        catch { }
        return s.ToLowerInvariant();
    }

    internal static void RememberRolloutHints(string? rolloutPath, IReadOnlyList<SessionActivityEntry> items)
    {
        if (string.IsNullOrWhiteSpace(rolloutPath) || items.Count == 0 || !File.Exists(rolloutPath)) return;
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Detail)) continue;
            if (!item.Detail.Contains('@') && !item.Detail.Contains("![", StringComparison.Ordinal)) continue;
            foreach (var rawLine in item.Detail.Split('\n'))
            {
                string? candidate = ExtractLocalImagePathFromLine(rawLine);
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string norm = NormalizeLookupPath(candidate);
                if (norm.Length < 5) continue;
                try
                {
                    if (File.Exists(candidate)) continue;
                }
                catch { }
                if (PathToRolloutHints.Count >= MaxPathHints)
                    PathToRolloutHints.Clear();
                PathToRolloutHints[norm] = rolloutPath;
            }
        }
    }

    static string? ExtractLocalImagePathFromLine(string rawLine)
    {
        string trimmed = rawLine.Trim();
        if (trimmed.Length < 5) return null;
        string? candidate = null;
        if (trimmed[0] == '@')
        {
            candidate = trimmed[1..].Trim().Trim('"');
        }
        else if (trimmed.StartsWith("![", StringComparison.Ordinal) && trimmed.EndsWith(')'))
        {
            int open = trimmed.IndexOf("](", StringComparison.Ordinal);
            if (open > 1 && open + 2 < trimmed.Length - 1)
                candidate = trimmed[(open + 2)..^1].Trim().Trim('<', '>');
        }
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        string lower = candidate.ToLowerInvariant();
        if (!(lower.EndsWith(".png", StringComparison.Ordinal) ||
              lower.EndsWith(".jpg", StringComparison.Ordinal) ||
              lower.EndsWith(".jpeg", StringComparison.Ordinal) ||
              lower.EndsWith(".webp", StringComparison.Ordinal) ||
              lower.EndsWith(".gif", StringComparison.Ordinal) ||
              lower.EndsWith(".bmp", StringComparison.Ordinal)))
            return null;
        return candidate;
    }

    internal static byte[]? TryReadImageBytes(string rawPath, string? rolloutPathHint)
    {
        string normTarget = NormalizeLookupPath(rawPath);
        if (normTarget.Length < 5) return null;

        string? rolloutPath = !string.IsNullOrWhiteSpace(rolloutPathHint) && File.Exists(rolloutPathHint)
            ? rolloutPathHint
            : null;
        if (rolloutPath == null && PathToRolloutHints.TryGetValue(normTarget, out var hinted) && File.Exists(hinted))
            rolloutPath = hinted;

        if (rolloutPath != null)
        {
            byte[]? hit = TryReadFromSpecificRollout(rolloutPath, normTarget);
            if (hit != null) return hit;
        }

        // Fallback: check already-indexed rollouts in RAM (zero extra disk scan)
        List<string> cachedPaths;
        lock (CacheLock) cachedPaths = IndexCache.Keys.ToList();
        foreach (var cp in cachedPaths)
        {
            if (string.Equals(cp, rolloutPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(cp)) continue;
            byte[]? hit = TryReadFromSpecificRollout(cp, normTarget);
            if (hit != null) return hit;
        }
        return null;
    }

    static byte[]? TryReadFromSpecificRollout(string rolloutPath, string normTarget)
    {
        var index = GetOrBuildIndex(rolloutPath);
        if (index == null || !index.ByPath.TryGetValue(normTarget, out var loc))
            return null;
        return ReadImageAtOffset(rolloutPath, loc);
    }

    static RolloutIndex? GetOrBuildIndex(string rolloutPath)
    {
        long fileLen;
        try
        {
            var fi = new FileInfo(rolloutPath);
            if (!fi.Exists || fi.Length <= 0) return null;
            fileLen = fi.Length;
        }
        catch { return null; }

        lock (CacheLock)
        {
            if (IndexCache.TryGetValue(rolloutPath, out var existing) && existing.FileLength == fileLen)
            {
                existing.LastUsedTick = Environment.TickCount64;
                return existing;
            }
        }

        var built = BuildIndex(rolloutPath, fileLen);
        if (built == null) return null;

        lock (CacheLock)
        {
            if (IndexCache.Count >= MaxIndexedRollouts && !IndexCache.ContainsKey(rolloutPath))
            {
                string? oldestKey = null;
                long oldestTick = long.MaxValue;
                foreach (var kv in IndexCache)
                {
                    if (kv.Value.LastUsedTick < oldestTick)
                    {
                        oldestTick = kv.Value.LastUsedTick;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey != null) IndexCache.Remove(oldestKey);
            }
            IndexCache[rolloutPath] = built;
        }
        return built;
    }

    static RolloutIndex? BuildIndex(string rolloutPath, long expectedLen)
    {
        try
        {
            var map = new Dictionary<string, ImageOffset>(StringComparer.OrdinalIgnoreCase);
            var pendingViews = new List<string>();

            using var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
            byte[] readBuf = new byte[65536];
            using var lineBuf = new MemoryStream(8192);
            long lineStartOffset = 0;
            long fileOffset = 0;

            void ProcessLine(ReadOnlySpan<byte> lineSpan, long startOff)
            {
                if (lineSpan.Length < 20) return;
                // Trim trailing CR
                if (lineSpan[^1] == (byte)'\r') lineSpan = lineSpan[..^1];
                if (lineSpan.Length < 20) return;

                bool hasImageView = lineSpan.IndexOf(MarkerImageView) >= 0;
                bool hasDataImage = !hasImageView && pendingViews.Count > 0 && lineSpan.IndexOf(MarkerDataImage) >= 0;
                if (!hasImageView && !hasDataImage) return;

                try
                {
                    using var doc = JsonDocument.Parse(lineSpan.ToArray());
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var tEl) || tEl.ValueKind != JsonValueKind.String) return;
                    string? type = tEl.GetString();
                    if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return;
                    string? ptype = payload.TryGetProperty("type", out var ptEl) && ptEl.ValueKind == JsonValueKind.String ? ptEl.GetString() : null;

                    if (hasImageView && type == "event_msg" && ptype == "item_completed")
                    {
                        if (payload.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object &&
                            item.TryGetProperty("type", out var itEl) && string.Equals(itEl.GetString(), "ImageView", StringComparison.Ordinal) &&
                            item.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
                        {
                            string norm = NormalizeLookupPath(pathEl.GetString());
                            if (norm.Length >= 5) pendingViews.Add(norm);
                        }
                        return;
                    }

                    if (hasDataImage && type == "response_item")
                    {
                        int imgCount = 0;
                        if (ptype is "custom_tool_call_output" or "function_call_output" &&
                            payload.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.Array)
                        {
                            imgCount = CountDataImageItems(outEl);
                        }
                        else if (ptype == "message" &&
                                 payload.TryGetProperty("role", out var roleEl) &&
                                 string.Equals(roleEl.GetString(), "user", StringComparison.Ordinal) &&
                                 payload.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.Array)
                        {
                            imgCount = CountDataImageItems(contentEl);
                        }

                        if (imgCount > 0 && pendingViews.Count > 0)
                        {
                            int pairCount = Math.Min(imgCount, pendingViews.Count);
                            for (int i = 0; i < pairCount; i++)
                                map[pendingViews[i]] = new ImageOffset(startOff, lineSpan.Length, i);
                            pendingViews.Clear();
                        }
                    }
                }
                catch { }
            }

            int n;
            bool skipOversizedLine = false;
            while ((n = fs.Read(readBuf, 0, readBuf.Length)) > 0)
            {
                int segStart = 0;
                for (int i = 0; i < n; i++)
                {
                    if (readBuf[i] == (byte)'\n')
                    {
                        int segLen = i - segStart;
                        if (!skipOversizedLine)
                        {
                            if (lineBuf.Length == 0)
                            {
                                ProcessLine(readBuf.AsSpan(segStart, segLen), lineStartOffset);
                            }
                            else
                            {
                                if (lineBuf.Length + segLen <= MaxSingleLineBytes)
                                {
                                    lineBuf.Write(readBuf, segStart, segLen);
                                    ProcessLine(lineBuf.GetBuffer().AsSpan(0, (int)lineBuf.Length), lineStartOffset);
                                }
                                lineBuf.SetLength(0);
                            }
                        }
                        else
                        {
                            lineBuf.SetLength(0);
                            skipOversizedLine = false;
                        }
                        segStart = i + 1;
                        lineStartOffset = fileOffset + i + 1;
                    }
                }
                if (segStart < n && !skipOversizedLine)
                {
                    int rem = n - segStart;
                    if (lineBuf.Length + rem <= MaxSingleLineBytes)
                        lineBuf.Write(readBuf, segStart, rem);
                    else
                    {
                        lineBuf.SetLength(0);
                        skipOversizedLine = true;
                    }
                }
                fileOffset += n;
            }
            if (!skipOversizedLine && lineBuf.Length > 0)
                ProcessLine(lineBuf.GetBuffer().AsSpan(0, (int)lineBuf.Length), lineStartOffset);

            return new RolloutIndex
            {
                RolloutPath = rolloutPath,
                FileLength = expectedLen,
                LastUsedTick = Environment.TickCount64,
                ByPath = map
            };
        }
        catch { return null; }
    }

    static int CountDataImageItems(JsonElement arrayEl)
    {
        int count = 0;
        foreach (var el in arrayEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (el.TryGetProperty("type", out var tEl) &&
                string.Equals(tEl.GetString(), "input_image", StringComparison.Ordinal) &&
                el.TryGetProperty("image_url", out var urlEl) &&
                urlEl.ValueKind == JsonValueKind.String &&
                (urlEl.GetString()?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                count++;
            }
        }
        return count;
    }

    static byte[]? ReadImageAtOffset(string rolloutPath, ImageOffset loc)
    {
        if (loc.LineOffset < 0 || loc.LineLength <= 0 || loc.LineLength > MaxSingleLineBytes) return null;
        try
        {
            byte[] buf = new byte[loc.LineLength];
            using (var fs = new FileStream(rolloutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (loc.LineOffset + loc.LineLength > fs.Length) return null;
                fs.Seek(loc.LineOffset, SeekOrigin.Begin);
                int read = 0;
                while (read < buf.Length)
                {
                    int r = fs.Read(buf, read, buf.Length - read);
                    if (r <= 0) break;
                    read += r;
                }
                if (read < buf.Length) return null;
            }

            using var doc = JsonDocument.Parse(buf);
            var root = doc.RootElement;
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return null;
            JsonElement arr;
            if (payload.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.Array)
                arr = outEl;
            else if (payload.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.Array)
                arr = contentEl;
            else
                return null;

            int seen = 0;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!el.TryGetProperty("type", out var tEl) || !string.Equals(tEl.GetString(), "input_image", StringComparison.Ordinal))
                    continue;
                if (!el.TryGetProperty("image_url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
                    continue;
                string? dataUri = urlEl.GetString();
                if (string.IsNullOrEmpty(dataUri) || !dataUri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen == loc.ImageIndex)
                {
                    int comma = dataUri.IndexOf(',');
                    if (comma < 0 || comma + 1 >= dataUri.Length) return null;
                    string b64 = dataUri[(comma + 1)..].Trim();
                    if (b64.Length > 14 * 1024 * 1024) return null;
                    byte[] raw = Convert.FromBase64String(b64);
                    return raw.Length >= 8 ? raw : null;
                }
                seen++;
            }
            return null;
        }
        catch { return null; }
    }

    internal static void ClearCacheForTest()
    {
        lock (CacheLock) IndexCache.Clear();
        PathToRolloutHints.Clear();
    }
}
