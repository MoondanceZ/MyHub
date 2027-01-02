namespace DeskHub.Scheduling;

internal sealed record ScheduleIconPreset(string Key, string Label, string SvgInner);

/// <summary>
/// Curated Lucide-style 24x24 SVG icon presets for scheduled tasks (no emoji).
/// Kept framework-free so both DeskHub UI and DeskHub.Checks can reference it.
/// </summary>
internal static class ScheduleIcons
{
    internal static readonly ScheduleIconPreset[] Presets =
    [
        // Row 1: Reminders & time
        new("bell", "提醒",
            "<path d='M10.268 21a2 2 0 0 0 3.464 0'/><path d='M3.262 15.326A1 1 0 0 0 4 17h16a1 1 0 0 0 .74-1.673C19.41 13.956 18 12.499 18 8A6 6 0 0 0 6 8c0 4.499-1.411 5.956-2.738 7.326'/>"),
        new("clock", "定时",
            "<circle cx='12' cy='12' r='10'/><polyline points='12 6 12 12 16 14'/>"),
        new("alarm", "闹钟",
            "<circle cx='12' cy='13' r='8'/><path d='M12 9v4l2 2'/><path d='M5 3 2 6'/><path d='m22 6-3-3'/><path d='M6.38 18.7 4 21'/><path d='M17.64 18.67 20 21'/>"),
        new("timer", "倒计时",
            "<line x1='10' x2='14' y1='2' y2='2'/><line x1='12' x2='15' y1='14' y2='11'/><circle cx='12' cy='14' r='8'/>"),
        new("calendar", "日历",
            "<path d='M8 2v4'/><path d='M16 2v4'/><rect width='18' height='18' x='3' y='4' rx='2'/><path d='M3 10h18'/>"),
        new("flag", "标记",
            "<path d='M4 15s1-1 4-1 5 2 8 2 4-1 4-1V3s-1 1-4 1-5-2-8-2-4 1-4 1z'/><line x1='4' x2='4' y1='22' y2='15'/>"),
        new("bookmark", "书签",
            "<path d='m19 21-7-4-7 4V5a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2v16z'/>"),
        new("check-circle", "打卡",
            "<circle cx='12' cy='12' r='10'/><path d='m9 12 2 2 4-4'/>"),

        // Row 2: Daily routine & wellness
        new("coffee", "休息",
            "<path d='M10 2v2'/><path d='M14 2v2'/><path d='M16 8a1 1 0 0 1 1 1v8a4 4 0 0 1-4 4H7a4 4 0 0 1-4-4V9a1 1 0 0 1 1-1h14a4 4 0 1 1 0 8h-1'/><path d='M6 2v2'/>"),
        new("droplet", "喝水",
            "<path d='M12 2.69l5.66 5.66a8 8 0 1 1-11.31 0z'/>"),
        new("heart", "健康",
            "<path d='M19 14c1.49-1.46 3-3.21 3-5.5A5.5 5.5 0 0 0 16.5 3c-1.76 0-3 .5-4.5 2-1.5-1.5-2.74-2-4.5-2A5.5 5.5 0 0 0 2 8.5c0 2.3 1.5 4.05 3 5.5l7 7Z'/>"),
        new("sun", "晨间",
            "<circle cx='12' cy='12' r='4'/><path d='M12 2v2'/><path d='M12 20v2'/><path d='m4.93 4.93 1.41 1.41'/><path d='m17.66 17.66 1.41 1.41'/><path d='M2 12h2'/><path d='M20 12h2'/><path d='m6.34 17.66-1.41 1.41'/><path d='m19.07 4.93-1.41 1.41'/>"),
        new("moon", "夜间",
            "<path d='M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z'/>"),
        new("home", "居家",
            "<path d='M15 21v-8a1 1 0 0 0-1-1h-4a1 1 0 0 0-1 1v8'/><path d='M3 10a2 2 0 0 1 .709-1.528l7-5.999a2 2 0 0 1 2.582 0l7 5.999A2 2 0 0 1 21 10v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z'/>"),
        new("briefcase", "工作",
            "<path d='M16 20V4a2 2 0 0 0-2-2h-4a2 2 0 0 0-2 2v16'/><rect width='20' height='14' x='2' y='6' rx='2'/>"),
        new("book", "学习",
            "<path d='M4 19.5v-15A2.5 2.5 0 0 1 6.5 2H19a1 1 0 0 1 1 1v18a1 1 0 0 1-1 1H6.5a1 1 0 0 1 0-5H20'/>"),

        // Row 3: PC & device controls
        new("lock", "锁屏",
            "<rect width='18' height='11' x='3' y='11' rx='2' ry='2'/><path d='M7 11V7a5 5 0 0 1 10 0v4'/>"),
        new("monitor", "屏幕",
            "<rect width='20' height='14' x='2' y='3' rx='2'/><line x1='8' x2='16' y1='21' y2='21'/><line x1='12' x2='12' y1='17' y2='21'/>"),
        new("power", "电源",
            "<path d='M12 2v10'/><path d='M18.4 6.6a9 9 0 1 1-12.77.04'/>"),
        new("volume", "静音",
            "<path d='M11 4.702a.705.705 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.705.705 0 0 0 11 19.298z'/><line x1='22' x2='16' y1='9' y2='15'/><line x1='16' x2='22' y1='9' y2='15'/>"),
        new("volume-2", "音量",
            "<path d='M11 4.702a.705.705 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.705.705 0 0 0 11 19.298z'/><path d='M16 9a5 5 0 0 1 0 6'/><path d='M19.364 18.364a9 9 0 0 0 0-12.728'/>"),
        new("headphones", "音频",
            "<path d='M3 14h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a9 9 0 0 1 18 0v7a2 2 0 0 1-2 2h-1a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2h3'/>"),
        new("wifi", "网络",
            "<path d='M12 20h.01'/><path d='M2 8.82a15 15 0 0 1 20 0'/><path d='M5 12.859a10 10 0 0 1 14 0'/><path d='M8.5 16.429a5 5 0 0 1 7 0'/>"),
        new("shield", "安全",
            "<path d='M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z'/>"),

        // Row 4: Scripts, files & AI
        new("terminal", "脚本",
            "<polyline points='4 17 10 11 4 5'/><line x1='12' x2='20' y1='19' y2='19'/>"),
        new("code", "代码",
            "<polyline points='16 18 22 12 16 6'/><polyline points='8 6 2 12 8 18'/>"),
        new("folder", "备份",
            "<path d='M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z'/>"),
        new("database", "数据",
            "<ellipse cx='12' cy='5' rx='9' ry='3'/><path d='M3 5V19A9 3 0 0 0 21 19V5'/><path d='M3 12A9 3 0 0 0 21 12'/>"),
        new("download", "同步",
            "<path d='M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4'/><polyline points='7 10 12 15 17 10'/><line x1='12' x2='12' y1='15' y2='3'/>"),
        new("rocket", "应用",
            "<path d='M4.5 16.5c-1.5 1.26-2 5-2 5s3.74-.5 5-2c.71-.84.7-2.13-.09-2.91a2.18 2.18 0 0 0-2.91-.09z'/><path d='m12 15-3-3a22 22 0 0 1 2-3.95A12.88 12.88 0 0 1 22 2c0 2.72-.78 7.5-6 11a22.35 22.35 0 0 1-4 2z'/><path d='M9 12H4s.55-3.03 2-4c1.62-1.08 5 0 5 0'/><path d='M12 15v5s3.03-.55 4-2c1.08-1.62 0-5 0-5'/>"),
        new("sparkles", "AI",
            "<path d='M9.937 15.5A2 2 0 0 0 8.5 14.063l-6.135-1.582a.5.5 0 0 1 0-.962L8.5 9.936A2 2 0 0 0 9.937 8.5l1.582-6.135a.5.5 0 0 1 .963 0L14.063 8.5A2 2 0 0 0 15.5 9.937l6.135 1.581a.5.5 0 0 1 0 .964L15.5 14.063a2 2 0 0 0-1.437 1.437l-1.582 6.135a.5.5 0 0 1-.963 0z'/><path d='M20 3v4'/><path d='M22 5h-4'/>"),
        new("bot", "助手",
            "<path d='M12 8V4H8'/><rect width='16' height='12' x='4' y='8' rx='2'/><path d='M2 14h2'/><path d='M20 14h2'/><path d='M15 13v2'/><path d='M9 13v2'/>")
    ];

    internal static string DefaultFor(ActionKind kind) => kind switch
    {
        ActionKind.Reminder => "bell",
        ActionKind.PcControl => "lock",
        ActionKind.LaunchAppOrScript => "terminal",
        ActionKind.AiBrief => "sparkles",
        _ => "clock"
    };

    internal static string Normalize(string? key, ActionKind fallbackKind)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            string trimmed = key.Trim().ToLowerInvariant();
            foreach (var p in Presets)
                if (p.Key == trimmed) return p.Key;
        }
        return DefaultFor(fallbackKind);
    }

    internal static ScheduleIconPreset Resolve(string? key, ActionKind fallbackKind)
    {
        string norm = Normalize(key, fallbackKind);
        foreach (var p in Presets)
            if (p.Key == norm) return p;
        return Presets[0];
    }

    internal static string BuildSvgMarkup(string? key, ActionKind fallbackKind, string strokeColor)
    {
        var preset = Resolve(key, fallbackKind);
        return $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='{strokeColor}' stroke-width='1.85' stroke-linecap='round' stroke-linejoin='round'>{preset.SvgInner}</svg>";
    }
}
