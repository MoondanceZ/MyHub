namespace DeskHub.Sessions;

internal sealed class SessionTracker(long started)
{
    readonly Dictionary<string, Session> previous = [];
    readonly Dictionary<string, string> delivered = [];
    readonly Dictionary<string, (string Turn, HashSet<string> Requests)> prompted = [];

    internal static Session[] Merge(IEnumerable<Session> sessions, long now) => sessions
        .OrderByDescending(s => s.RequestId != "" && now - s.Time <= 30 * 60_000)
        .ThenByDescending(s => s.Time).ThenByDescending(s => s.Source == "Orca")
        .DistinctBy(s => s.Key)
        .Select(s => s.Active && now - s.Time > 30 * 60_000 ? s with { State = "久未更新" } : s)
        .OrderByDescending(s => s.Active).ThenByDescending(s => s.Time).ToArray();

    internal Session[] Observe(IEnumerable<Session> sessions)
    {
        List<Session> alerts = [];
        foreach (var item in sessions)
        {
            previous.TryGetValue(item.Key, out var old);
            if (item.State == Session.Unknown || (old != null && old.Time > item.Time && item.RequestId == "")) continue;
            previous[item.Key] = item;
            if (item.State == Session.Waiting)
            {
                if (item.RequestId != "")
                {
                    if (!prompted.TryGetValue(item.Key, out var seen) || seen.Turn != item.Turn)
                        prompted[item.Key] = seen = (item.Turn, []);
                    if (!seen.Requests.Add(item.RequestId)) continue;
                }
                else if (old?.State == Session.Waiting && old.Turn == item.Turn) continue;
                if ((item.RequestedAt > 0 ? item.RequestedAt : item.Time) >= started) alerts.Add(item);
                continue;
            }
            if (item.Time < started) continue;
            var finished = item;
            if (item.State == Session.Ended || (item.State == Session.Idle && item.Source == "Antigravity"))
            {
                bool freshInput = long.TryParse(item.Turn, out long input) && input >= started;
                if (old?.Active != true && !freshInput) continue;
                finished = item with { State = Session.Ended };
            }
            else if (item.State != Session.Complete) continue;
            string turn = item.Turn is "" or "0" ? item.Time.ToString() : item.Turn;
            if (delivered.GetValueOrDefault(item.Key) == turn) continue;
            delivered[item.Key] = turn;
            alerts.Add(finished);
        }
        return alerts.ToArray();
    }
}
