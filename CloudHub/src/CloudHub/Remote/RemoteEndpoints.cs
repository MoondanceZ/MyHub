using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudHub.Services;
using CloudHub.Storage;

namespace CloudHub.Remote;

public static class RemoteEndpoints
{
    public static void MapRemoteDesktopRelay(
        this WebApplication app,
        RouteGroupBuilder adminGroup,
        Func<HttpContext, string?> extractBearerToken)
    {
        bool AuthorizeDevice(HttpContext ctx, HubDatabase db, AdminAuth auth, out string callerId)
        {
            callerId = "";
            var token = extractBearerToken(ctx);
            if (!string.IsNullOrWhiteSpace(token))
            {
                var dev = db.FindActiveDeviceByTokenHash(AdminAuth.HashDeviceToken(token));
                if (dev == null) return false;
                db.TouchDevice(dev.Id);
                callerId = dev.DeviceId;
                return true;
            }
            if (auth.IsAdminRequest(ctx))
            {
                callerId = "admin";
                return true;
            }
            return false;
        }

        // Unified CloudHub admin overview KPIs
        adminGroup.MapGet("/overview", (HubDatabase db, RemoteRegistry registry, UdpReflectorService stun) =>
        {
            var settings = db.GetSettings();
            var activeRole = db.GetEffectiveRole(settings.ActiveRoleId);
            var devices = db.ListDevices();
            var turns = db.ListRecentTurns(50);
            var hosts = registry.ListHostSummaries();
            var recentSessions = registry.ListRecentSessions();

            return Results.Ok(new
            {
                ok = true,
                service = "CloudHub",
                version = "0.2.0",
                serverTime = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("O"),
                uptimeSeconds = (long)(DateTimeOffset.UtcNow - registry.StartedAt).TotalSeconds,
                remote = new
                {
                    onlineHosts = hosts.Length,
                    activeDesktopSessions = registry.ActiveDesktopSessionCount,
                    activeControlSessions = registry.ActiveControlSessionCount,
                    stunPort = stun.AdvertisedPort,
                    stunListening = stun.ListeningPort > 0,
                    maxRelayKbps = registry.MaxRelayKbps,
                    liveRelayKbps = registry.GetLiveRelayKbps(),
                    stunServers = registry.ExtraStunServers,
                    hosts,
                    recentSessions
                },
                voice = new
                {
                    chatModel = settings.ChatModel,
                    chatApiMode = settings.ChatApiMode,
                    asrProvider = settings.AsrProvider,
                    asrModel = settings.AsrModel,
                    ttsProvider = settings.TtsProvider,
                    ttsModel = settings.TtsModel,
                    ttsVoice = string.IsNullOrWhiteSpace(activeRole.Voice) ? settings.EffectiveTtsVoice() : activeRole.Voice,
                    activeRoleName = activeRole.Name,
                    recentTurnsCount = turns.Count
                },
                devices = new
                {
                    total = devices.Count,
                    active = devices.Count(d => !d.Revoked),
                    revoked = devices.Count(d => d.Revoked)
                }
            });
        });

        // Admin visibility into online PC hosts & recent WAN sessions
        adminGroup.MapGet("/remote/hosts", (RemoteRegistry registry, UdpReflectorService stun) => Results.Ok(new
        {
            ok = true,
            udpPort = stun.AdvertisedPort,
            stunListening = stun.ListeningPort > 0,
            maxRelayKbps = registry.MaxRelayKbps,
            liveRelayKbps = registry.GetLiveRelayKbps(),
            stunServers = registry.ExtraStunServers,
            activeDesktopSessions = registry.ActiveDesktopSessionCount,
            activeControlSessions = registry.ActiveControlSessionCount,
            hosts = registry.ListHostSummaries(),
            recentSessions = registry.ListRecentSessions()
        }));

        // Client endpoint intentionally does NOT enumerate all online hosts to avoid cross-user discovery leaks.
        // Remote pairing requires an explicit match code (hostId + 6-digit PIN) via POST /api/remote/pair,
        // and online status checks use GET /api/remote/hosts/{hostId}/status for already-paired hostIds.
        app.MapGet("/api/remote/hosts", (
            HttpContext ctx,
            HubDatabase db,
            AdminAuth auth,
            RemoteRegistry registry,
            UdpReflectorService stun) =>
        {
            if (!AuthorizeDevice(ctx, db, auth, out _)) return Results.Unauthorized();
            return Results.Ok(new
            {
                ok = true,
                discoveryDisabled = true,
                udpPort = stun.AdvertisedPort,
                maxRelayKbps = registry.MaxRelayKbps,
                hosts = Array.Empty<object>()
            });
        });

        // Client pairs with an online DeskHub host remotely via CloudHub using 6-digit PIN
        app.MapPost("/api/remote/pair", async (
            RemoteCloudPairRequest req,
            HttpContext ctx,
            HubDatabase db,
            AdminAuth auth,
            RemoteRegistry registry,
            UdpReflectorService stun) =>
        {
            if (!AuthorizeDevice(ctx, db, auth, out _)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.HostId) || string.IsNullOrWhiteSpace(req.Pin))
                return Results.BadRequest(new { ok = false, error = "hostId 与 6 位 PIN 码不能为空" });

            var host = registry.GetHost(req.HostId);
            if (host == null)
                return Results.NotFound(new { ok = false, error = "目标电脑当前未连接 CloudHub" });

            var deviceId = string.IsNullOrWhiteSpace(req.DeviceId) ? "mobile" : req.DeviceId.Trim();
            var deviceName = string.IsNullOrWhiteSpace(req.DeviceName) ? "MobileHub" : req.DeviceName.Trim();
            var resp = await registry.RequestCloudPairAsync(host, req.Pin.Trim(), deviceId, deviceName, ctx.RequestAborted);
            if (resp == null)
                return Results.StatusCode(StatusCodes.Status504GatewayTimeout);

            bool ok = resp["ok"]?.GetValue<bool>() == true;
            if (!ok)
            {
                var err = resp["error"]?.GetValue<string>() ?? "6 位配对码不正确";
                return Results.Json(new { ok = false, error = err }, statusCode: StatusCodes.Status403Forbidden);
            }

            return Results.Ok(new
            {
                ok = true,
                token = resp["token"]?.GetValue<string>() ?? "",
                hostId = resp["hostId"]?.GetValue<string>() ?? host.HostId,
                name = resp["name"]?.GetValue<string>() ?? host.HostName,
                ip = resp["ip"]?.GetValue<string>() ?? (host.LanIps.LastOrDefault() ?? ""),
                port = resp["port"]?.GetValue<int>() ?? 8765,
                udpPort = stun.AdvertisedPort
            });
        });

        // Client checks whether a paired DeskHub host is online in CloudHub
        app.MapGet("/api/remote/hosts/{hostId}/status", (
            string hostId,
            HttpContext ctx,
            HubDatabase db,
            AdminAuth auth,
            RemoteRegistry registry,
            UdpReflectorService stun) =>
        {
            if (!AuthorizeDevice(ctx, db, auth, out _)) return Results.Unauthorized();
            var host = registry.GetHost(hostId);
            if (host == null)
            {
                return Results.Ok(new
                {
                    ok = true,
                    online = false,
                    hostId,
                    udpPort = stun.AdvertisedPort,
                    maxRelayKbps = registry.MaxRelayKbps
                });
            }

            JsonNode? monitorsNode = null;
            try { monitorsNode = JsonNode.Parse(host.MonitorsJson); } catch { }

            return Results.Ok(new
            {
                ok = true,
                online = true,
                hostId = host.HostId,
                name = host.HostName,
                allowRemoteControl = host.AllowRemoteControl,
                lanIps = host.LanIps,
                monitors = monitorsNode ?? new JsonArray(),
                udpPort = stun.AdvertisedPort,
                maxRelayKbps = registry.MaxRelayKbps,
                stunServers = registry.ExtraStunServers,
                serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
        });

        // Client initiates a WAN remote desktop OR persistent E2EE control session with an online DeskHub host
        app.MapPost("/api/remote/sessions", async (
            RemoteSessionCreateRequest req,
            HttpContext ctx,
            HubDatabase db,
            AdminAuth auth,
            RemoteRegistry registry,
            UdpReflectorService stun) =>
        {
            if (!AuthorizeDevice(ctx, db, auth, out _)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.HostId))
                return Results.BadRequest(new { ok = false, error = "hostId 不能为空" });

            var host = registry.GetHost(req.HostId);
            if (host == null)
                return Results.NotFound(new { ok = false, error = "目标电脑当前未连接 CloudHub 云端中继" });

            var deviceId = string.IsNullOrWhiteSpace(req.DeviceId) ? "mobile" : req.DeviceId.Trim();
            var deviceName = string.IsNullOrWhiteSpace(req.DeviceName) ? "MobileHub" : req.DeviceName.Trim();
            var room = registry.CreateSession(host.HostId, host.HostName, deviceId, deviceName, req.Kind);

            var inviteJson = JsonSerializer.Serialize(new
            {
                type = "session_invite",
                sessionId = room.SessionId,
                kind = room.Kind,
                deviceId,
                deviceName,
                udpPort = stun.AdvertisedPort,
                maxRelayKbps = registry.MaxRelayKbps,
                stunServers = registry.ExtraStunServers
            });

            var sent = await host.SendJsonAsync(inviteJson, ctx.RequestAborted);
            if (!sent)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            return Results.Ok(new
            {
                ok = true,
                sessionId = room.SessionId,
                kind = room.Kind,
                hostId = host.HostId,
                hostName = host.HostName,
                udpPort = stun.AdvertisedPort,
                maxRelayKbps = registry.MaxRelayKbps,
                stunServers = registry.ExtraStunServers
            });
        });

        // DeskHub persistent control WebSocket for online presence + incoming session invites
        app.Map("/ws/remote/host", async (
            HttpContext ctx,
            HubDatabase db,
            AdminAuth auth,
            RemoteRegistry registry,
            UdpReflectorService stun) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (!AuthorizeDevice(ctx, db, auth, out _))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var hostId = (ctx.Request.Query["hostId"].FirstOrDefault() ?? "").Trim();
            var hostName = (ctx.Request.Query["name"].FirstOrDefault() ?? "DeskHub").Trim();
            if (string.IsNullOrWhiteSpace(hostId))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var registered = new RegisteredRemoteHost
            {
                HostId = hostId,
                HostName = string.IsNullOrWhiteSpace(hostName) ? "DeskHub" : hostName,
                Socket = ws
            };
            registry.RegisterHost(registered);

            await registered.SendJsonAsync(JsonSerializer.Serialize(new
            {
                type = "registered",
                hostId,
                udpPort = stun.AdvertisedPort,
                maxRelayKbps = registry.MaxRelayKbps,
                stunServers = registry.ExtraStunServers
            }), ctx.RequestAborted);

            var recvBuf = new byte[16 * 1024];
            using var msgBuf = new MemoryStream();
            try
            {
                while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                {
                    msgBuf.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(recvBuf, ctx.RequestAborted);
                        if (res.MessageType == WebSocketMessageType.Close) goto hostDone;
                        msgBuf.Write(recvBuf, 0, res.Count);
                        if (msgBuf.Length > 256 * 1024) break;
                    } while (!res.EndOfMessage);

                    registered.LastSeenAt = DateTimeOffset.UtcNow;
                    if (res.MessageType != WebSocketMessageType.Text) continue;

                    var obj = JsonNode.Parse(Encoding.UTF8.GetString(msgBuf.GetBuffer(), 0, (int)msgBuf.Length))?.AsObject();
                    var type = obj?["type"]?.GetValue<string>() ?? "";
                    switch (type)
                    {
                        case "register":
                        case "state":
                            if (obj?["name"]?.GetValue<string>() is { Length: > 0 } nm) registered.HostName = nm.Trim();
                            if (obj?["allowRemoteControl"] is JsonValue arc && arc.TryGetValue<bool>(out var b))
                                registered.AllowRemoteControl = b;
                            if (obj?["monitors"] is JsonArray monArr)
                                registered.MonitorsJson = monArr.ToJsonString();
                            if (obj?["lanIps"] is JsonArray ipArr)
                                registered.LanIps = ipArr.Select(x => x?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                            break;

                        case "ping":
                            var ts = obj?["ts"]?.GetValue<long>() ?? 0;
                            await registered.SendJsonAsync(JsonSerializer.Serialize(new
                            {
                                type = "pong",
                                ts,
                                serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                            }), ctx.RequestAborted);
                            break;

                        case "cloud_pair_response":
                            if (obj != null && obj["reqId"]?.GetValue<string>() is { Length: > 0 } pairReqId)
                            {
                                registry.CompleteCloudPairResponse(pairReqId, obj);
                            }
                            break;
                    }
                }
            }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { }
            hostDone:
            registry.UnregisterHost(hostId, ws);
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }
        });

        // Session rendezvous room: Phase 1 JSON signaling -> Phase 2 (optional) E2EE binary/text relay
        app.Map("/ws/remote/session/{sessionId}", async (
            string sessionId,
            HttpContext ctx,
            HubDatabase db,
            AdminAuth auth,
            RemoteRegistry registry) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (!AuthorizeDevice(ctx, db, auth, out _))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var role = (ctx.Request.Query["role"].FirstOrDefault() ?? "").Trim().ToLowerInvariant();
            if (role is not ("host" or "client"))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            bool isHost = role == "host";

            var room = registry.GetSession(sessionId);
            if (room == null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var (attached, buffered, peerPresent) = await registry.AttachPeerAsync(room, isHost, ws, ctx.RequestAborted);
            if (!attached)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "role_taken", CancellationToken.None); } catch { }
                return;
            }

            var myLock = isHost ? room.HostSendLock : room.ClientSendLock;
            var readyMsg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "room_ready",
                sessionId = room.SessionId,
                kind = room.Kind,
                role,
                peerPresent,
                maxRelayKbps = registry.MaxRelayKbps
            }));
            await RemoteRegistry.SendSocketAsync(ws, myLock, WebSocketMessageType.Text, readyMsg, ctx.RequestAborted);

            foreach (var pending in buffered)
            {
                await RemoteRegistry.SendSocketAsync(ws, myLock, WebSocketMessageType.Text, Encoding.UTF8.GetBytes(pending), ctx.RequestAborted);
            }

            var recvBuf = new byte[64 * 1024];
            using var msgBuf = new MemoryStream();
            const int MaxRelayFrameBytes = 4 * 1024 * 1024;

            try
            {
                while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                {
                    msgBuf.SetLength(0);
                    bool oversized = false;
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(recvBuf, ctx.RequestAborted);
                        if (res.MessageType == WebSocketMessageType.Close) goto roomDone;
                        if (!oversized && msgBuf.Length + res.Count <= MaxRelayFrameBytes)
                            msgBuf.Write(recvBuf, 0, res.Count);
                        else
                            oversized = true;
                    } while (!res.EndOfMessage);

                    if (oversized) continue;

                    if (res.MessageType == WebSocketMessageType.Binary)
                    {
                        if (!Volatile.Read(ref room.RelayActive))
                            await registry.ActivateRelayAsync(room, ctx.RequestAborted);
                        var slice = new ReadOnlyMemory<byte>(msgBuf.GetBuffer(), 0, (int)msgBuf.Length);
                        await registry.ForwardRelayFrameAsync(room, isHost, WebSocketMessageType.Binary, slice, ctx.RequestAborted);
                        continue;
                    }

                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        if (!Volatile.Read(ref room.RelayActive))
                        {
                            var text = Encoding.UTF8.GetString(msgBuf.GetBuffer(), 0, (int)msgBuf.Length);
                            try
                            {
                                var node = JsonNode.Parse(text)?.AsObject();
                                var t = node?["type"]?.GetValue<string>() ?? "";
                                if (t == "enter_relay")
                                {
                                    await registry.ActivateRelayAsync(room, ctx.RequestAborted);
                                    continue;
                                }
                                if (t == "p2p_established")
                                {
                                    registry.MarkP2pEstablished(room);
                                    await registry.ForwardSignalingAsync(room, isHost, text, ctx.RequestAborted);
                                    continue;
                                }
                            }
                            catch { }
                            await registry.ForwardSignalingAsync(room, isHost, text, ctx.RequestAborted);
                        }
                        else
                        {
                            var slice = new ReadOnlyMemory<byte>(msgBuf.GetBuffer(), 0, (int)msgBuf.Length);
                            await registry.ForwardRelayFrameAsync(room, isHost, WebSocketMessageType.Text, slice, ctx.RequestAborted);
                        }
                    }
                }
            }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { }
            roomDone:
            await registry.DetachPeerAsync(room, isHost, ws);
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }
        });
    }
}

public sealed record RemoteSessionCreateRequest(string HostId, string? DeviceId, string? DeviceName, string? Kind = "desktop");

public sealed record RemoteCloudPairRequest(string HostId, string Pin, string? DeviceId, string? DeviceName);
