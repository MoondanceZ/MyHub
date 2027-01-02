using System.Text.Json;
using DeskHub.Clipboard;
using DeskHub.Mobile;

static class ClipboardChecks
{
    public static void Run(Action<bool, string> assert)
    {
        // 1. Hotkey parser & normalization
        assert(ClipboardHotkey.Normalize("alt + c") == "Alt+C", "Normalize Alt+C");
        assert(ClipboardHotkey.Normalize("shift+ctrl+v") == "Ctrl+Shift+V", "Canonical modifier ordering Ctrl+Shift+V");
        assert(ClipboardHotkey.Normalize("win+f12") == "Win+F12", "Support Win+F12 hotkey");
        assert(ClipboardHotkey.Normalize("C") == null && ClipboardHotkey.Normalize("Ctrl+") == null && ClipboardHotkey.Normalize("") == null,
            "Reject incomplete or modifier-less hotkeys");

        // 2. PNG <-> Win32 CF_DIB pixel round-trip
        var bgra = new byte[4 * 3 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = 0x33; // B
            bgra[i + 1] = 0x88; // G
            bgra[i + 2] = 0xEE; // R
            bgra[i + 3] = 0xFF; // A
        }
        var samplePng = PcControlService.EncodeBgraToPng(bgra, 4, 3);
        var dib = PcControlService.BuildDibFromPng(samplePng);
        assert(dib != null && dib.Length == 40 + 4 * 3 * 4, "Encode PNG into 32-bit bottom-up CF_DIB");
        var roundTripPng = PcControlService.TryConvertDibToPng(dib!);
        assert(roundTripPng != null && roundTripPng.Length > 24, "Decode CF_DIB back to PNG");

        var root = Directory.CreateTempSubdirectory("DeskHubClipCheck-");
        try
        {
            string dirA = Path.Combine(root.FullName, "storeA");
            string dirB = Path.Combine(root.FullName, "storeB");
            string settingsPath = Path.Combine(root.FullName, "clipboard_settings.json");

            // 3. Capture, dedup, pin, max-items trim (protecting pinned), orphan image cleanup
            using (var svc = new ClipboardService(a => a(), testing: true, storageDirOverride: dirA, settingsPathOverride: settingsPath))
            {
                var t1 = svc.CaptureText("第一条剪贴板文本");
                var t2 = svc.CaptureText("第二条剪贴板文本");
                var img1 = svc.CaptureImage(samplePng, 4, 3);
                assert(t1 != null && t2 != null && img1 != null && svc.TotalCount == 3, "Capture text and image entries");
                assert(img1!.ImageWidth == 4 && img1.ImageHeight == 3 && File.Exists(svc.ResolveEntryImagePath(img1)), "Persist captured PNG image with dimensions");

                // Dedup text
                var t1Dup = svc.CaptureText("第一条剪贴板文本");
                assert(t1Dup != null && t1Dup.Id == t1!.Id && svc.TotalCount == 3, "Deduplicate repeated text by SHA-256");

                // Pin t2 and ensure pinned stays at top
                assert(svc.TogglePin(t2!.Id), "Pin text entry");
                assert(svc.Entries[0].Id == t2.Id && svc.Entries[0].IsPinned, "Pinned item sorts first");

                // Phone source recording
                assert(svc.RecordFromPhone("手机推送内容", "Xiaomi 14 Ultra", autoPaste: false), "Record phone clipboard text");
                var phoneItem = svc.Entries.FirstOrDefault(e => e.IsPhone);
                assert(phoneItem != null && phoneItem.DeviceName == "Xiaomi 14 Ultra", "Preserve phone source metadata");

                // Trim non-pinned items when exceeding MaxItems while protecting pinned item
                var cfg = svc.CurrentSettings;
                cfg.MaxItems = 20;
                var (okCfg, _) = svc.UpdateSettings(cfg);
                assert(okCfg, "Apply MaxItems=20");
                for (int i = 0; i < 25; i++) svc.CaptureText($"批量测试记录 #{i}");
                assert(svc.TotalCount == 20 && svc.Entries.Any(e => e.Id == t2.Id && e.IsPinned), "Trim unpinned oldest entries while keeping pinned entries");

                // Capture another image and verify orphan deletion when deleted
                var bgra2 = new byte[2 * 2 * 4];
                bgra2[2] = 255; bgra2[3] = 255;
                var png2 = PcControlService.EncodeBgraToPng(bgra2, 2, 2);
                var img2 = svc.CaptureImage(png2, 2, 2);
                string img2Full = svc.ResolveEntryImagePath(img2!)!;
                assert(File.Exists(img2Full), "Second image written to disk");
                assert(svc.DeleteEntry(img2!.Id), "Delete image entry");
                assert(!File.Exists(img2Full), "Orphan image file cleaned up after delete");

                // Keep one image alive to verify directory migration
                var imgKeep = svc.CaptureImage(samplePng, 4, 3);
                assert(imgKeep != null && svc.TogglePin(imgKeep.Id), "Pin image entry before migration");

                // 4. Directory migration
                var nextCfg = svc.CurrentSettings;
                nextCfg.StorageDirectory = dirB;
                var (migrated, migErr) = svc.UpdateSettings(nextCfg);
                assert(migrated && migErr == null, "Migrate clipboard storage directory");
                string? overrideDb = ClipboardStore.ResolveOverrideDbPath(settingsPath);
                assert(overrideDb != null && File.Exists(overrideDb), "Persisted deskhub.db exists after directory migration");
                var keptAfter = svc.Entries.FirstOrDefault(e => e.Id == imgKeep!.Id);
                string? migratedImgPath = keptAfter != null ? svc.ResolveEntryImagePath(keptAfter) : null;
                assert(migratedImgPath != null && migratedImgPath.StartsWith(dirB, StringComparison.OrdinalIgnoreCase) && File.Exists(migratedImgPath),
                    "Migrated image exists under new storage directory");

                // Clear unpinned preserves pinned
                int removed = svc.ClearUnpinned();
                assert(removed > 0 && svc.Entries.All(e => e.IsPinned) && svc.PinnedCount == 2, "Clear unpinned keeps only pinned entries");
            }

            // 5. Reload persistence verification
            using (var reloaded = new ClipboardService(a => a(), testing: true, storageDirOverride: dirB, settingsPathOverride: settingsPath))
            {
                assert(reloaded.TotalCount == 2 && reloaded.PinnedCount == 2, "Reload persisted history and pinned items from migrated directory");
            }

            // 6. Win32 CF_HDROP DROPFILES payload serialization (dedup, ignore missing, UTF-16LE double-NUL)
            string f1 = Path.Combine(root.FullName, "sample1.apk");
            string f2 = Path.Combine(root.FullName, "中文图片.jpg");
            File.WriteAllText(f1, "a");
            File.WriteAllText(f2, "b");
            var dropPayload = PcControlService.BuildDropFilesPayload([f1, f1.ToUpperInvariant(), Path.Combine(root.FullName, "missing.bin"), f2]);
            assert(dropPayload != null &&
                BitConverter.ToUInt32(dropPayload, 0) == 20 &&
                BitConverter.ToInt32(dropPayload, 16) == 1 &&
                System.Text.Encoding.Unicode.GetString(dropPayload, 20, dropPayload.Length - 20) == $"{Path.GetFullPath(f1)}\0{Path.GetFullPath(f2)}\0\0",
                "BuildDropFilesPayload encodes deduplicated existing paths as UTF-16LE CF_HDROP");
            assert(PcControlService.BuildDropFilesPayload([Path.Combine(root.FullName, "missing.bin")]) == null,
                "BuildDropFilesPayload returns null when no existing files are provided");
        }
        finally
        {
            try { root.Delete(true); } catch { }
        }
    }
}
