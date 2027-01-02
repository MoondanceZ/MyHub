using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace DeskHub.Mobile;

internal enum DesktopVideoCodec : byte
{
    H264 = 1,
    Jpeg = 2,
    Cursor = 3,
    AudioOpusReserved = 4,
    Hevc = 5,
    AudioAdpcm = 6,
}

[Flags]
internal enum DesktopFrameFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    Config = 1 << 1,
    MonitorChanged = 1 << 2,
}

internal sealed record DesktopMonitorInfo(
    int Index,
    int Left,
    int Top,
    int Width,
    int Height,
    int RefreshHz,
    bool IsPrimary,
    string DeviceName,
    string FriendlyName)
{
    internal string DisplayLabel => IsPrimary ? $"显示器 {Index + 1} (主屏)" : $"显示器 {Index + 1}";
}

internal sealed record DesktopStreamOptions(
    int MonitorIndex = 0,
    string Quality = "ultra",
    int MaxWidth = 2560,
    int MaxHeight = 1440,
    int Fps = 60,
    int BitrateKbps = 16000,
    string Codec = "auto", // auto | h264 | jpeg
    bool ShowCursor = true,
    bool Audio = false)
{
    internal static DesktopStreamOptions FromQualityPreset(
        int monitorIndex,
        string? quality,
        int? fps = null,
        int? maxWidth = null,
        int? maxHeight = null,
        int? bitrateKbps = null,
        string? codec = null,
        bool? showCursor = null,
        bool? audio = null)
    {
        string q = (quality ?? "ultra").Trim().ToLowerInvariant();
        var (defW, defH, defKbps) = q switch
        {
            "smooth" => (1280, 720, 3000),
            "balanced" => (1920, 1080, 8000),
            "ultra_eco" => (2560, 1440, 10000),
            "original" => (3840, 2160, 26000),
            _ => (2560, 1440, 16000),
        };
        if (q is not ("smooth" or "balanced" or "ultra_eco" or "ultra" or "original")) q = "ultra";
        string c = (codec ?? "auto").Trim().ToLowerInvariant();
        if (c is not ("auto" or "h264" or "hevc" or "jpeg")) c = "auto";
        return new DesktopStreamOptions(
            MonitorIndex: Math.Max(0, monitorIndex),
            Quality: q,
            MaxWidth: Math.Clamp(maxWidth ?? defW, 320, 4096),
            MaxHeight: Math.Clamp(maxHeight ?? defH, 240, 2160),
            Fps: Math.Clamp(fps ?? 60, 10, 60),
            BitrateKbps: Math.Clamp(bitrateKbps ?? defKbps, 500, 35000),
            Codec: c,
            ShowCursor: showCursor ?? true,
            Audio: audio ?? false);
    }
}

/// <summary>
/// Versioned 20-byte Big-Endian binary packet header for remote desktop media frames.
/// Transport-agnostic so LAN WebSocket (V1) and WAN WSS Relay / WebRTC DataChannel (V2)
/// share the exact same framing, keyframe recovery, and future Opus audio extensibility.
/// </summary>
internal static class RemoteDesktopFramePacket
{
    internal const byte Version = 1;
    internal const int HeaderSize = 20;

    internal static byte[] Encode(
        DesktopVideoCodec codec,
        DesktopFrameFlags flags,
        byte monitorIndex,
        uint sequence,
        uint timestampMs,
        ushort width,
        ushort height,
        ReadOnlySpan<byte> payload)
    {
        var packet = new byte[HeaderSize + payload.Length];
        packet[0] = Version;
        packet[1] = (byte)codec;
        packet[2] = (byte)flags;
        packet[3] = monitorIndex;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), timestampMs);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14, 2), height);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), (uint)payload.Length);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    internal static bool TryDecodeHeader(
        ReadOnlySpan<byte> packet,
        out DesktopVideoCodec codec,
        out DesktopFrameFlags flags,
        out byte monitorIndex,
        out uint sequence,
        out uint timestampMs,
        out ushort width,
        out ushort height,
        out int payloadLength)
    {
        codec = default;
        flags = default;
        monitorIndex = 0;
        sequence = 0;
        timestampMs = 0;
        width = 0;
        height = 0;
        payloadLength = 0;
        if (packet.Length < HeaderSize || packet[0] != Version) return false;
        uint len = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4));
        if (HeaderSize + len != (uint)packet.Length) return false;
        codec = (DesktopVideoCodec)packet[1];
        flags = (DesktopFrameFlags)packet[2];
        monitorIndex = packet[3];
        sequence = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        timestampMs = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));
        width = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(12, 2));
        height = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(14, 2));
        payloadLength = (int)len;
        return true;
    }

    internal static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            write(w);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static void WriteMonitorArray(Utf8JsonWriter w, IReadOnlyList<DesktopMonitorInfo> monitors)
    {
        w.WriteStartArray();
        foreach (var m in monitors)
        {
            w.WriteStartObject();
            w.WriteNumber("index", m.Index);
            w.WriteString("name", m.DisplayLabel);
            w.WriteString("friendlyName", m.FriendlyName);
            w.WriteString("deviceName", m.DeviceName);
            w.WriteNumber("left", m.Left);
            w.WriteNumber("top", m.Top);
            w.WriteNumber("width", m.Width);
            w.WriteNumber("height", m.Height);
            w.WriteNumber("refreshHz", m.RefreshHz);
            w.WriteBoolean("isPrimary", m.IsPrimary);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}
