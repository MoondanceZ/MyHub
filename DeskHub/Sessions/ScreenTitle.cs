using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DeskHub.Sessions;

// Render with the PC's fonts so the board doesn't need a full CJK font.
// Type 6: version, session number, then 288 x 56 pixels at two bits each.
internal static class ScreenTitle
{
    const int Width = 288, Height = 56;
    internal const int Size = 8 + Width * Height / 4;

    internal static byte[] Render(ushort id, string title) => Render(id, title, 2);
    internal static byte[] Speech(string text) => Render(0, text.ReplaceLineEndings(" "), 4)[8..];
    static byte[] Render(ushort id, string title, int rows)
    {
        int height = 28 * rows;
        byte[] packet = new byte[8 + Width * height / 4];
        packet[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), packet.Length - 5);
        packet[5] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), id);
        var dc = CreateCompatibleDC(0);
        if (dc == 0) return packet;
        nint bitmap = 0, font = 0;
        try
        {
            int[] info = [40, Width, -height, (32 << 16) | 1, 0, 0, 0, 0, 0, 0];
            bitmap = CreateDIBSection(dc, info, 0, out var bits, 0, 0);
            font = CreateFontW(-21, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 4, 0, "Microsoft YaHei UI");
            if (bitmap == 0 || bits == 0 || font == 0) return packet;
            SelectObject(dc, bitmap);
            SelectObject(dc, font);
            SetTextColor(dc, 0xffffff);
            SetBkColor(dc, 0);
            var pixels = new int[Width * height];
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            string text = title.Split(['\r', '\n', '\0'], 2)[0].Trim();
            int Cut(string value, int width)
            {
                if (!GetTextExtentExPointW(dc, value, value.Length, width, out int n, 0, out _)) return 0;
                return n > 0 && char.IsHighSurrogate(value[n-1]) ? n-1 : n;
            }
            void Line(string value, int y)
            {
                int[] rect = [0, y, Width, y+28];
                // Centered single line, preserve literal ampersands.
                DrawTextW(dc, value, value.Length, rect, 1 | 4 | 32 | 2048);
            }
            List<string> lines = [];
            while (text.Length > 0 && lines.Count < rows)
            {
                int fit = Cut(text, Width-4);
                if (fit == 0) break;
                if (lines.Count == rows - 1 && fit < text.Length)
                    lines.Add(text[..Cut(text, Width-28)] + "…");
                else lines.Add(text[..fit]);
                text = text[fit..].TrimStart();
            }
            for (int i = 0; i < lines.Count; i++) Line(lines[i], (rows - lines.Count) * 14 + i * 28);
            GdiFlush();
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            for (int i = 0; i < pixels.Length; i++)
                packet[8+i/4] |= (byte)(((pixels[i] >> 14) & 3) << (6-2*(i%4)));
            return packet;
        }
        finally
        {
            DeleteDC(dc);
            if (bitmap != 0) DeleteObject(bitmap);
            if (font != 0) DeleteObject(font);
        }
    }

    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, int[] info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern nint CreateFontW(int h,int w,int e,int o,int weight,int italic,int underline,int strike,int charset,int precision,int clip,int quality,int pitch,string face);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32.dll")] static extern uint SetTextColor(nint dc,uint color);
    [DllImport("gdi32.dll")] static extern uint SetBkColor(nint dc,uint color);
    [DllImport("gdi32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern bool GetTextExtentExPointW(nint dc,string text,int length,int width,out int fit,nint dx,out long size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern int DrawTextW(nint dc,string text,int length,int[] rect,uint flags);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
}
