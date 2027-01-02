using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskHub.Storage;

namespace DeskHub.Clipboard;

internal static class ClipboardStore
{
    const string SettingsKey = "clipboard_settings";
    const string HistoryKey = "clipboard_history";

    internal const int MaxTextLength = 100_000;
    internal const int MaxImageBytes = 20 * 1024 * 1024;

    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "clipboard_settings.json");

    internal static string HistoryPath(string storageDir) => Path.Combine(storageDir, "history.json");
    internal static string ImagesDir(string storageDir) => Path.Combine(storageDir, "images");

    internal static string? ResolveOverrideDbPath(string? settingsPathOverride)
    {
        if (string.IsNullOrWhiteSpace(settingsPathOverride)) return null;
        string dir = Path.GetDirectoryName(settingsPathOverride) ?? "";
        return Path.Combine(dir, "deskhub.db");
    }

    static T WithStoreDb<T>(string? settingsPathOverride, Func<DeskHubDb, T> action)
    {
        string? customDb = ResolveOverrideDbPath(settingsPathOverride);
        if (customDb == null) return action(DeskHubDb.Default);
        using var db = new DeskHubDb(customDb);
        return action(db);
    }

    internal static string? ResolveImagePath(string storageDir, string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        if (Path.IsPathRooted(imagePath)) return imagePath;
        return Path.Combine(storageDir, imagePath.Replace('/', Path.DirectorySeparatorChar));
    }

    internal static string ComputeTextHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string ComputeBytesHash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    internal static string BuildTextPreview(string text)
    {
        var single = text.Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= 200 ? single : single[..200] + "…";
    }

    internal static bool IsAcceptedText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= MaxTextLength;

    internal static ClipboardSettings LoadSettings(bool testing, string? settingsPathOverride = null)
    {
        if (testing && settingsPathOverride == null) return new ClipboardSettings();
        string legacyPath = settingsPathOverride ?? SettingsPath;
        try
        {
            var (found, loaded, _) = WithStoreDb(settingsPathOverride, db =>
                db.LoadOrMigrateJson(SettingsKey, legacyPath, ClipboardJsonContext.Default.ClipboardSettings));
            return found ? ClipboardSettings.Normalize(loaded) : new ClipboardSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ClipboardSettings();
        }
    }

    internal static void SaveSettings(ClipboardSettings settings, string? settingsPathOverride = null)
    {
        try
        {
            var normalized = ClipboardSettings.Normalize(settings);
            WithStoreDb(settingsPathOverride, db =>
            {
                db.SaveJson(SettingsKey, normalized, ClipboardJsonContext.Default.ClipboardSettings);
                return 0;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static List<ClipboardEntry> LoadHistory(string storageDir, int maxItems, string? settingsPathOverride = null)
    {
        string legacyPath = HistoryPath(storageDir);
        try
        {
            var (found, list, _) = WithStoreDb(settingsPathOverride, db =>
                db.LoadOrMigrateJson(HistoryKey, legacyPath, ClipboardJsonContext.Default.ListClipboardEntry));
            return found ? NormalizeAndTrim(list ?? [], maxItems) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static void SaveHistory(string storageDir, IReadOnlyCollection<ClipboardEntry> items, int maxItems, string? settingsPathOverride = null)
    {
        Directory.CreateDirectory(storageDir);
        var normalized = NormalizeAndTrim(items, maxItems);
        WithStoreDb(settingsPathOverride, db =>
        {
            db.SaveJson(HistoryKey, normalized, ClipboardJsonContext.Default.ListClipboardEntry);
            return 0;
        });
    }

    internal static List<ClipboardEntry> NormalizeAndTrim(IReadOnlyCollection<ClipboardEntry> items, int maxItems)
    {
        var deduped = items
            .Where(i => !string.IsNullOrWhiteSpace(i.ContentHash) && (!i.IsText || !string.IsNullOrWhiteSpace(i.Text)))
            .GroupBy(i => i.ContentHash, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g.OrderByDescending(x => x.LastSeenAt).First();
                if (g.Any(x => x.IsPinned)) latest.IsPinned = true;
                return latest;
            })
            .OrderByDescending(i => i.IsPinned)
            .ThenByDescending(i => i.LastSeenAt)
            .ToList();

        var pinned = deduped.Where(i => i.IsPinned).ToList();
        int unpinnedCap = Math.Max(0, maxItems - pinned.Count);
        return [.. pinned, .. deduped.Where(i => !i.IsPinned).Take(unpinnedCap)];
    }

    internal static string SaveImageFile(string storageDir, byte[] pngBytes, string hash)
    {
        string dir = ImagesDir(storageDir);
        Directory.CreateDirectory(dir);
        string shortHash = hash.Length >= 8 ? hash[..8].ToLowerInvariant() : hash.ToLowerInvariant();
        string fileName = $"{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}-{shortHash}.png";
        string fullPath = Path.Combine(dir, fileName);
        if (!File.Exists(fullPath))
        {
            string tmp = fullPath + ".tmp";
            File.WriteAllBytes(tmp, pngBytes);
            File.Move(tmp, fullPath, overwrite: true);
        }
        return "images/" + fileName;
    }

    internal static void CleanupOrphanImages(string storageDir, IReadOnlyCollection<ClipboardEntry> activeEntries)
    {
        try
        {
            string imgDir = ImagesDir(storageDir);
            if (!Directory.Exists(imgDir)) return;
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in activeEntries)
            {
                if (!item.IsImage) continue;
                var resolved = ResolveImagePath(storageDir, item.ImagePath);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    try { referenced.Add(Path.GetFullPath(resolved)); } catch { }
                }
            }

            foreach (var file in Directory.EnumerateFiles(imgDir, "*.png"))
            {
                string full;
                try { full = Path.GetFullPath(file); } catch { continue; }
                if (!referenced.Contains(full))
                {
                    try { File.Delete(full); } catch { }
                }
            }
        }
        catch { }
    }

    internal static void MigrateStorageDirectory(string oldDir, string newDir, IReadOnlyCollection<ClipboardEntry> entries)
    {
        string src = Path.GetFullPath(Environment.ExpandEnvironmentVariables(oldDir)).TrimEnd(Path.DirectorySeparatorChar);
        string dst = Path.GetFullPath(Environment.ExpandEnvironmentVariables(newDir)).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase)) return;

        Directory.CreateDirectory(dst);

        string oldHistory = HistoryPath(src);
        if (File.Exists(oldHistory))
        {
            DeskHubDb.BackupLegacyFile(oldHistory);
        }

        string oldImages = ImagesDir(src);
        string newImages = ImagesDir(dst);
        if (Directory.Exists(oldImages))
        {
            Directory.CreateDirectory(newImages);
            foreach (var imgFile in Directory.EnumerateFiles(oldImages))
            {
                string target = Path.Combine(newImages, Path.GetFileName(imgFile));
                CopyFileSafe(imgFile, target);
            }
        }

        foreach (var entry in entries)
        {
            if (!entry.IsImage || string.IsNullOrWhiteSpace(entry.ImagePath)) continue;
            string? resolved = ResolveImagePath(src, entry.ImagePath);
            string fileName = Path.GetFileName(resolved ?? entry.ImagePath);
            if (string.IsNullOrWhiteSpace(fileName)) continue;
            string dstImg = Path.Combine(newImages, fileName);
            if (!File.Exists(dstImg) && resolved != null && File.Exists(resolved))
            {
                Directory.CreateDirectory(newImages);
                CopyFileSafe(resolved, dstImg);
            }
            if (File.Exists(dstImg))
            {
                entry.ImagePath = "images/" + fileName;
            }
        }
    }

    internal static (int Width, int Height) TryReadPngDimensions(string filePath)
    {
        try
        {
            Span<byte> hdr = stackalloc byte[24];
            using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(hdr) < 24) return (0, 0);
            if (hdr[0] != 137 || hdr[1] != 80 || hdr[2] != 78 || hdr[3] != 71) return (0, 0);
            int w = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(16, 4));
            int h = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(20, 4));
            return (w > 0 && h > 0) ? (w, h) : (0, 0);
        }
        catch
        {
            return (0, 0);
        }
    }

    static void CopyFileSafe(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string tmp = target + ".tmp";
        using (var src = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = File.Create(tmp))
        {
            src.CopyTo(dst);
        }
        File.Move(tmp, target, overwrite: true);
    }
}
