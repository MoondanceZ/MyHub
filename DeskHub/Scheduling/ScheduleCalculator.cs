using System.Globalization;

namespace DeskHub.Scheduling;

/// <summary>
/// Pure schedule calculation logic shared by UI preview and ScheduleService.
/// Calendar rules evaluate in local wall time; instants are returned in UTC.
/// </summary>
internal static class ScheduleCalculator
{
    internal static readonly TimeSpan NormalLateTolerance = TimeSpan.FromSeconds(30);

    internal static bool TryParseTimeOfDay(string? raw, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return TimeOnly.TryParseExact(raw.Trim(), ["HH:mm", "H:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    internal static bool TryParseDate(string? raw, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return DateOnly.TryParseExact(raw.Trim(), ["yyyy-MM-dd", "yyyy/MM/dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    internal static int ToIsoWeekday(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;

    internal static int[] NormalizeDays(int[]? raw, bool defaultAllDays)
    {
        if (raw is not { Length: > 0 })
            return defaultAllDays ? [1, 2, 3, 4, 5, 6, 7] : [1, 2, 3, 4, 5];
        var list = raw.Where(d => d is >= 1 and <= 7).Distinct().OrderBy(d => d).ToArray();
        return list.Length > 0 ? list : (defaultAllDays ? [1, 2, 3, 4, 5, 6, 7] : [1, 2, 3, 4, 5]);
    }

    internal static string? ValidateTrigger(ScheduleTrigger trigger)
    {
        switch (trigger.Kind)
        {
            case TriggerKind.Once:
                if (!TryParseDate(trigger.OnceDate, out _)) return "请填写有效的日期（格式 YYYY-MM-DD）";
                if (!TryParseTimeOfDay(trigger.TimeOfDay, out _)) return "请填写有效的时间（格式 HH:mm）";
                return null;
            case TriggerKind.Countdown:
                if (trigger.CountdownMinutes is < 1 or > 10080) return "倒计时分钟数需在 1～10080 之间";
                return null;
            case TriggerKind.Daily:
                if (!TryParseTimeOfDay(trigger.TimeOfDay, out _)) return "请填写有效的时间（格式 HH:mm）";
                return null;
            case TriggerKind.Weekdays:
                if (!TryParseTimeOfDay(trigger.TimeOfDay, out _)) return "请填写有效的时间（格式 HH:mm）";
                if (trigger.DaysOfWeek is not { Length: > 0 } || !trigger.DaysOfWeek.Any(d => d is >= 1 and <= 7))
                    return "请至少选择一天";
                return null;
            case TriggerKind.Interval:
                if (!TryParseTimeOfDay(trigger.WindowStart, out var start)) return "请填写有效的开始时间（HH:mm）";
                if (!TryParseTimeOfDay(trigger.WindowEnd, out var end)) return "请填写有效的结束时间（HH:mm）";
                if (end <= start) return "固定间隔仅支持同日窗口，结束时间须晚于开始时间";
                if (trigger.IntervalMinutes is < 1 or > 720) return "间隔分钟数需在 1～720 之间";
                if (trigger.DaysOfWeek is { Length: > 0 } && !trigger.DaysOfWeek.Any(d => d is >= 1 and <= 7))
                    return "请至少选择一天";
                return null;
            default:
                return "不支持的触发类型";
        }
    }

    /// <summary>
    /// Computes the next occurrence strictly after <paramref name="referenceUtc"/> (or at/after if <paramref name="inclusive"/>).
    /// </summary>
    internal static ScheduledOccurrence? ComputeNext(
        ScheduleTrigger trigger,
        DateTimeOffset referenceUtc,
        TimeZoneInfo tz,
        bool inclusive = false)
    {
        var refUtc = referenceUtc.ToUniversalTime();
        switch (trigger.Kind)
        {
            case TriggerKind.Countdown:
            {
                if (trigger.ExpiresAtUtc is not long expMs) return null;
                var expUtc = DateTimeOffset.FromUnixTimeMilliseconds(expMs);
                if (inclusive ? expUtc < refUtc : expUtc <= refUtc) return null;
                var local = TimeZoneInfo.ConvertTime(expUtc, tz).DateTime;
                return new ScheduledOccurrence(expUtc, $"countdown:{expMs}", local);
            }

            case TriggerKind.Once:
            {
                if (!TryParseDate(trigger.OnceDate, out var date) || !TryParseTimeOfDay(trigger.TimeOfDay, out var tod))
                    return null;
                var wall = date.ToDateTime(tod, DateTimeKind.Unspecified);
                if (!TryResolveWallTime(wall, tz, out var utc)) return null; // DST missing time skipped
                if (inclusive ? utc < refUtc : utc <= refUtc) return null;
                return new ScheduledOccurrence(utc, BuildLocalTriggerKey(wall), wall);
            }

            case TriggerKind.Daily:
            {
                if (!TryParseTimeOfDay(trigger.TimeOfDay, out var tod)) return null;
                return FindNextCalendarOccurrence(refUtc, tz, inclusive, [1, 2, 3, 4, 5, 6, 7], tod);
            }

            case TriggerKind.Weekdays:
            {
                if (!TryParseTimeOfDay(trigger.TimeOfDay, out var tod)) return null;
                var days = NormalizeDays(trigger.DaysOfWeek, defaultAllDays: false);
                return FindNextCalendarOccurrence(refUtc, tz, inclusive, days, tod);
            }

            case TriggerKind.Interval:
            {
                if (!TryParseTimeOfDay(trigger.WindowStart, out var start) ||
                    !TryParseTimeOfDay(trigger.WindowEnd, out var end) ||
                    end <= start ||
                    trigger.IntervalMinutes < 1)
                    return null;
                var days = NormalizeDays(trigger.DaysOfWeek, defaultAllDays: true);
                return FindNextIntervalOccurrence(refUtc, tz, inclusive, days, start, end, trigger.IntervalMinutes);
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Preview upcoming execution times for UI display.
    /// One-shot tasks return at most 1; repeating tasks return up to <paramref name="maxCount"/> (default 3).
    /// </summary>
    internal static ScheduledOccurrence[] PreviewNext(
        ScheduleTrigger trigger,
        DateTimeOffset nowUtc,
        TimeZoneInfo tz,
        int maxCount = 3)
    {
        if (ValidateTrigger(trigger) != null) return [];

        var effective = trigger;
        if (trigger.Kind == TriggerKind.Countdown && trigger.ExpiresAtUtc == null)
        {
            effective = trigger.Clone();
            effective.ExpiresAtUtc = nowUtc.ToUniversalTime().AddMinutes(Math.Max(1, trigger.CountdownMinutes)).ToUnixTimeMilliseconds();
        }

        int limit = effective.IsRepeating ? Math.Clamp(maxCount, 1, 10) : 1;
        List<ScheduledOccurrence> result = new(limit);
        var cursor = nowUtc.ToUniversalTime();
        for (int i = 0; i < limit; i++)
        {
            var next = ComputeNext(effective, cursor, tz, inclusive: false);
            if (next == null) break;
            result.Add(next);
            cursor = next.PlannedUtc;
        }
        return [.. result];
    }

    /// <summary>
    /// Counts and collects boundary occurrences missed in (rangeStartUtc, rangeEndUtc] when resuming from sleep/exit/pause.
    /// </summary>
    internal static (int Count, ScheduledOccurrence? First, ScheduledOccurrence? Last) ComputeMissedInRange(
        ScheduleTrigger trigger,
        DateTimeOffset firstMissedInclusiveUtc,
        DateTimeOffset upToInclusiveUtc,
        TimeZoneInfo tz,
        int maxScan = 5000)
    {
        var start = firstMissedInclusiveUtc.ToUniversalTime();
        var end = upToInclusiveUtc.ToUniversalTime();
        if (start > end) return (0, null, null);

        int count = 0;
        ScheduledOccurrence? first = null, last = null;
        var cursor = start;
        bool inclusive = true;

        while (count < maxScan)
        {
            var occ = ComputeNext(trigger, cursor, tz, inclusive);
            inclusive = false;
            if (occ == null || occ.PlannedUtc > end) break;
            first ??= occ;
            last = occ;
            count++;
            cursor = occ.PlannedUtc;
            if (!trigger.IsRepeating) break;
        }
        return (count, first, last);
    }

    static ScheduledOccurrence? FindNextCalendarOccurrence(
        DateTimeOffset refUtc,
        TimeZoneInfo tz,
        bool inclusive,
        int[] isoDays,
        TimeOnly tod)
    {
        var localRef = TimeZoneInfo.ConvertTime(refUtc, tz).DateTime;
        var baseDate = DateOnly.FromDateTime(localRef).AddDays(-1);
        var daySet = new HashSet<int>(isoDays);

        for (int offset = 0; offset <= 400; offset++)
        {
            var date = baseDate.AddDays(offset);
            if (!daySet.Contains(ToIsoWeekday(date.DayOfWeek))) continue;

            var wall = date.ToDateTime(tod, DateTimeKind.Unspecified);
            if (!TryResolveWallTime(wall, tz, out var utc)) continue; // Skip DST gap
            if (inclusive ? utc >= refUtc : utc > refUtc)
                return new ScheduledOccurrence(utc, BuildLocalTriggerKey(wall), wall);
        }
        return null;
    }

    static ScheduledOccurrence? FindNextIntervalOccurrence(
        DateTimeOffset refUtc,
        TimeZoneInfo tz,
        bool inclusive,
        int[] isoDays,
        TimeOnly windowStart,
        TimeOnly windowEnd,
        int intervalMinutes)
    {
        var localRef = TimeZoneInfo.ConvertTime(refUtc, tz).DateTime;
        var baseDate = DateOnly.FromDateTime(localRef).AddDays(-1);
        var daySet = new HashSet<int>(isoDays);

        int startMin = windowStart.Hour * 60 + windowStart.Minute;
        int endMin = windowEnd.Hour * 60 + windowEnd.Minute;

        for (int offset = 0; offset <= 400; offset++)
        {
            var date = baseDate.AddDays(offset);
            if (!daySet.Contains(ToIsoWeekday(date.DayOfWeek))) continue;

            // Anchor strictly to WindowStart; include start, exclude WindowEnd
            for (int m = startMin; m < endMin; m += intervalMinutes)
            {
                var tod = new TimeOnly(m / 60, m % 60);
                var wall = date.ToDateTime(tod, DateTimeKind.Unspecified);
                if (!TryResolveWallTime(wall, tz, out var utc)) continue; // Skip DST gap
                if (inclusive ? utc >= refUtc : utc > refUtc)
                    return new ScheduledOccurrence(utc, BuildLocalTriggerKey(wall), wall);
            }
        }
        return null;
    }

    internal static bool TryResolveWallTime(DateTime localWall, TimeZoneInfo tz, out DateTimeOffset utc)
    {
        utc = default;
        var unspec = DateTime.SpecifyKind(localWall, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspec)) return false;

        TimeSpan offset;
        if (tz.IsAmbiguousTime(unspec))
        {
            // Choose earliest instant (larger UTC offset, i.e., DST before fallback) consistently.
            var offsets = tz.GetAmbiguousTimeOffsets(unspec);
            offset = offsets[0] >= offsets[^1] ? offsets[0] : offsets[^1];
        }
        else
        {
            offset = tz.GetUtcOffset(unspec);
        }
        utc = new DateTimeOffset(unspec, offset).ToUniversalTime();
        return true;
    }

    internal static string BuildLocalTriggerKey(DateTime localWall) =>
        "local:" + localWall.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    internal static string FormatDays(int[]? days)
    {
        var norm = NormalizeDays(days, defaultAllDays: true);
        if (norm.Length == 7) return "每天";
        if (norm.SequenceEqual([1, 2, 3, 4, 5])) return "周一至周五";
        if (norm.SequenceEqual([6, 7])) return "周末";
        string[] names = ["", "周一", "周二", "周三", "周四", "周五", "周六", "周日"];
        return string.Join("、", norm.Select(d => names[d]));
    }

    internal static string DescribeTrigger(ScheduleTrigger trigger, TimeZoneInfo tz) => trigger.Kind switch
    {
        TriggerKind.Once => $"单次 · {trigger.OnceDate} {trigger.TimeOfDay}",
        TriggerKind.Countdown when trigger.ExpiresAtUtc is long expMs =>
            $"倒计时 · {FormatLocalShort(DateTimeOffset.FromUnixTimeMilliseconds(expMs), DateTimeOffset.UtcNow, tz)}",
        TriggerKind.Countdown => $"倒计时 · {trigger.CountdownMinutes} 分钟后",
        TriggerKind.Daily => $"每天 · {trigger.TimeOfDay}",
        TriggerKind.Weekdays => $"{FormatDays(trigger.DaysOfWeek)} · {trigger.TimeOfDay}",
        TriggerKind.Interval => $"{FormatDays(trigger.DaysOfWeek)} {trigger.WindowStart}–{trigger.WindowEnd} · 每 {trigger.IntervalMinutes} 分钟",
        _ => "未配置计划"
    };

    internal static string DescribeAction(ScheduleAction action) => action.Kind switch
    {
        ActionKind.Reminder => string.IsNullOrWhiteSpace(action.ReminderBody)
            ? "发送桌面提醒"
            : $"提醒「{Truncate(action.ReminderBody, 24)}」",
        ActionKind.PcControl => action.PcCommand switch
        {
            PcControlKind.LockScreen => "锁定本机电脑",
            PcControlKind.TurnOffDisplay => "关闭显示器",
            PcControlKind.SetMute => "设为静音",
            PcControlKind.SetVolume => $"将系统音量设为 {Math.Clamp(action.VolumePercent, 0, 100)}%",
            _ => "电脑控制"
        },
        ActionKind.LaunchAppOrScript => string.IsNullOrWhiteSpace(action.ExecutablePath)
            ? "运行程序或脚本"
            : $"运行 {Path.GetFileName(action.ExecutablePath)}",
        ActionKind.AiBrief => DescribeAiAction(action),
        _ => "未知动作"
    };

    internal static string DescribeTaskRecap(ScheduledTask task, TimeZoneInfo tz) =>
        $"{DescribeTrigger(task.Trigger, tz)}，执行：{DescribeAction(task.Action)}。休眠或退出期间跳过不补跑。";

    internal static string FormatLocalShort(DateTimeOffset utc, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var local = TimeZoneInfo.ConvertTime(utc, tz).DateTime;
        var today = TimeZoneInfo.ConvertTime(nowUtc, tz).Date;
        if (local.Date == today) return "今天 " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today.AddDays(1)) return "明天 " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today.AddDays(-1)) return "昨天 " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    static string DescribeAiAction(ScheduleAction action)
    {
        string engine = action.AiProvider switch
        {
            AiBriefProvider.CustomApi => string.IsNullOrWhiteSpace(action.AiModel) ? "自定义 API" : $"自定义 API · {action.AiModel.Trim()}",
            AiBriefProvider.CodexCli => string.IsNullOrWhiteSpace(action.AiModel) ? "Codex CLI" : $"Codex CLI · {action.AiModel.Trim()}",
            AiBriefProvider.AgyCli => string.IsNullOrWhiteSpace(action.AiModel) ? "AGY CLI" : $"AGY CLI · {action.AiModel.Trim()}",
            _ => "AI 助手"
        };
        if (!string.IsNullOrWhiteSpace(action.CustomPrompt))
        {
            string flat = action.CustomPrompt.Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (flat.Contains("  ", StringComparison.Ordinal)) flat = flat.Replace("  ", " ", StringComparison.Ordinal);
            return $"{engine} · {Truncate(flat, 36)}";
        }
        return $"AI 编排（{engine}）";
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
