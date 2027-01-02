using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using CloudHub.Models;
using CloudHub.Providers;
using Xunit;

namespace CloudHub.Tests;

public sealed class ApiAndWebSocketTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"vh-api-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public ApiAndWebSocketTests()
    {
        Environment.SetEnvironmentVariable("CLOUDHUB_DATA_DIR", _dataDir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.ConfigureServices(services =>
            {
                services.RemoveAll<IAsrProvider>();
                services.RemoveAll<IChatProvider>();
                services.RemoveAll<ITtsProvider>();
                services.AddSingleton<IAsrProvider>(new StubAsr());
                services.AddSingleton<IChatProvider>(new StubChat());
                services.AddSingleton<ITtsProvider>(new StubTts());
            });
        });
    }

    [Fact]
    public async Task EndToEnd_AuthDeviceTokenAndWebSocketVoiceTurn()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        var health = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // Protected endpoint rejects anonymous requests
        var unauth = await client.GetAsync("/api/admin/settings");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Setup admin password (sets session cookie)
        var setup = await client.PostAsJsonAsync("/api/auth/setup", new { password = "strong-password-123" });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);

        // Create a device token
        var devResp = await client.PostAsJsonAsync("/api/admin/devices", new DeviceCreateRequest("测试桌面屏", "C4:9E:7E:1E:12:18", "default"));
        Assert.Equal(HttpStatusCode.OK, devResp.StatusCode);
        var created = await devResp.Content.ReadFromJsonAsync<DeviceCreateResponse>();
        Assert.NotNull(created);
        Assert.StartsWith("ch_", created!.PlaintextToken);

        // Connect WebSocket with device bearer token
        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {created.PlaintextToken}";
            req.Headers["X-Device-Id"] = "C4:9E:7E:1E:12:18";
        };

        using var ws = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws/voice"), CancellationToken.None);
        var readyMsg = await ReceiveTextAsync(ws);
        Assert.Equal("ready", JsonNode.Parse(readyMsg)?["type"]?.GetValue<string>());

        // Send text turn requesting TTS audio
        await SendTextAsync(ws, """{"type":"text_turn","text":"你好桌面屏","tts":true}""");

        bool gotText = false, gotDone = false;
        int binaryBytes = 0;
        var buf = new byte[16 * 1024];
        while (!gotDone)
        {
            var res = await ws.ReceiveAsync(buf, CancellationToken.None);
            if (res.MessageType == WebSocketMessageType.Binary)
            {
                binaryBytes += res.Count;
            }
            else if (res.MessageType == WebSocketMessageType.Text)
            {
                var node = JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, res.Count));
                var t = node?["type"]?.GetValue<string>();
                if (t == "text" && node?["final"]?.GetValue<bool>() == true) gotText = true;
                if (t == "done") gotDone = true;
            }
        }

        Assert.True(gotText);
        Assert.True(binaryBytes > 0);

        // Confirm SQLite logged the turn
        var turns = await client.GetFromJsonAsync<List<TurnRecord>>("/api/admin/turns?limit=10");
        Assert.NotNull(turns);
        Assert.Single(turns!);
        Assert.Equal("你好桌面屏", turns[0].UserText);

        // Test Device HTTP streaming API (/api/device/probe and /api/device/voice-turn)
        using var probeReq = new HttpRequestMessage(HttpMethod.Post, "/api/device/probe");
        probeReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", created.PlaintextToken);
        var probeResp = await client.SendAsync(probeReq);
        Assert.Equal(HttpStatusCode.OK, probeResp.StatusCode);
        var probeJson = JsonNode.Parse(await probeResp.Content.ReadAsStringAsync());
        Assert.True(probeJson?["ok"]?.GetValue<bool>());

        using var turnReq = new HttpRequestMessage(HttpMethod.Post, "/api/device/voice-turn?tts=1&text=%E4%BD%A0%E5%A5%BD");
        turnReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", created.PlaintextToken);
        turnReq.Headers.Add("X-Device-Id", "C4:9E:7E:1E:12:18");
        var turnResp = await client.SendAsync(turnReq);
        Assert.Equal(HttpStatusCode.OK, turnResp.StatusCode);
        var streamBytes = await turnResp.Content.ReadAsByteArrayAsync();
        bool sawText = false, sawAudio = false, sawDone = false;
        int off = 0;
        while (off + 5 <= streamBytes.Length)
        {
            byte fType = streamBytes[off];
            int fLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(streamBytes.AsSpan(off + 1, 4));
            off += 5;
            Assert.True(off + fLen <= streamBytes.Length);
            if (fType == 3 && fLen > 0) sawText = true;
            if (fType == 4 && fLen > 0) sawAudio = true;
            if (fType == 7) sawDone = true;
            off += fLen;
        }
        Assert.True(sawText && sawAudio && sawDone);
    }

    private static async Task SendTextAsync(WebSocket ws, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket ws)
    {
        var buf = new byte[4096];
        var res = await ws.ReceiveAsync(buf, CancellationToken.None);
        return Encoding.UTF8.GetString(buf, 0, res.Count);
    }

    public void Dispose()
    {
        _factory.Dispose();
        Environment.SetEnvironmentVariable("CLOUDHUB_DATA_DIR", null);
        try { Directory.Delete(_dataDir, true); } catch { }
    }

    private sealed class StubAsr : IAsrProvider
    {
        public Task<string?> TranscribeWavAsync(AiSettings s, byte[] wav, CancellationToken ct) => Task.FromResult<string?>("你好");
        public Task<ProbeStatus> ProbeAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ProbeStatus(true, "ok", 1));
    }

    private sealed class StubChat : IChatProvider
    {
        public Task<ChatStreamResult> StreamChatAsync(AiSettings s, JsonArray m, JsonArray? t, Action<string> onUpdate, CancellationToken ct)
        {
            const string reply = "你好，CloudHub 云端中枢已经连通！";
            onUpdate(reply);
            return Task.FromResult(new ChatStreamResult(reply, [], 12));
        }
        public Task<ModelListResult> ListModelsAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ModelListResult(true, [], "ok", 1));
        public Task<ProbeStatus> ProbeAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ProbeStatus(true, "ok", 1));
    }

    private sealed class StubTts : ITtsProvider
    {
        public async Task SynthesizeStreamAsync(AiSettings s, string v, string text, Func<byte[], Task> onPcm24kChunk, CancellationToken ct)
        {
            await onPcm24kChunk(new byte[600]);
        }
        public Task<ProbeStatus> ProbeAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ProbeStatus(true, "ok", 1));
    }
}
