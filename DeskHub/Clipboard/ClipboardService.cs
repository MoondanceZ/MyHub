using System.Text;
using DeskHub.Mobile;

namespace DeskHub.Clipboard;

internal sealed class ClipboardService : IDisposable
{
    readonly object gate = new();
    readonly SemaphoreSlim saveGate = new(1, 1);
    readonly Action<Action> post;
    readonly bool testing;
    readonly string? settingsPathOverride;
    readonly List<ClipboardEntry> entries = [];
    long version = 1;
    ClipboardSettings settings;
    ClipboardNativeHost? nativeHost;
    Timer? debounceTimer;
    bool disposed;
    bool hotkeyActive;
    string? hotkeyError;
    uint lastProcessedSeq;
    uint suppressedSeq;
    string? suppressedHash;
    long suppressedUntilMs;
    long suspendCaptureUntilMs;

    internal event Action? Changed;
    internal event Action? HotkeyTriggered;
    internal event Action<string>? PcTextCaptured;
    internal event Action<byte[]>? PcImageCaptured;

    internal ClipboardService(
        Action<Action> post,
        bool testing,
        string? storageDirOverride = null,
        string? settingsPathOverride = null)
    {
        this.post = post;
        this.testing = testing;
        this.settingsPathOverride = settingsPathOverride;

        settings = ClipboardStore.LoadSettings(testing, settingsPathOverride);
        if (!string.IsNullOrWhiteSpace(storageDirOverride))
            settings.StorageDirectory = storageDirOverride;

        if (!testing || !string.IsNullOrWhiteSpace(storageDirOverride))
        {
            var loaded = ClipboardStore.LoadHistory(settings.StorageDirectory, settings.MaxItems, settingsPathOverride);
            entries.AddRange(loaded);
        }

        if (!testing)
        {
            PcControlService.ClipboardCaptureSuppressor = SuppressTemporarily;
            lastProcessedSeq = PcControlService.ClipboardSequence();

            // Record current OS clipboard snapshot on startup if enabled and not already top item.
            if (settings.Enabled)
            {
                var (initText, _, _, _, _) = PcControlService.ReadClipboardDetailed();
                if (ClipboardStore.IsAcceptedText(initText))
                {
                    UpsertTextInternal(initText!, "pc", "", out _, persist: true, notify: false);
                }
            }

            nativeHost = new ClipboardNativeHost();
            nativeHost.ClipboardUpdated += ScheduleClipboardRead;
            nativeHost.HotkeyPressed += () => post(() => HotkeyTriggered?.Invoke());
            nativeHost.Start();
            ApplyHotkeyLocked();
        }
    }

    internal ClipboardSettings CurrentSettings
    {
        get { lock (gate) return settings.Clone(); }
    }

    internal long Version => Volatile.Read(ref version);

    internal ClipboardEntry[] Entries
    {
        get { lock (gate) return [.. entries.Select(e => e.Clone())]; }
    }

    internal int TotalCount { get { lock (gate) return entries.Count; } }
    internal int PinnedCount { get { lock (gate) return entries.Count(e => e.IsPinned); } }
    internal bool Enabled { get { lock (gate) return settings.Enabled; } }
    internal bool HotkeyActive { get { lock (gate) return hotkeyActive; } }
    internal string? HotkeyError { get { lock (gate) return hotkeyError; } }
    internal string StorageDirectory { get { lock (gate) return settings.StorageDirectory; } }

    internal string? ResolveEntryImagePath(ClipboardEntry entry)
    {
        string dir;
        lock (gate) dir = settings.StorageDirectory;
        return ClipboardStore.ResolveImagePath(dir, entry.ImagePath);
    }

    internal void SuppressTemporarily(int milliseconds)
    {
        long until = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Math.Max(200, milliseconds);
        lock (gate)
        {
            if (until > suspendCaptureUntilMs) suspendCaptureUntilMs = until;
        }
    }

    internal void SetEnabled(bool enabled)
    {
        ClipboardSettings snapshot;
        lock (gate)
        {
            if (settings.Enabled == enabled) return;
            settings.Enabled = enabled;
            snapshot = settings.Clone();
        }
        if (!testing || settingsPathOverride != null)
            ClipboardStore.SaveSettings(snapshot, settingsPathOverride);
        NotifyChanged();
    }

    internal (bool Ok, string? Error) UpdateSettings(ClipboardSettings next)
    {
        var normalized = ClipboardSettings.Normalize(next);
        string oldDir;
        List<ClipboardEntry> entrySnapshot;
        lock (gate)
        {
            oldDir = settings.StorageDirectory;
            entrySnapshot = [.. entries];
        }

        bool dirChanged = !string.Equals(
            Path.GetFullPath(oldDir).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(normalized.StorageDirectory).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

        if (dirChanged)
        {
            try
            {
                ClipboardStore.MigrateStorageDirectory(oldDir, normalized.StorageDirectory, entrySnapshot);
            }
            catch (Exception ex)
            {
                return (false, $"存储目录迁移失败：{ex.Message}");
            }
        }

        ClipboardSettings savedSettings;
        string? hkErr;
        lock (gate)
        {
            settings = normalized;
            var trimmed = ClipboardStore.NormalizeAndTrim(entries, settings.MaxItems);
            entries.Clear();
            entries.AddRange(trimmed);
            Interlocked.Increment(ref version);
            ApplyHotkeyLocked();
            savedSettings = settings.Clone();
            hkErr = hotkeyError;
        }

        if (!testing || settingsPathOverride != null)
            ClipboardStore.SaveSettings(savedSettings, settingsPathOverride);

        PersistAsync(cleanupOrphans: true);
        NotifyChanged();
        return (true, hkErr);
    }

    internal bool CopyEntry(string id)
    {
        ClipboardEntry? entry;
        string storageDir;
        lock (gate)
        {
            entry = entries.FirstOrDefault(e => e.Id == id);
            storageDir = settings.StorageDirectory;
        }
        if (entry == null) return false;

        if (!testing)
        {
            if (entry.IsImage)
            {
                string? fullPath = ClipboardStore.ResolveImagePath(storageDir, entry.ImagePath);
                if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return false;
                byte[] pngBytes;
                try { pngBytes = File.ReadAllBytes(fullPath); }
                catch { return false; }

                bool ok = WriteWithSuppression(
                    entry.ContentHash,
                    () => PcControlService.WriteClipboardImage(pngBytes, fullPath));
                if (!ok) return false;
            }
            else
            {
                bool ok = WriteWithSuppression(
                    entry.ContentHash,
                    () => PcControlService.WriteClipboardText(entry.Text, autoPaste: false));
                if (!ok) return false;
            }
        }

        lock (gate)
        {
            var target = entries.FirstOrDefault(e => e.Id == id);
            if (target != null)
            {
                target.LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SortLocked();
                Interlocked.Increment(ref version);
            }
        }

        PersistAsync(cleanupOrphans: false);
        NotifyChanged();
        return true;
    }

    internal bool CopyImageBytes(byte[] pngBytes, string? sourcePath = null)
    {
        if (pngBytes is not { Length: > 0 and <= ClipboardStore.MaxImageBytes }) return false;

        string hash = ClipboardStore.ComputeBytesHash(pngBytes);
        if (!testing)
        {
            bool ok = WriteWithSuppression(
                hash,
                () => PcControlService.WriteClipboardImage(pngBytes, sourcePath));
            if (!ok) return false;
        }

        bool enabled;
        bool saveImages;
        lock (gate)
        {
            enabled = settings.Enabled;
            saveImages = settings.SaveImages;
        }
        if (enabled && saveImages)
        {
            UpsertImageInternal(pngBytes, 0, 0, "pc", "", out _, persist: true, notify: true);
        }
        return true;
    }

    internal bool TogglePin(string id)
    {
        lock (gate)
        {
            var target = entries.FirstOrDefault(e => e.Id == id);
            if (target == null) return false;
            target.IsPinned = !target.IsPinned;
            SortLocked();
            Interlocked.Increment(ref version);
        }
        PersistAsync(cleanupOrphans: false);
        NotifyChanged();
        return true;
    }

    internal bool DeleteEntry(string id)
    {
        bool removed;
        lock (gate)
        {
            removed = entries.RemoveAll(e => e.Id == id) > 0;
            if (removed) Interlocked.Increment(ref version);
        }
        if (!removed) return false;
        PersistAsync(cleanupOrphans: true);
        NotifyChanged();
        return true;
    }

    internal int ClearUnpinned()
    {
        int removed;
        lock (gate)
        {
            removed = entries.RemoveAll(e => !e.IsPinned);
            if (removed > 0) Interlocked.Increment(ref version);
        }
        if (removed == 0) return 0;
        PersistAsync(cleanupOrphans: true);
        NotifyChanged();
        return removed;
    }

    internal ClipboardEntry? CaptureText(string text, string source = "pc", string deviceName = "")
    {
        if (!ClipboardStore.IsAcceptedText(text)) return null;
        if (!UpsertTextInternal(text, source, deviceName, out var entry, persist: true, notify: true))
            return null;
        return entry?.Clone();
    }

    internal ClipboardEntry? CaptureImage(byte[] pngBytes, int width = 0, int height = 0, string source = "pc", string deviceName = "")
    {
        if (pngBytes.Length is <= 0 or > ClipboardStore.MaxImageBytes) return null;
        if (!UpsertImageInternal(pngBytes, width, height, source, deviceName, out var entry, persist: true, notify: true))
            return null;
        return entry?.Clone();
    }

    internal bool RecordFromPhone(string text, string deviceName, bool autoPaste)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string hash = ClipboardStore.ComputeTextHash(text);

        if (!testing)
        {
            WriteWithSuppression(hash, () => PcControlService.WriteClipboardText(text, autoPaste));
        }

        bool enabled;
        lock (gate) enabled = settings.Enabled;
        if (enabled && ClipboardStore.IsAcceptedText(text))
        {
            UpsertTextInternal(text, "phone", deviceName, out _, persist: true, notify: true);
        }
        return true;
    }

    internal bool WritePcTextFromHub(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string hash = ClipboardStore.ComputeTextHash(text);
        if (!testing)
        {
            WriteWithSuppression(hash, () => PcControlService.WriteClipboardText(text, autoPaste: false));
        }

        bool enabled;
        lock (gate) enabled = settings.Enabled;
        if (enabled && ClipboardStore.IsAcceptedText(text))
        {
            UpsertTextInternal(text, "pc", "", out _, persist: true, notify: true);
        }
        return true;
    }

    bool WriteWithSuppression(string contentHash, Func<bool> writer)
    {
        bool ok;
        uint seq;
        lock (PcControlService.ClipLock)
        {
            ok = writer();
            seq = PcControlService.ClipboardSequence();
            lock (gate)
            {
                suppressedSeq = seq;
                lastProcessedSeq = seq;
                suppressedHash = contentHash;
                suppressedUntilMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1500;
            }
        }
        return ok;
    }

    void ScheduleClipboardRead()
    {
        if (disposed || testing) return;
        lock (gate)
        {
            if (debounceTimer == null)
                debounceTimer = new Timer(_ => HandleOsClipboardChanged(), null, 45, Timeout.Infinite);
            else
                debounceTimer.Change(45, Timeout.Infinite);
        }
    }

    void HandleOsClipboardChanged()
    {
        if (disposed || testing) return;
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            uint seq = PcControlService.ClipboardSequence();
            bool saveImages;
            bool recordEnabled;
            lock (gate)
            {
                if (now < suspendCaptureUntilMs)
                {
                    lastProcessedSeq = seq;
                    return;
                }
                if (seq != 0 && (seq == lastProcessedSeq || seq == suppressedSeq))
                    return;
                lastProcessedSeq = seq;
                saveImages = settings.SaveImages;
                recordEnabled = settings.Enabled;
            }

            var (text, png, imgW, imgH, _) = PcControlService.ReadClipboardDetailed();
            if (ClipboardStore.IsAcceptedText(text))
            {
                string hash = ClipboardStore.ComputeTextHash(text!);
                if (IsSuppressedHash(hash, now)) return;

                if (recordEnabled)
                {
                    UpsertTextInternal(text!, "pc", "", out _, persist: true, notify: true);
                }
                try { PcTextCaptured?.Invoke(text!); } catch { }
            }
            else if (png is { Length: > 0 and <= ClipboardStore.MaxImageBytes })
            {
                string hash = ClipboardStore.ComputeBytesHash(png);
                if (IsSuppressedHash(hash, now)) return;

                if (recordEnabled && saveImages)
                {
                    UpsertImageInternal(png, imgW, imgH, "pc", "", out _, persist: true, notify: true);
                }
                try { PcImageCaptured?.Invoke(png); } catch { }
            }
        }
        catch { }
    }

    bool IsSuppressedHash(string hash, long nowMs)
    {
        lock (gate)
        {
            if (suppressedHash != null && nowMs <= suppressedUntilMs &&
                string.Equals(suppressedHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                suppressedHash = null;
                return true;
            }
            return false;
        }
    }

    bool UpsertTextInternal(string text, string source, string deviceName, out ClipboardEntry? result, bool persist, bool notify)
    {
        string hash = ClipboardStore.ComputeTextHash(text);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool trimmedAny = false;
        lock (gate)
        {
            var existing = entries.FirstOrDefault(e => string.Equals(e.ContentHash, hash, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.LastSeenAt = now;
                if (!string.IsNullOrEmpty(source)) existing.Source = source;
                if (!string.IsNullOrEmpty(deviceName)) existing.DeviceName = deviceName;
                result = existing;
            }
            else
            {
                var item = new ClipboardEntry
                {
                    Kind = "text",
                    Text = text,
                    Preview = ClipboardStore.BuildTextPreview(text),
                    ContentHash = hash,
                    Source = source,
                    DeviceName = deviceName,
                    SizeBytes = Encoding.UTF8.GetByteCount(text),
                    CreatedAt = now,
                    LastSeenAt = now
                };
                entries.Add(item);
                result = item;
            }

            trimmedAny = SortAndTrimLocked();
            Interlocked.Increment(ref version);
        }

        if (persist) PersistAsync(cleanupOrphans: trimmedAny);
        if (notify) NotifyChanged();
        return true;
    }

    bool UpsertImageInternal(byte[] pngBytes, int width, int height, string source, string deviceName, out ClipboardEntry? result, bool persist, bool notify)
    {
        string hash = ClipboardStore.ComputeBytesHash(pngBytes);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string storageDir;
        bool existingFound;
        lock (gate)
        {
            storageDir = settings.StorageDirectory;
            var existing = entries.FirstOrDefault(e => string.Equals(e.ContentHash, hash, StringComparison.OrdinalIgnoreCase));
            existingFound = existing != null;
            if (existing != null)
            {
                existing.LastSeenAt = now;
                if (width > 0 && existing.ImageWidth == 0) existing.ImageWidth = width;
                if (height > 0 && existing.ImageHeight == 0) existing.ImageHeight = height;
                result = existing;
                SortLocked();
                Interlocked.Increment(ref version);
            }
            else
            {
                result = null;
            }
        }

        bool trimmedAny = false;
        if (!existingFound)
        {
            string? relPath = null;
            if (!testing || !string.IsNullOrWhiteSpace(storageDir))
            {
                try
                {
                    relPath = ClipboardStore.SaveImageFile(storageDir, pngBytes, hash);
                    if (width <= 0 || height <= 0)
                    {
                        var full = ClipboardStore.ResolveImagePath(storageDir, relPath);
                        if (full != null) (width, height) = ClipboardStore.TryReadPngDimensions(full);
                    }
                }
                catch
                {
                    result = null;
                    return false;
                }
            }

            string fileName = Path.GetFileName(relPath ?? $"clip-{now}.png");
            var item = new ClipboardEntry
            {
                Kind = "image",
                Text = fileName,
                Preview = fileName,
                ContentHash = hash,
                Source = source,
                DeviceName = deviceName,
                ImagePath = relPath,
                ImageWidth = width,
                ImageHeight = height,
                SizeBytes = pngBytes.LongLength,
                CreatedAt = now,
                LastSeenAt = now
            };

            lock (gate)
            {
                entries.Add(item);
                result = item;
                trimmedAny = SortAndTrimLocked();
                Interlocked.Increment(ref version);
            }
        }

        if (persist) PersistAsync(cleanupOrphans: trimmedAny);
        if (notify) NotifyChanged();
        return true;
    }

    void SortLocked()
    {
        entries.Sort((a, b) =>
        {
            int pinCmp = b.IsPinned.CompareTo(a.IsPinned);
            return pinCmp != 0 ? pinCmp : b.LastSeenAt.CompareTo(a.LastSeenAt);
        });
    }

    bool SortAndTrimLocked()
    {
        SortLocked();
        int before = entries.Count;
        var pinned = entries.Where(e => e.IsPinned).ToList();
        int unpinnedCap = Math.Max(0, settings.MaxItems - pinned.Count);
        var kept = pinned.Concat(entries.Where(e => !e.IsPinned).Take(unpinnedCap)).ToList();
        entries.Clear();
        entries.AddRange(kept);
        return entries.Count < before;
    }

    void ApplyHotkeyLocked()
    {
        if (testing || nativeHost == null)
        {
            hotkeyActive = settings.HotkeyEnabled;
            hotkeyError = null;
            return;
        }

        if (!settings.HotkeyEnabled)
        {
            nativeHost.SetHotkey(null, enabled: false);
            hotkeyActive = false;
            hotkeyError = null;
            return;
        }

        bool ok = nativeHost.SetHotkey(settings.Hotkey, enabled: true);
        hotkeyActive = ok;
        hotkeyError = ok ? null : $"快捷键 {settings.Hotkey} 注册失败，可能已被其他程序占用";
    }

    void PersistAsync(bool cleanupOrphans)
    {
        if (testing && string.IsNullOrWhiteSpace(settingsPathOverride) && settings.StorageDirectory == ClipboardSettings.DefaultStorageDirectory)
            return;

        List<ClipboardEntry> snapshot;
        string dir;
        int maxItems;
        lock (gate)
        {
            snapshot = [.. entries.Select(e => e.Clone())];
            dir = settings.StorageDirectory;
            maxItems = settings.MaxItems;
        }

        if (testing)
        {
            // Synchronous save in test mode for deterministic assertions.
            try
            {
                ClipboardStore.SaveHistory(dir, snapshot, maxItems, settingsPathOverride);
                if (cleanupOrphans) ClipboardStore.CleanupOrphanImages(dir, snapshot);
            }
            catch { }
            return;
        }

        _ = Task.Run(async () =>
        {
            await saveGate.WaitAsync();
            try
            {
                ClipboardStore.SaveHistory(dir, snapshot, maxItems, settingsPathOverride);
                if (cleanupOrphans) ClipboardStore.CleanupOrphanImages(dir, snapshot);
            }
            catch { }
            finally { saveGate.Release(); }
        });
    }

    void NotifyChanged()
    {
        if (disposed) return;
        post(() => Changed?.Invoke());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!testing) PcControlService.ClipboardCaptureSuppressor = null;
        debounceTimer?.Dispose();
        debounceTimer = null;
        nativeHost?.Dispose();
        nativeHost = null;
        saveGate.Dispose();
    }
}
