using System.Buffers.Binary;

namespace DeskHub.Sessions;

// Numbers are local to this DeskHub instance. No client key, title or turn
// string is copied to the unauthenticated display connection.
internal sealed class ScreenSessions
{
    internal const string Subscription = "deskhub-monitor-v3";
    internal const string NoticeSubscription = "deskhub-monitor-v4";
    internal const string PromptSubscription = "deskhub-monitor-v5";
    internal const int Capacity = 512;
    internal static readonly byte[] Empty = [5, 0, 0, 0, 1, 1];
    readonly Dictionary<string, ushort> numbers = [];
    ushort next;

    internal ushort Number(Session item) => numbers.GetValueOrDefault(item.Key);

    internal byte[] Encode(SessionMonitor monitor)
    {
        var rows = monitor.Rows.Take(Capacity).ToArray();
        var keys = rows.Select(s => s.Key).ToHashSet();
        foreach (var key in numbers.Keys.Where(k => !keys.Contains(k)).ToArray()) numbers.Remove(key);
        var unread = monitor.Alerts.Take(monitor.Unread).Select(s => s.Key).ToHashSet();
        var frame = new byte[6 + rows.Length * 8];
        frame[0] = 5;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), frame.Length - 5);
        frame[5] = 1;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (!numbers.TryGetValue(row.Key, out var number))
            {
                do { next = (ushort)(next % 9999 + 1); } while (numbers.ContainsValue(next));
                numbers.Add(row.Key, number = next);
            }
            var entry = frame.AsSpan(6 + 8 * i, 8);
            BinaryPrimitives.WriteUInt16BigEndian(entry, number);
            int provider = row.Provider switch { "Codex" => 1, "Antigravity" => 2, _ => 0 };
            entry[2] = (byte)(Array.IndexOf(SessionMonitor.Names, row.Source) | (provider << 4));
            int state = row.State switch
            {
                Session.Running => 8, Session.Waiting => 9, "久未更新" => 5,
                _ => Array.IndexOf(ScreenSummary.States, row.State)
            };
            entry[3] = (byte)((state < 0 ? 6 : state) | (unread.Contains(row.Key) ? 128 : 0));
            long seconds = row.Time / 1000;
            BinaryPrimitives.WriteUInt32BigEndian(entry[4..], seconds is > 0 and <= uint.MaxValue ? (uint)seconds : 0);
        }
        return frame;
    }
}
