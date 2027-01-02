using System.Text;
using System.Text.Json.Nodes;

namespace CloudHub.Providers;

public static class ProviderHttp
{
    public static HttpClient CreateDefaultClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        EnableMultipleHttp2Connections = true
    })
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    public static StringContent JsonContent(JsonObject obj) =>
        new(obj.ToJsonString(), Encoding.UTF8, "application/json");

    public static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    public static JsonObject? FirstChoice(JsonNode? root) =>
        root?["choices"] is JsonArray { Count: > 0 } arr ? arr[0] as JsonObject : null;

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
