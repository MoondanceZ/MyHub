using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using CloudHub.Models;
using CloudHub.Remote;
using Xunit;

namespace CloudHub.Tests;

public sealed class RemoteRelayTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"vh-remote-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public RemoteRelayTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseEnvironment("Testing").UseSetting("CloudHub:DataDir", _dataDir));
    }

    [Fact]
    public void StunReflector_BuildsValidRfc5389BindingResponse_Ipv4()
    {
        var req = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), UdpReflectorService.StunBindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4, 4), UdpReflectorService.StunMagicCookie);
        for (int i = 0; i < 12; i++) req[8 + i] = (byte)(i + 1);

        var ep = new IPEndPoint(IPAddress.Parse("113.87.42.99"), 51234);
        Assert.True(UdpReflectorService.TryBuildStunBindingResponse(req, ep, out var resp));
        Assert.Equal(44, resp.Length);
        Assert.Equal(UdpReflectorService.StunBindingResponse, BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(0, 2)));
        Assert.Equal(UdpReflectorService.StunMagicCookie, BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(4, 4)));
        Assert.Equal(req[8..20], resp[8..20]);

        // Decode XOR-MAPPED-ADDRESS
        ushort attrType = BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(20, 2));
        Assert.Equal(UdpReflectorService.AttrXorMappedAddress, attrType);
        ushort xPort = BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(26, 2));
        uint xIp = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(28, 4));
        Assert.Equal((ushort)51234, (ushort)(xPort ^ (UdpReflectorService.StunMagicCookie >> 16)));
        var decodedIpBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(decodedIpBytes, xIp ^ UdpReflectorService.StunMagicCookie);
        Assert.Equal(IPAddress.Parse("113.87.42.99"), new IPAddress(decodedIpBytes));
    }

    [Fact]
    public async Task EndToEnd_HostRegister_Signaling_AndRelayFallback()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        // Unauthorized status check must fail
        var unauth = await client.GetAsync("/api/remote/hosts/host-abc/status");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Setup admin + issue device token
        var setup = await client.PostAsJsonAsync("/api/auth/setup", new { password = "strong-password-123" });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var devResp = await client.PostAsJsonAsync("/api/admin/devices", new DeviceCreateRequest("DeskHub PC", "pc-01", "default"));
        var created = await devResp.Content.ReadFromJsonAsync<DeviceCreateResponse>();
        Assert.NotNull(created);
        var token = created!.PlaintextToken;

        // Host offline initially
        using var statusOfflineReq = new HttpRequestMessage(HttpMethod.Get, "/api/remote/hosts/host-abc/status");
        statusOfflineReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var statusOffline = JsonNode.Parse(await (await client.SendAsync(statusOfflineReq)).Content.ReadAsStringAsync());
        Assert.False(statusOffline?["online"]?.GetValue<bool>());

        // Host connects on /ws/remote/host
        var wsClient = _factory.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {token}";
        using var hostControlWs = await wsClient.ConnectAsync(
            new Uri(_factory.Server.BaseAddress, "/ws/remote/host?hostId=host-abc&name=StudioPC"),
            CancellationToken.None);

        var regMsg = JsonNode.Parse(await ReceiveTextAsync(hostControlWs));
        Assert.Equal("registered", regMsg?["type"]?.GetValue<string>());

        await SendTextAsync(hostControlWs, """{"type":"register","name":"StudioPC","allowRemoteControl":true,"lanIps":["192.168.1.50"],"monitors":[{"index":0,"width":2560,"height":1440}]}""");
        await Task.Delay(50);

        // Host online now
        using var statusOnlineReq = new HttpRequestMessage(HttpMethod.Get, "/api/remote/hosts/host-abc/status");
        statusOnlineReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var statusOnline = JsonNode.Parse(await (await client.SendAsync(statusOnlineReq)).Content.ReadAsStringAsync());
        Assert.True(statusOnline?["online"]?.GetValue<bool>());
        Assert.Equal("StudioPC", statusOnline?["name"]?.GetValue<string>());

        // Client creates remote session
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/remote/sessions")
        {
            Content = JsonContent.Create(new RemoteSessionCreateRequest("host-abc", "phone-1", "Pixel 9"))
        };
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var createResp = await client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        var createJson = JsonNode.Parse(await createResp.Content.ReadAsStringAsync());
        var sessionId = createJson?["sessionId"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(sessionId));

        // Host receives session_invite on control WS
        var invite = JsonNode.Parse(await ReceiveTextAsync(hostControlWs));
        Assert.Equal("session_invite", invite?["type"]?.GetValue<string>());
        Assert.Equal(sessionId, invite?["sessionId"]?.GetValue<string>());

        // Both join /ws/remote/session/{sessionId}
        using var hostRoomWs = await wsClient.ConnectAsync(
            new Uri(_factory.Server.BaseAddress, $"/ws/remote/session/{sessionId}?role=host"),
            CancellationToken.None);
        var hostReady = JsonNode.Parse(await ReceiveTextAsync(hostRoomWs));
        Assert.Equal("room_ready", hostReady?["type"]?.GetValue<string>());

        using var clientRoomWs = await wsClient.ConnectAsync(
            new Uri(_factory.Server.BaseAddress, $"/ws/remote/session/{sessionId}?role=client"),
            CancellationToken.None);
        var clientReady = JsonNode.Parse(await ReceiveTextAsync(clientRoomWs));
        Assert.Equal("room_ready", clientReady?["type"]?.GetValue<string>());
        Assert.True(clientReady?["peerPresent"]?.GetValue<bool>());

        var peerJoined = JsonNode.Parse(await ReceiveTextAsync(hostRoomWs));
        Assert.Equal("peer_joined", peerJoined?["type"]?.GetValue<string>());

        // Signaling exchange
        await SendTextAsync(clientRoomWs, """{"type":"sig_hello","pub":"abc"}""");
        var forwarded = JsonNode.Parse(await ReceiveTextAsync(hostRoomWs));
        Assert.Equal("sig_hello", forwarded?["type"]?.GetValue<string>());
        Assert.Equal("abc", forwarded?["pub"]?.GetValue<string>());

        // Transition to relay fallback & verify binary forwarding
        await SendTextAsync(clientRoomWs, """{"type":"enter_relay"}""");
        var hostRelayActive = JsonNode.Parse(await ReceiveTextAsync(hostRoomWs));
        var clientRelayActive = JsonNode.Parse(await ReceiveTextAsync(clientRoomWs));
        Assert.Equal("relay_active", hostRelayActive?["type"]?.GetValue<string>());
        Assert.Equal("relay_active", clientRelayActive?["type"]?.GetValue<string>());

        var sampleCiphertext = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4 };
        await hostRoomWs.SendAsync(sampleCiphertext, WebSocketMessageType.Binary, true, CancellationToken.None);
        var recvBuf = new byte[64];
        var binRes = await clientRoomWs.ReceiveAsync(recvBuf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Binary, binRes.MessageType);
        Assert.Equal(sampleCiphertext, recvBuf[..binRes.Count]);

        // Bursting > MaxRelayKbps * 1.5 bytes/s must smoothly pace instead of silently dropping mid-GOP P-frames.
        const int burstFrames = 14;
        const int burstFrameBytes = 80 * 1024; // 14 * 80KB = 1.12MB > 843KB/s burst threshold at 4500kbps
        var sendBurstTask = Task.Run(async () =>
        {
            for (int i = 0; i < burstFrames; i++)
            {
                var frame = new byte[burstFrameBytes];
                BinaryPrimitives.WriteInt32BigEndian(frame, i);
                await hostRoomWs.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
        });

        var bigRecv = new byte[burstFrameBytes + 1024];
        using var burstCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (int expected = 0; expected < burstFrames; expected++)
        {
            int total = 0;
            ValueWebSocketReceiveResult r;
            do
            {
                r = await clientRoomWs.ReceiveAsync(bigRecv.AsMemory(total), burstCts.Token);
                Assert.Equal(WebSocketMessageType.Binary, r.MessageType);
                total += r.Count;
            } while (!r.EndOfMessage);
            Assert.Equal(burstFrameBytes, total);
            Assert.Equal(expected, BinaryPrimitives.ReadInt32BigEndian(bigRecv.AsSpan(0, 4)));
        }
        await sendBurstTask;

        // Verify WAN relay control/audio envelopes (13B header + ciphertext + 16B tag) bypass video pacing cleanly
        byte[] BuildWanEnvelope(byte channel, int bodyLen)
        {
            var buf = new byte[13 + bodyLen + 16];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0xCAFEBABEu);
            buf[4] = channel;
            return buf;
        }
        var ctrlEnv = BuildWanEnvelope(1, 32);
        var audioEnv = BuildWanEnvelope(4, 160);
        await hostRoomWs.SendAsync(ctrlEnv, WebSocketMessageType.Binary, true, CancellationToken.None);
        await hostRoomWs.SendAsync(audioEnv, WebSocketMessageType.Binary, true, CancellationToken.None);
        var envRecv = new byte[256];
        var rCtrl = await clientRoomWs.ReceiveAsync(envRecv, burstCts.Token);
        Assert.Equal(ctrlEnv.Length, rCtrl.Count);
        Assert.Equal(1, envRecv[4]);
        var rAudio = await clientRoomWs.ReceiveAsync(envRecv, burstCts.Token);
        Assert.Equal(audioEnv.Length, rAudio.Count);
        Assert.Equal(4, envRecv[4]);

        // Also test control session kind + CloudHub admin overview endpoint
        using var ctrlCreateReq = new HttpRequestMessage(HttpMethod.Post, "/api/remote/sessions")
        {
            Content = JsonContent.Create(new RemoteSessionCreateRequest("host-abc", "phone-1", "Pixel 9", "control"))
        };
        ctrlCreateReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var ctrlCreateResp = await client.SendAsync(ctrlCreateReq);
        Assert.Equal(HttpStatusCode.OK, ctrlCreateResp.StatusCode);
        var ctrlJson = JsonNode.Parse(await ctrlCreateResp.Content.ReadAsStringAsync());
        Assert.Equal("control", ctrlJson?["kind"]?.GetValue<string>());

        var ctrlInvite = JsonNode.Parse(await ReceiveTextAsync(hostControlWs));
        Assert.Equal("session_invite", ctrlInvite?["type"]?.GetValue<string>());
        Assert.Equal("control", ctrlInvite?["kind"]?.GetValue<string>());

        var overviewResp = await client.GetAsync("/api/admin/overview");
        Assert.Equal(HttpStatusCode.OK, overviewResp.StatusCode);
        var overview = JsonNode.Parse(await overviewResp.Content.ReadAsStringAsync());
        Assert.Equal("CloudHub", overview?["service"]?.GetValue<string>());
        Assert.Equal(1, overview?["remote"]?["onlineHosts"]?.GetValue<int>());
        Assert.Equal(1, overview?["remote"]?["activeControlSessions"]?.GetValue<int>());
        Assert.Equal(1, overview?["remote"]?["activeDesktopSessions"]?.GetValue<int>());
        var recentSessions = overview?["remote"]?["recentSessions"]?.AsArray();
        Assert.NotNull(recentSessions);
        Assert.True(recentSessions!.Count >= 2);
        Assert.All(recentSessions, item =>
        {
            var startedAt = item?["startedAt"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(startedAt));
            Assert.True(DateTimeOffset.TryParse(startedAt, out _));
        });

        // Client /api/remote/hosts must NOT enumerate online hosts (prevents cross-user discovery leaks),
        // while explicit match-code pairing (/api/remote/pair with hostId + 6-digit PIN) continues working.
        using var listReq = new HttpRequestMessage(HttpMethod.Get, "/api/remote/hosts");
        listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var listResp = await client.SendAsync(listReq);
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listJson = JsonNode.Parse(await listResp.Content.ReadAsStringAsync());
        Assert.True(listJson?["discoveryDisabled"]?.GetValue<bool>());
        Assert.Equal(0, listJson?["hosts"]?.AsArray().Count);

        using var pairReq = new HttpRequestMessage(HttpMethod.Post, "/api/remote/pair")
        {
            Content = JsonContent.Create(new RemoteCloudPairRequest("host-abc", "123456", "phone-2", "RemotePhone"))
        };
        pairReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var pairHttpTask = client.SendAsync(pairReq);

        var hostPairPrompt = JsonNode.Parse(await ReceiveTextAsync(hostControlWs));
        Assert.Equal("cloud_pair_request", hostPairPrompt?["type"]?.GetValue<string>());
        Assert.Equal("123456", hostPairPrompt?["pin"]?.GetValue<string>());
        var pairReqId = hostPairPrompt?["reqId"]?.GetValue<string>() ?? "";
        await SendTextAsync(hostControlWs, $$"""{"type":"cloud_pair_response","reqId":"{{pairReqId}}","ok":true,"token":"pair-tok-xyz","hostId":"host-abc","name":"StudioPC","ip":"192.168.1.50","port":8765}""");

        var pairResp = await pairHttpTask;
        Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
        var pairJson = JsonNode.Parse(await pairResp.Content.ReadAsStringAsync());
        Assert.True(pairJson?["ok"]?.GetValue<bool>());
        Assert.Equal("pair-tok-xyz", pairJson?["token"]?.GetValue<string>());
        Assert.Equal(8765, pairJson?["port"]?.GetValue<int>());
    }

    private static Task SendTextAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<string> ReceiveTextAsync(WebSocket ws)
    {
        var buf = new byte[16 * 1024];
        var res = await ws.ReceiveAsync(buf, CancellationToken.None);
        return Encoding.UTF8.GetString(buf, 0, res.Count);
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, true); } catch { }
    }
}
