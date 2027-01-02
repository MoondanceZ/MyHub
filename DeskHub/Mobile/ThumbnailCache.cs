using System.Runtime.InteropServices;

namespace DeskHub.Mobile;

// Generates compact 96x96 center-cropped PNG thumbnails via Windows GDI+ (Native AOT safe)
// with a bounded disk cache (%LOCALAPPDATA%\DeskHub\thumbs) so large/many photos never bloat RAM.
internal static class ThumbnailCache
{
    const int ThumbSize = 192;
    const int MaxDiskFiles = 300;
    const int PixelFormat32bppARGB = 0x26200A;
    const int ImageLockModeRead = 1;
    const int InterpolationModeHighQualityBicubic = 7;
    const int PixelOffsetModeHighQuality = 4;
    const int SmoothingModeHighQuality = 4;
    const int UnitPixel = 2;
    const uint EncoderParameterValueTypeLong = 4;
    static readonly Guid JpegEncoderClsid = new("557CF401-1A04-11D3-9A73-0000F81EF32E");
    static readonly Guid EncoderQualityGuid = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");

    static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "thumbs");

    static readonly SemaphoreSlim WorkerLimit = new(1, 1);
    static readonly object InFlightLock = new();
    static readonly Dictionary<string, List<Action<byte[]?>>> InFlight = new(StringComparer.OrdinalIgnoreCase);
    static readonly object GdiInitLock = new();
    static nint gdiToken;
    static volatile bool gdiInitialized;

    [StructLayout(LayoutKind.Sequential)]
    struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RectI { public int X, Y, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapData
    {
        public uint Width;
        public uint Height;
        public int Stride;
        public int PixelFormat;
        public nint Scan0;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EncoderParameter
    {
        public Guid Guid;
        public uint NumberOfValues;
        public uint Type;
        public nint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EncoderParameters1
    {
        public uint Count;
        public EncoderParameter Parameter;
    }

    [DllImport("gdiplus.dll")] static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] static extern int GdipLoadImageFromFile(string filename, out nint image);
    [DllImport("gdiplus.dll")] static extern int GdipLoadImageFromStream(nint stream, out nint image);
    [DllImport("gdiplus.dll")] static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus.dll")] static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);
    [DllImport("gdiplus.dll")] static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] static extern int GdipSetInterpolationMode(nint graphics, int interpolationMode);
    [DllImport("gdiplus.dll")] static extern int GdipSetPixelOffsetMode(nint graphics, int pixelOffsetMode);
    [DllImport("gdiplus.dll")] static extern int GdipSetSmoothingMode(nint graphics, int smoothingMode);
    [DllImport("gdiplus.dll")] static extern int GdipDrawImageRectRectI(
        nint graphics, nint image,
        int dstx, int dsty, int dstwidth, int dstheight,
        int srcx, int srcy, int srcwidth, int srcheight,
        int srcUnit, nint imageAttributes, nint callback, nint callbackData);
    [DllImport("gdiplus.dll")] static extern int GdipBitmapLockBits(nint bitmap, ref RectI rect, uint flags, int format, out BitmapData lockedBitmapData);
    [DllImport("gdiplus.dll")] static extern int GdipBitmapUnlockBits(nint bitmap, ref BitmapData lockedBitmapData);
    [DllImport("gdiplus.dll")] static extern int GdipSaveImageToStream(nint image, nint stream, ref Guid clsidEncoder, ref EncoderParameters1 encoderParams);
    [DllImport("ole32.dll")] static extern int CreateStreamOnHGlobal(nint hGlobal, [MarshalAs(UnmanagedType.Bool)] bool fDeleteOnRelease, out nint ppstm);
    [DllImport("ole32.dll")] static extern int GetHGlobalFromStream(nint pstm, out nint phglobal);
    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint hMem);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint hMem);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GlobalUnlock(nint hMem);

    static bool EnsureGdiPlus()
    {
        if (gdiInitialized) return Volatile.Read(ref gdiToken) != 0;
        lock (GdiInitLock)
        {
            if (gdiInitialized) return gdiToken != 0;
            try
            {
                var input = new GdiplusStartupInput { GdiplusVersion = 1 };
                if (GdiplusStartup(out var token, ref input, 0) == 0 && token != 0)
                    Volatile.Write(ref gdiToken, token);
                else
                    Volatile.Write(ref gdiToken, 0);
            }
            catch { Volatile.Write(ref gdiToken, 0); }
            gdiInitialized = true;
            return gdiToken != 0;
        }
    }

    internal static bool IsImageFile(string fileName, string source = "file")
    {
        if (source is "photo" or "screenshot") return true;
        string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        return ext is "png" or "jpg" or "jpeg" or "webp" or "bmp" or "gif" or "tif" or "tiff";
    }

    internal static string DiskPath(string id, string ext = ".png")
    {
        string safe = string.Concat(id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));
        if (safe.Length == 0) safe = "thumb";
        return Path.Combine(CacheDir, safe + ext);
    }

    static bool IsJpegBytes(byte[] data) =>
        data.Length >= 2 && data[0] == 0xFF && data[1] == 0xD8;

    internal static byte[]? TryReadCached(string id, string ext = ".png")
    {
        try
        {
            string path = DiskPath(id, ext);
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 1024 * 1024) return null;
            return File.ReadAllBytes(path);
        }
        catch { return null; }
    }

    internal static byte[]? GetOrCreateSync(string id, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sourcePath)) return null;
        if (TryReadCached(id) is { } cached) return cached;
        if (!File.Exists(sourcePath)) return null;
        var png = GenerateThumbPng(sourcePath);
        if (png == null) return null;
        SaveDiskCache(id, png);
        return png;
    }

    /// <summary>
    /// Generates an aspect-preserving high-DPI preview (up to 760px JPEG, falling back to PNG)
    /// for MobileHub's TransferTab image bubbles so screenshots and photos remain sharp on 3x-4x screens.
    /// Uses a distinct cache suffix (_hd720) to automatically supersede legacy 96x96 thumbnails.
    /// </summary>
    internal static byte[]? GetOrCreatePreviewSync(string id, string sourcePath, out string mime)
    {
        mime = "image/jpeg";
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sourcePath)) return null;
        string cacheKey = $"{id}_hd720";
        if (TryReadCached(cacheKey, ".jpg") is { } cachedJpg)
        {
            mime = IsJpegBytes(cachedJpg) ? "image/jpeg" : "image/png";
            return cachedJpg;
        }
        if (TryReadCached(cacheKey, ".png") is { } cachedPng)
        {
            mime = "image/png";
            return cachedPng;
        }
        if (!File.Exists(sourcePath)) return null;

        byte[]? bytes = GenerateFitJpeg(sourcePath, 760, 760, quality: 86);
        if (bytes != null && bytes.Length > 280 * 1024)
            bytes = GenerateFitJpeg(sourcePath, 600, 600, quality: 82) ?? bytes;
        if (bytes != null && bytes.Length > 0)
        {
            mime = "image/jpeg";
            SaveDiskCache(cacheKey, bytes, ".jpg");
            return bytes;
        }

        var png = GenerateFitPng(sourcePath, 560, 560);
        if (png != null && png.Length > 0)
        {
            mime = "image/png";
            SaveDiskCache(cacheKey, png, ".png");
            return png;
        }
        return null;
    }

    internal static void RequestAsync(string id, string sourcePath, Action<byte[]?> onReady)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sourcePath)) return;
        lock (InFlightLock)
        {
            if (InFlight.TryGetValue(id, out var existing))
            {
                existing.Add(onReady);
                return;
            }
            InFlight[id] = [onReady];
        }
        _ = Task.Run(async () =>
        {
            byte[]? png = null;
            try
            {
                await WorkerLimit.WaitAsync();
                try
                {
                    png = GetOrCreatePreviewSync(id, sourcePath, out _);
                }
                finally { WorkerLimit.Release(); }
            }
            catch { png = null; }
            List<Action<byte[]?>>? waiters;
            lock (InFlightLock)
            {
                InFlight.Remove(id, out waiters);
            }
            if (waiters != null)
            {
                foreach (var cb in waiters)
                {
                    try { cb(png); } catch { }
                }
            }
        });
    }

    static void SaveDiskCache(string id, byte[] data, string ext = ".png")
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            string dest = DiskPath(id, ext);
            string tmp = dest + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, dest, true);
            PruneCacheIfNeeded();
        }
        catch { }
    }

    static void PruneCacheIfNeeded()
    {
        try
        {
            var dirInfo = new DirectoryInfo(CacheDir);
            var files = dirInfo.GetFiles("*.png").Concat(dirInfo.GetFiles("*.jpg")).ToArray();
            if (files.Length <= MaxDiskFiles) return;
            foreach (var old in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxDiskFiles))
            {
                try { old.Delete(); } catch { }
            }
        }
        catch { }
    }

    internal static byte[]? GenerateThumbPng(string path)
    {
        if (!EnsureGdiPlus()) return null;
        nint srcImg = 0, thumbBmp = 0, graphics = 0;
        try
        {
            if (GdipLoadImageFromFile(path, out srcImg) != 0 || srcImg == 0) return null;
            if (GdipGetImageWidth(srcImg, out uint w) != 0 || GdipGetImageHeight(srcImg, out uint h) != 0 || w == 0 || h == 0)
                return null;
            int iw = (int)w, ih = (int)h;
            int side = Math.Min(iw, ih);
            int sx = (iw - side) / 2;
            int sy = (ih - side) / 2;

            if (GdipCreateBitmapFromScan0(ThumbSize, ThumbSize, 0, PixelFormat32bppARGB, 0, out thumbBmp) != 0 || thumbBmp == 0)
                return null;
            if (GdipGetImageGraphicsContext(thumbBmp, out graphics) != 0 || graphics == 0)
                return null;
            GdipSetInterpolationMode(graphics, InterpolationModeHighQualityBicubic);
            GdipSetPixelOffsetMode(graphics, PixelOffsetModeHighQuality);
            GdipSetSmoothingMode(graphics, SmoothingModeHighQuality);
            if (GdipDrawImageRectRectI(graphics, srcImg, 0, 0, ThumbSize, ThumbSize, sx, sy, side, side, UnitPixel, 0, 0, 0) != 0)
                return null;

            var rect = new RectI { X = 0, Y = 0, Width = ThumbSize, Height = ThumbSize };
            if (GdipBitmapLockBits(thumbBmp, ref rect, ImageLockModeRead, PixelFormat32bppARGB, out var data) != 0)
                return null;
            try
            {
                var bgra = new byte[ThumbSize * ThumbSize * 4];
                int rowBytes = ThumbSize * 4;
                for (int y = 0; y < ThumbSize; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, bgra, y * rowBytes, rowBytes);
                return PcControlService.EncodeBgraToPng(bgra, ThumbSize, ThumbSize);
            }
            finally { GdipBitmapUnlockBits(thumbBmp, ref data); }
        }
        catch { return null; }
        finally
        {
            if (graphics != 0) GdipDeleteGraphics(graphics);
            if (thumbBmp != 0) GdipDisposeImage(thumbBmp);
            if (srcImg != 0) GdipDisposeImage(srcImg);
        }
    }

    internal static byte[]? GenerateFitPng(string path, int maxWidth, int maxHeight)
    {
        if (maxWidth <= 0 || maxHeight <= 0 || !File.Exists(path) || !EnsureGdiPlus()) return null;
        nint srcImg = 0, dstBmp = 0, graphics = 0;
        try
        {
            if (GdipLoadImageFromFile(path, out srcImg) != 0 || srcImg == 0) return null;
            if (GdipGetImageWidth(srcImg, out uint w) != 0 || GdipGetImageHeight(srcImg, out uint h) != 0 || w == 0 || h == 0)
                return null;
            int iw = (int)w, ih = (int)h;
            double scale = Math.Min(1.0, Math.Min(maxWidth / (double)iw, maxHeight / (double)ih));
            int dw = Math.Max(1, (int)Math.Round(iw * scale));
            int dh = Math.Max(1, (int)Math.Round(ih * scale));

            if (GdipCreateBitmapFromScan0(dw, dh, 0, PixelFormat32bppARGB, 0, out dstBmp) != 0 || dstBmp == 0)
                return null;
            if (GdipGetImageGraphicsContext(dstBmp, out graphics) != 0 || graphics == 0)
                return null;
            GdipSetInterpolationMode(graphics, InterpolationModeHighQualityBicubic);
            GdipSetPixelOffsetMode(graphics, PixelOffsetModeHighQuality);
            GdipSetSmoothingMode(graphics, SmoothingModeHighQuality);
            if (GdipDrawImageRectRectI(graphics, srcImg, 0, 0, dw, dh, 0, 0, iw, ih, UnitPixel, 0, 0, 0) != 0)
                return null;

            var rect = new RectI { X = 0, Y = 0, Width = dw, Height = dh };
            if (GdipBitmapLockBits(dstBmp, ref rect, ImageLockModeRead, PixelFormat32bppARGB, out var data) != 0)
                return null;
            try
            {
                var bgra = new byte[dw * dh * 4];
                int rowBytes = dw * 4;
                for (int y = 0; y < dh; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, bgra, y * rowBytes, rowBytes);
                return PcControlService.EncodeBgraToPng(bgra, dw, dh);
            }
            finally { GdipBitmapUnlockBits(dstBmp, ref data); }
        }
        catch { return null; }
        finally
        {
            if (graphics != 0) GdipDeleteGraphics(graphics);
            if (dstBmp != 0) GdipDisposeImage(dstBmp);
            if (srcImg != 0) GdipDisposeImage(srcImg);
        }
    }

    internal static unsafe byte[]? GenerateFitJpeg(string path, int maxWidth, int maxHeight, int quality = 85)
    {
        if (maxWidth <= 0 || maxHeight <= 0 || !File.Exists(path) || !EnsureGdiPlus()) return null;
        nint srcImg = 0;
        try
        {
            if (GdipLoadImageFromFile(path, out srcImg) != 0 || srcImg == 0) return null;
            return EncodeFitJpegFromImage(srcImg, maxWidth, maxHeight, quality);
        }
        catch { return null; }
        finally
        {
            if (srcImg != 0) GdipDisposeImage(srcImg);
        }
    }

    internal static unsafe byte[]? GenerateFitJpegFromBytes(byte[] rawBytes, int maxWidth, int maxHeight, int quality = 85)
    {
        if (rawBytes == null || rawBytes.Length < 8 || maxWidth <= 0 || maxHeight <= 0 || !EnsureGdiPlus()) return null;
        nint hIn = 0, inStream = 0, srcImg = 0;
        try
        {
            hIn = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (nuint)rawBytes.Length);
            if (hIn == 0) return null;
            nint pIn = GlobalLock(hIn);
            if (pIn == 0) return null;
            try { Marshal.Copy(rawBytes, 0, pIn, rawBytes.Length); }
            finally { GlobalUnlock(hIn); }

            if (CreateStreamOnHGlobal(hIn, true, out inStream) != 0 || inStream == 0) return null;
            hIn = 0; // ownership transferred to IStream (fDeleteOnRelease = true)
            if (GdipLoadImageFromStream(inStream, out srcImg) != 0 || srcImg == 0) return null;
            return EncodeFitJpegFromImage(srcImg, maxWidth, maxHeight, quality);
        }
        catch { return null; }
        finally
        {
            if (srcImg != 0) GdipDisposeImage(srcImg);
            if (inStream != 0) Marshal.Release(inStream);
            if (hIn != 0) GlobalFree(hIn);
        }
    }

    static unsafe byte[]? EncodeFitJpegFromImage(nint srcImg, int maxWidth, int maxHeight, int quality)
    {
        nint dstBmp = 0, graphics = 0, stream = 0;
        try
        {
            if (GdipGetImageWidth(srcImg, out uint w) != 0 || GdipGetImageHeight(srcImg, out uint h) != 0 || w == 0 || h == 0)
                return null;
            int iw = (int)w, ih = (int)h;
            double scale = Math.Min(1.0, Math.Min(maxWidth / (double)iw, maxHeight / (double)ih));
            int dw = Math.Max(1, (int)Math.Round(iw * scale));
            int dh = Math.Max(1, (int)Math.Round(ih * scale));

            if (GdipCreateBitmapFromScan0(dw, dh, 0, PixelFormat32bppARGB, 0, out dstBmp) != 0 || dstBmp == 0)
                return null;
            if (GdipGetImageGraphicsContext(dstBmp, out graphics) != 0 || graphics == 0)
                return null;
            GdipSetInterpolationMode(graphics, InterpolationModeHighQualityBicubic);
            GdipSetPixelOffsetMode(graphics, PixelOffsetModeHighQuality);
            GdipSetSmoothingMode(graphics, SmoothingModeHighQuality);
            if (GdipDrawImageRectRectI(graphics, srcImg, 0, 0, dw, dh, 0, 0, iw, ih, UnitPixel, 0, 0, 0) != 0)
                return null;
            GdipDeleteGraphics(graphics);
            graphics = 0;

            if (CreateStreamOnHGlobal(0, true, out stream) != 0 || stream == 0) return null;
            long q = Math.Clamp(quality, 50, 95);
            var clsid = JpegEncoderClsid;
            var ep = new EncoderParameters1
            {
                Count = 1,
                Parameter = new EncoderParameter
                {
                    Guid = EncoderQualityGuid,
                    NumberOfValues = 1,
                    Type = EncoderParameterValueTypeLong,
                    Value = (nint)(&q)
                }
            };
            if (GdipSaveImageToStream(dstBmp, stream, ref clsid, ref ep) != 0) return null;
            if (GetHGlobalFromStream(stream, out nint hGlobal) != 0 || hGlobal == 0) return null;
            nuint rawLen = GlobalSize(hGlobal);
            if (rawLen == 0 || rawLen > 16 * 1024 * 1024) return null;
            nint ptr = GlobalLock(hGlobal);
            if (ptr == 0) return null;
            try
            {
                var result = new byte[(int)rawLen];
                Marshal.Copy(ptr, result, 0, result.Length);
                return result;
            }
            finally { GlobalUnlock(hGlobal); }
        }
        catch { return null; }
        finally
        {
            if (stream != 0) Marshal.Release(stream);
            if (graphics != 0) GdipDeleteGraphics(graphics);
            if (dstBmp != 0) GdipDisposeImage(dstBmp);
        }
    }

    internal static void RequestFitAsync(string id, string sourcePath, int maxWidth, int maxHeight, Action<byte[]?> onReady)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sourcePath)) return;
        string cacheKey = $"{id}_{maxWidth}x{maxHeight}";
        if (TryReadCached(cacheKey) is { } cached)
        {
            onReady(cached);
            return;
        }
        lock (InFlightLock)
        {
            if (InFlight.TryGetValue(cacheKey, out var existing))
            {
                existing.Add(onReady);
                return;
            }
            InFlight[cacheKey] = [onReady];
        }
        _ = Task.Run(async () =>
        {
            byte[]? png = null;
            try
            {
                await WorkerLimit.WaitAsync();
                try
                {
                    png = TryReadCached(cacheKey) ?? GenerateFitPng(sourcePath, maxWidth, maxHeight);
                    if (png != null && png.Length <= 512 * 1024) SaveDiskCache(cacheKey, png);
                }
                finally { WorkerLimit.Release(); }
            }
            catch { png = null; }
            List<Action<byte[]?>>? waiters;
            lock (InFlightLock) { InFlight.Remove(cacheKey, out waiters); }
            if (waiters != null)
            {
                foreach (var cb in waiters)
                {
                    try { cb(png); } catch { }
                }
            }
        });
    }
}
