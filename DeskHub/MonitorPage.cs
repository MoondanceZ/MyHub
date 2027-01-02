using AwAUI.UI;
using DeskHub.Monitoring;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    Reading[] history = [];
    Reading current = new();
    bool paused;
    int selected;

    void TelemetryChanged()
    {
        if (IsMounted && !paused && page is 0 or 3 or 5 && window.IsVisible && window.WindowState != AwAUI.Platform.WindowState.Minimized) Invalidate();
    }
    void SelectMetric(int i)
    {
        selected = i;
        if (i < 3) model.DeviceMetric = i;
        else if (i is 4 or 5) model.DeviceMetric = 5;
        Invalidate();
    }
    static string Rate(double? bytes) => bytes switch
    {
        null => "—",
        >= 1048576 => $"{bytes / 1048576:0.00} MiB/s",
        >= 1024 => $"{bytes / 1024:0.0} KiB/s",
        _ => $"{bytes:0} B/s"
    };
    static string Temp(double? val) => val == null ? "—" : $"{val:0.#}°C";
    static string Watts(double? val) => val == null ? "—" : $"{val:0.0} W";
    static string Pct(double? val) => val == null ? "—" : $"{val:0}%";
    static string FormatMetric(int i, double? value) => i switch
    {
        3 or 6 => Temp(value),
        4 or 5 => Rate(value),
        7 => Watts(value),
        _ => Pct(value)
    };
    const string Heat = "#f28139", Down = "#1768ff", Up = "#0aa691";
    static readonly string[] Titles = ["CPU 使用率", "GPU 使用率", "内存使用率", "GPU 温度", "下载速度", "上传速度", "CPU 温度", "CPU 封装功耗"];
    static readonly string[] Tints = [.. Preview.Colors, Heat, Down, Up, Heat, "#7657db"];
    string CaptionFor(int i) => i switch
    {
        0 or 6 or 7 => current.CpuName,
        1 or 3 => current.GpuName,
        2 => current.TotalGiB.HasValue ? $"已用 {current.UsedGiB:0.0} GiB  /  共 {current.TotalGiB:0.0} GiB" : "物理内存",
        _ => current.Nic
    };

    static double PowerScale(IEnumerable<double> values) =>
        Math.Max(50, Math.Ceiling(values.DefaultIfEmpty().Max() / 25) * 25);

    Div MonitorView()
    {
        int i = selected;
        var data = history.Select(s => s.Value(i)).Where(v => v.HasValue).Select(v => v!.Value).ToArray();
        var max = i is 4 or 5 ? Math.Max(1024, data.DefaultIfEmpty().Max() * 1.08) : i == 7 ? PowerScale(data) : i is 3 or 6 ? Math.Max(100, data.DefaultIfEmpty().Max()) : 100;
        var left = history.Length == 0 ? "" : history[0].Time.ToString("HH:mm:ss");
        var right = history.Length == 0 ? "" : history[^1].Time.ToString("HH:mm:ss");
        var chart = Box("col card pad grow split",
            Box("row", T(Titles[i], "h2"), Space(), T("最近 60 秒", "small dim"),
                Click("row link", () => Change(() => paused = !paused), Art(paused ? "Play" : "Pause", 16, ThemeBlue), T(paused ? "继续" : "暂停"))),
            T(CaptionFor(i), "dim small"),
            Box("row", T(FormatMetric(i, current.Value(i)), "monitorReading"), Space(), T(FormatMetric(i, max), "dim note")),
            Trace(history, i, Tints[i], max, "width:100%;height:196px", true, DarkMode),
            Box("row", T(left, "note dim"), Space(), T(right, "note dim")),
            Box("divider"),
            Box("row", T("平均", "small dim"), T(data.Length > 0 ? FormatMetric(i, data.Average()) : "—", "summary"),
                Space(), T("峰值", "small dim"), T(data.Length > 0 ? FormatMetric(i, data.Max()) : "—", "summary")));
        var thermal = Box("card col pad thermals split",
            Box("row monitorTitle", Art("Activity", 20, Heat), T("温度与功耗", "h2")),
            Sensor(3, "GPU 温度", Temp(current.GpuTemp), current.GpuTemp != null),
            Sensor(6, "CPU 温度", Temp(current.CpuTemp), current.CpuTemp != null),
            Sensor(7, "CPU 功耗", Watts(current.CpuWatts), current.CpuWatts != null),
            T(current.CpuSensor switch
            {
                ThermalSource.TctlTdie => "CPU · Tctl/Tdie  ·  PawnIO",
                ThermalSource.Tdie => "CPU · Tdie  ·  PawnIO",
                ThermalSource.Package => "CPU · 封装温度  ·  PawnIO",
                ThermalSource.Core => "CPU · 最高核心温度  ·  PawnIO",
                ThermalSource.CoreTemp => "CPU · 最高核心温度  ·  Core Temp",
                _ => "CPU 暂无读数，请检查传感器服务。"
            }, "note dim"));
        var network = Box("card col pad grow split",
            Box("row monitorTitle", Art("Wifi", 21, ThemeBlue), T("网络速度", "h2"), Space(), T(string.IsNullOrEmpty(current.Nic) ? "无连接" : current.Nic, "small dim")),
            Sensor(4, "下载", Rate(current.Down), true),
            Sensor(5, "上传", Rate(current.Up), true),
            T("按物理网卡统计 · 不含虚拟网卡", "note dim"));
        return Box("col gap grow", Metrics(), Box("row stretch gap grow", chart, Box("col gap monitorRight", thermal, network)));
    }
    Div Sensor(int i, string label, string value, bool enabled)
    {
        var numbers = history.TakeLast(30).ToArray();
        var max = i is 4 or 5 ? Math.Max(1024, numbers.Select(s => s.Value(i) ?? 0).DefaultIfEmpty().Max() * 1.1)
            : i == 7 ? PowerScale(numbers.Select(s => s.CpuWatts ?? 0)) : 100;
        Node[] row = [Dot(enabled?Tints[i]:"#c6d2e0"),T(label,"small"),
            Box("grow",Trace(numbers,i,Tints[i],max,"width:100%;height:34px",dark:DarkMode)),T(value,"sensorValue")];
        var css = "row sensor" + (i is 3 or 6 or 7 ? " compactSensor" : "") + (selected == i ? " sensorSelected" : "");
        return enabled ? Click(css, () => SelectMetric(i), row) : Box(css, row);
    }
    Div QuickStats() => Click("row quickStats", () => Go(5),
        T("CPU " + Temp(current.CpuTemp) + (current.CpuWatts.HasValue ? "  " + Watts(current.CpuWatts) : "")), T("GPU " + Temp(current.GpuTemp)), Art("ArrowDown", 16, Down), T(Rate(current.Down)), Art("ArrowUp", 16, Up), T(Rate(current.Up)));
}
