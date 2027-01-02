using System.Text.Json;
using System.Text.Json.Serialization;
using DeskHub.Storage;

namespace DeskHub.Sessions;

internal sealed class StoredNotificationState
{
    public int Unread { get; set; }
    public bool Notify { get; set; } = true;
    public List<StoredAlertItem> Alerts { get; set; } = [];
}

internal sealed class StoredAlertItem
{
    public string Source { get; set; } = "";
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string State { get; set; } = "";
    public long Time { get; set; }
    public string Turn { get; set; } = "";
    public string Provider { get; set; } = "";
    public string RequestId { get; set; } = "";
    public long RequestedAt { get; set; }
    public int Questions { get; set; }

    internal static StoredAlertItem FromSession(Session s) => new()
    {
        Source = s.Source,
        Key = s.Key,
        Title = s.Title,
        State = s.State,
        Time = s.Time,
        Turn = s.Turn,
        Provider = s.Provider,
        RequestId = s.RequestId,
        RequestedAt = s.RequestedAt,
        Questions = s.Questions
    };

    internal Session ToSession() => new(
        Source, Key, Title, State, Time, Turn, Provider, RequestId, RequestedAt, Questions);
}

[JsonSerializable(typeof(StoredNotificationState))]
[JsonSerializable(typeof(StoredAlertItem))]
[JsonSerializable(typeof(List<StoredAlertItem>))]
internal partial class NotificationStoreJsonContext : JsonSerializerContext { }

internal static class NotificationStore
{
    internal const int MaxAlerts = 100;
    const string StoreKey = "notifications";

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "notifications.json");

    internal static (Session[] Alerts, int Unread, bool Notify) Load(bool testing)
    {
        if (testing) return ([], 0, true);
        try
        {
            var (found, data, _) = DeskHubDb.Default.LoadOrMigrateJson(
                StoreKey,
                FilePath,
                NotificationStoreJsonContext.Default.StoredNotificationState);
            if (!found || data == null) return ([], 0, true);
            var alerts = data.Alerts.Take(MaxAlerts).Select(a => a.ToSession()).ToArray();
            int unread = Math.Clamp(data.Unread, 0, alerts.Length);
            return (alerts, unread, data.Notify);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ([], 0, true);
        }
    }

    internal static void Save(Session[] alerts, int unread, bool notify)
    {
        try
        {
            var payload = new StoredNotificationState
            {
                Unread = Math.Clamp(unread, 0, Math.Min(alerts.Length, MaxAlerts)),
                Notify = notify,
                Alerts = [.. alerts.Take(MaxAlerts).Select(StoredAlertItem.FromSession)]
            };
            DeskHubDb.Default.SaveJson(StoreKey, payload, NotificationStoreJsonContext.Default.StoredNotificationState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
