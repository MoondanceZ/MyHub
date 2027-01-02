using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace DeskHub;

internal sealed record PanelSettings(int Light = 42, int Volume = 0, int Timeout = 0, bool Rotate = true,
    bool Wake = true, int Gain = 8, int Wave = 3, bool Scheduled = false, int Start = 1380, int End = 420)
{
    internal bool Valid => Light is >= 5 and <= 100 && Volume is >= 0 and <= 100 && Timeout is >= 0 and <= 6 &&
        Gain is 6 or 8 or 10 or 12 && Wave is >= 0 and <= 4 && Start is >= 0 and < 1440 && End is >= 0 and < 1440 && Start != End;

    internal byte[] Encode() => [(byte)Light, (byte)Volume, (byte)Timeout, (byte)(Rotate ? 1 : 0),
        (byte)(Wake ? 1 : 0), (byte)Gain, (byte)Wave, (byte)(Scheduled ? 1 : 0),
        (byte)(Start >> 8), (byte)Start, (byte)(End >> 8), (byte)End];

    internal static PanelSettings? Decode(ReadOnlySpan<byte> p)
    {
        if (p.Length != 12 || p[3] > 1 || p[4] > 1 || p[7] > 1) return null;
        var result = new PanelSettings(p[0], p[1], p[2], p[3] != 0, p[4] != 0, p[5], p[6], p[7] != 0,
            BinaryPrimitives.ReadUInt16BigEndian(p[8..]), BinaryPrimitives.ReadUInt16BigEndian(p[10..]));
        return result.Valid ? result : null;
    }
}

internal sealed record PanelLink(long Id, string Address, ushort Revision, bool ClockReady, PanelSettings Settings,
    ushort Pending = 0, long Sent = 0, string Message = "已同步", int PairStage = 0, long PairSent = 0)
{
    // Independent telemetry, never part of the editable settings revision.
    internal byte? Battery { get; init; }
    internal int Theme { get; init; }
    internal bool CanSetTheme { get; init; }
    internal string ProfileMode { get; init; } = "";
    internal string ProfileHost { get; init; } = "";
    internal bool SupportsSwitch { get; init; }
    internal bool SupportsMic { get; init; }
    internal bool SupportsWeatherSync { get; init; }
    internal bool Dual { get; init; }
    internal string SwitchId { get; init; } = "";
    internal string Challenge { get; init; } = "";
    internal long SwitchSent { get; init; }
    internal bool SwitchFailed { get; init; }
    internal bool Switching => SwitchSent != 0 && Environment.TickCount64 - SwitchSent < 6000;
    internal bool CanSwitch => SupportsSwitch && Dual && ProfileMode is "hub" or "custom" &&
        Challenge.Length == 64 && !Switching && PairStage is not (7 or 8 or 9);
    internal string ProfileLabel => ProfileMode switch
    {
        "hub" => ProfileHost != "" ? $"站点 · {ProfileHost}" : "CloudHub 站点",
        "custom" => ProfileHost != "" ? $"自定义 · {ProfileHost}" : "自定义直连",
        "none" => "尚未配置 AI 助手",
        _ => "未上报（请更新固件）"
    };
    internal bool HasBattery => Battery is byte value && value < 254 && (value & 127) <= 100;
    internal int BatteryPercent => HasBattery ? Battery!.Value & 127 : -1;
    internal bool BatteryCharging => HasBattery && (Battery!.Value & 128) != 0;
    internal string BatteryLabel => Battery switch
    {
        null => "",
        254 => "未接电池",
        255 => "电量未知",
        byte value when (value & 128) != 0 => $"充电中 {value & 127}%",
        byte value => $"电量 {value}%"
    };
    internal bool TimedOut => Pending != 0 && Environment.TickCount64 - Sent >= 5000;
    internal string Status => TimedOut ? "未收到确认，请检查连接" : Pending != 0 ? "正在保存…" : Message;
}

internal sealed partial class BridgeServer
{
    static long nextPanel;
    ushort sequence;
    readonly Dictionary<TcpClient, PanelLink> panels = [];
    string weatherProvince = "", weatherCity = "", weatherCounty = "";
    internal PanelLink[] Panels { get { lock (gate) return disposed ? [] : [.. panels.Values]; } }

    static byte[] BuildWeatherLocationPacket(string province, string city, string county)
    {
        byte[] bp = System.Text.Encoding.UTF8.GetBytes(province ?? "");
        byte[] bc = System.Text.Encoding.UTF8.GetBytes(city ?? "");
        byte[] bk = System.Text.Encoding.UTF8.GetBytes(county ?? "");
        int payloadLen = 1 + bp.Length + 1 + bc.Length + 1 + bk.Length + 1;
        if (payloadLen > 128) return [];
        byte[] packet = new byte[5 + payloadLen];
        packet[0] = 12;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(1), (uint)payloadLen);
        int pos = 5;
        packet[pos++] = 1;
        bp.CopyTo(packet, pos); pos += bp.Length + 1;
        bc.CopyTo(packet, pos); pos += bc.Length + 1;
        bk.CopyTo(packet, pos);
        return packet;
    }

    internal void SetWeatherLocation(string province, string city, string county, bool broadcast)
    {
        lock (gate)
        {
            weatherProvince = province ?? "";
            weatherCity = city ?? "";
            weatherCounty = county ?? "";
            if (!broadcast || disposed) return;
            var packet = BuildWeatherLocationPacket(weatherProvince, weatherCity, weatherCounty);
            if (packet.Length == 0) return;
            foreach (var kv in panels)
            {
                if (kv.Value.SupportsWeatherSync && kv.Key != owner && displays.TryGetValue(kv.Key, out var display))
                    display.Queue.Writer.TryWrite(packet);
            }
        }
    }

    void ReceiveWeatherCapability(TcpClient client, JsonElement data)
    {
        bool citySync = data.TryGetProperty("citySync", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (!citySync) return;
        lock (gate)
        {
            if (disposed || !panels.TryGetValue(client, out var panel)) return;
            panels[client] = panel with { SupportsWeatherSync = true };
            if (client != owner && displays.TryGetValue(client, out var display))
            {
                var packet = BuildWeatherLocationPacket(weatherProvince, weatherCity, weatherCounty);
                if (packet.Length > 0) display.Queue.Writer.TryWrite(packet);
            }
        }
        notify(null);
    }

    void ReceiveProfile(TcpClient client, JsonElement data)
    {
        string Read(string field) => data.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? "" : "";
        string mode = Read("mode"), host = Read("host").Trim();
        if (mode is not ("hub" or "custom" or "none")) return;
        if (host.Length > 80 || host.Any(char.IsControl)) host = "";
        bool supportsSwitch = data.TryGetProperty("switchV1", out var value) && value.ValueKind == JsonValueKind.True;
        bool dual = data.TryGetProperty("dual", out var available) && available.ValueKind == JsonValueKind.True;
        string id = Read("keyId"), nonce = Read("nonce");
        if (!ProfileSwitch.ValidId(id) || nonce.Length != 64 || !nonce.All(char.IsAsciiHexDigit)) id = nonce = "";
        lock (gate)
        {
            if (disposed || !panels.TryGetValue(client, out var panel)) return;
            if (panel.Switching && panel.Challenge == nonce) return;
            panels[client] = panel with
            {
                SupportsMic = id.Length != 0 && data.TryGetProperty("micV1", out var mic) && mic.ValueKind == JsonValueKind.True,
                ProfileMode = mode, ProfileHost = host, SupportsSwitch = supportsSwitch, Dual = dual, SwitchId = id, Challenge = nonce,
                SwitchFailed = panel.SwitchSent != 0 && panel.ProfileMode == mode, SwitchSent = 0
            };
        }
        notify(null);
    }

    internal bool SwitchProfile(PanelLink target, byte[] packet)
    {
        lock (gate)
        {
            var peer = panels.FirstOrDefault(item => item.Value.Id == target.Id).Key;
            if (disposed || peer == null || peer == owner || !displays.TryGetValue(peer, out var display)) return false;
            var current = panels[peer];
            if (!current.CanSwitch || current.Challenge != target.Challenge || current.ProfileMode != target.ProfileMode ||
                current.SwitchId != target.SwitchId || !display.Queue.Writer.TryWrite(packet)) return false;
            // A new switch supersedes any completed or cancelled pairing shown on this connection.
            panels[peer] = current with { SwitchSent = Environment.TickCount64, SwitchFailed = false, PairStage = 0, PairSent = 0 };
            return true;
        }
    }

    void ReceiveTheme(TcpClient client, JsonElement data)
    {
        if (!data.TryGetProperty("theme", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int theme) || theme is < 0 or > 3) return;
        bool writable = data.TryGetProperty("writable", out var flag) && flag.ValueKind == JsonValueKind.True;
        lock (gate)
        {
            if (disposed || !panels.TryGetValue(client, out var panel) ||
                panel.Theme == theme && panel.CanSetTheme == writable) return;
            panels[client] = panel with { Theme = theme, CanSetTheme = writable };
        }
        notify(null);
    }

    void ReceiveBattery(TcpClient client, ReadOnlySpan<byte> data)
    {
        if (data.Length != 2 || data[0] != 1) return;
        byte value = data[1];
        if (value < 254 && (value & 127) > 100) return;
        lock (gate)
        {
            if (disposed || !panels.TryGetValue(client, out var panel) || panel.Battery == value) return;
            panels[client] = panel with { Battery = value };
        }
        notify(null);
    }

    void ReceivePanel(TcpClient client, ReadOnlySpan<byte> data)
    {
        if (data.Length != 19 || data[0] != 1 || data[3] > 5 || data[6] > 1 ||
            PanelSettings.Decode(data[7..]) is not { } values) return;
        ushort reply = BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
        ushort revision = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        lock (gate)
        {
            if (disposed || revision == 0 || !displays.TryGetValue(client, out var display) || !display.Details) return;
            panels.TryGetValue(client, out var old);
            if (reply != 0 && reply != old?.Pending) return;
            string message = data[3] switch
            {
                0 => reply == 0 ? "已同步" : "已保存",
                1 => "请退出菜单或结束录音",
                2 => "设置已变更，请重试",
                3 => "设置值无效",
                4 => "设备保存失败",
                _ => "麦克风增益设置失败"
            };
            panels[client] = old == null
                ? new(Interlocked.Increment(ref nextPanel), clients[client], revision, data[6] == 1, values)
                : old with { Revision = revision, ClockReady = data[6] == 1, Settings = values,
                    Pending = reply == 0 ? old.Pending : (ushort)0, Message = message };
        }
        notify(null);
    }

    internal bool WritePanel(PanelLink target, PanelSettings values, int? theme = null)
    {
        lock (gate)
        {
            if (disposed || !values.Valid) return false;
            var peer = panels.FirstOrDefault(x => x.Value.Id == target.Id).Key;
            if (peer == null || !displays.TryGetValue(peer, out var display) || peer == owner) return false;
            var current = panels[peer];
            if (target.Revision != current.Revision || current.Pending != 0 && !current.TimedOut) return false;
            byte[] packet;
            if (theme is int choice)
            {
                if (!current.CanSetTheme || choice is < 0 or > 3 || target.Theme != current.Theme ||
                    choice == current.Theme || values != current.Settings) return false;
                packet = new byte[24];
                packet[0] = 7;
                packet[4] = 19;
                packet[5] = 2;
                packet[11] = (byte)choice;
                packet[12] = (byte)current.Theme;
            }
            else packet = [7, 0, 0, 0, 19, 1, 0, 0, 0, 0, 0, 0, .. values.Encode()];
            if (++sequence == 0) ++sequence;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), sequence);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(9), current.Revision);
            if (!display.Queue.Writer.TryWrite(packet)) return false;
            panels[peer] = current with { Pending = sequence, Sent = Environment.TickCount64 };
            return true;
        }
    }
}
