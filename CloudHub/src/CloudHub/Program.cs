using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.StaticFiles;
using CloudHub.Audio;
using CloudHub.Models;
using CloudHub.Providers;
using CloudHub.Remote;
using CloudHub.Services;
using CloudHub.Storage;

var builder = WebApplication.CreateBuilder(args);

var dataDir = builder.Configuration["CloudHub:DataDir"]
    ?? Environment.GetEnvironmentVariable("CLOUDHUB_DATA_DIR")
    ?? Path.Combine(AppContext.BaseDirectory, "data");
var dbPath = Path.Combine(dataDir, "cloudhub.db");

builder.Services.AddSingleton(new HubDatabase(dbPath));
builder.Services.AddSingleton<AdminAuth>();
builder.Services.AddSingleton<BuiltinTools>();
builder.Services.AddSingleton(_ => ProviderHttp.CreateDefaultClient());
builder.Services.AddSingleton<IAsrProvider, MultiAsrProvider>();
builder.Services.AddSingleton<IChatProvider, OpenAiCompatibleChatProvider>();
builder.Services.AddSingleton<ITtsProvider, MultiTtsProvider>();
builder.Services.AddSingleton<VoiceOrchestrator>();
builder.Services.AddSingleton<RemoteRegistry>();
builder.Services.AddSingleton<UdpReflectorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UdpReflectorService>());

var app = builder.Build();

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(25) });
app.UseDefaultFiles();
var staticContentTypes = new FileExtensionContentTypeProvider();
staticContentTypes.Mappings[".apk"] = "application/vnd.android.package-archive";
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = staticContentTypes });

// --- Public health & auth ---
var appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0.0";
app.MapGet("/api/health", () => Results.Ok(new
{
    ok = true,
    service = "CloudHub",
    version = appVersion,
    time = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("O")
}));

app.MapGet("/api/auth/status", (HttpContext ctx, AdminAuth auth) => Results.Ok(new
{
    initialized = auth.IsInitialized(),
    authenticated = auth.IsAdminRequest(ctx)
}));

app.MapPost("/api/auth/setup", (HttpContext ctx, PasswordPayload body, AdminAuth auth) =>
{
    try
    {
        auth.SetupAdminPassword(body.Password);
        SetSessionCookie(ctx, auth.IssueSessionCookie());
        return Results.Ok(new { ok = true });
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/auth/login", (HttpContext ctx, PasswordPayload body, AdminAuth auth) =>
{
    if (!auth.IsInitialized()) return Results.BadRequest(new { error = "尚未初始化管理员密码" });
    if (!auth.VerifyPassword(body.Password)) return Results.Unauthorized();
    SetSessionCookie(ctx, auth.IssueSessionCookie());
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/logout", (HttpContext ctx) =>
{
    ctx.Response.Cookies.Delete(AdminAuth.CookieName);
    return Results.Ok(new { ok = true });
});

// --- Protected admin API ---
var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (ctx, next) =>
{
    var auth = ctx.HttpContext.RequestServices.GetRequiredService<AdminAuth>();
    if (!auth.IsAdminRequest(ctx.HttpContext)) return Results.Unauthorized();
    return await next(ctx);
});

admin.MapGet("/settings", (HubDatabase db) => Results.Ok(db.GetSettingsView()));

admin.MapPut("/settings", (AiSettingsUpdate update, HubDatabase db) =>
{
    try
    {
        db.SaveSettings(update);
        return Results.Ok(db.GetSettingsView());
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

admin.MapPost("/probe/chat", async (HubDatabase db, IChatProvider chat, CancellationToken ct) =>
    Results.Ok(await chat.ProbeAsync(db.GetSettings(), ct)));

admin.MapPost("/probe/asr", async (HubDatabase db, IAsrProvider asr, CancellationToken ct) =>
    Results.Ok(await asr.ProbeAsync(db.GetSettings(), ct)));

admin.MapPost("/probe/tts", async (HubDatabase db, ITtsProvider tts, CancellationToken ct) =>
    Results.Ok(await tts.ProbeAsync(db.GetSettings(), ct)));

admin.MapPost("/models", async (ModelsFetchPayload? payload, HubDatabase db, IChatProvider chat, CancellationToken ct) =>
{
    var s = db.GetSettings();
    if (payload != null)
    {
        s = s with
        {
            ChatEndpoint = string.IsNullOrWhiteSpace(payload.ChatEndpoint) ? s.ChatEndpoint : payload.ChatEndpoint.Trim(),
            ChatApiKey = string.IsNullOrWhiteSpace(payload.ChatApiKey) ? s.ChatApiKey : payload.ChatApiKey.Trim()
        };
    }
    return Results.Ok(await chat.ListModelsAsync(s, ct));
});

admin.MapGet("/sessions", (int? limit, HubDatabase db) => Results.Ok(db.ListSessions(limit ?? 40)));

admin.MapGet("/sessions/{sessionId}/turns", (string sessionId, HubDatabase db) =>
    Results.Ok(db.GetSessionTurns(sessionId)));

admin.MapDelete("/sessions/{sessionId}", (string sessionId, HubDatabase db) =>
    Results.Ok(new { deleted = db.ClearTurns(sessionId) }));

admin.MapGet("/roles", (HubDatabase db) => Results.Ok(db.ListRoles()));

admin.MapPost("/roles", (RoleUpsertRequest req, HubDatabase db) =>
{
    try { return Results.Ok(db.UpsertRole(req)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

admin.MapDelete("/roles/{id}", (string id, HubDatabase db) =>
{
    try { return db.DeleteRole(id) ? Results.Ok(new { ok = true }) : Results.NotFound(); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

admin.MapGet("/devices", (HubDatabase db) => Results.Ok(db.ListDevices()));

admin.MapPost("/devices", (DeviceCreateRequest req, HubDatabase db) =>
{
    if (string.IsNullOrWhiteSpace(req.Name)) return Results.BadRequest(new { error = "设备名称不能为空" });
    var devId = string.IsNullOrWhiteSpace(req.DeviceId) ? $"s3-{Guid.NewGuid():N}"[..11] : req.DeviceId.Trim();
    var (plain, hash, prefix) = AdminAuth.GenerateDeviceToken();
    var rec = db.CreateDevice(req.Name, devId, req.RoleId ?? "default", hash, prefix);
    return Results.Ok(new DeviceCreateResponse(rec, plain));
});

admin.MapPost("/devices/{id}/revoke", (string id, HubDatabase db) =>
    db.RevokeDevice(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

admin.MapDelete("/devices/{id}", (string id, HubDatabase db) =>
    db.DeleteDevice(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

admin.MapGet("/turns", (int? limit, HubDatabase db) => Results.Ok(db.ListRecentTurns(limit ?? 50)));

admin.MapDelete("/turns", (string? sessionId, HubDatabase db) =>
    Results.Ok(new { deleted = db.ClearTurns(sessionId) }));

// --- Device HTTP streaming API (for ESP32 S3Voice & DeskHub hub mode) ---
app.MapPost("/api/device/probe", (HttpContext ctx, HubDatabase db) =>
{
    var token = ExtractBearerToken(ctx);
    if (string.IsNullOrEmpty(token)) return Results.Unauthorized();
    var dev = db.FindActiveDeviceByTokenHash(AdminAuth.HashDeviceToken(token));
    if (dev == null) return Results.Unauthorized();
    db.TouchDevice(dev.Id);
    var s = db.GetSettings();
    var role = db.GetEffectiveRole(dev.RoleId);
    return Results.Ok(new
    {
        ok = true,
        deviceId = dev.DeviceId,
        deviceName = dev.Name,
        roleName = role.Name,
        chatModel = s.ChatModel,
        chatApiMode = s.ChatApiMode,
        asrProvider = s.AsrProvider,
        ttsProvider = s.TtsProvider,
        ttsVoice = string.IsNullOrWhiteSpace(role.Voice) ? s.EffectiveTtsVoice() : role.Voice
    });
});

app.MapPost("/api/device/voice-turn", async (HttpContext ctx, HubDatabase db, VoiceOrchestrator orchestrator) =>
{
    var token = ExtractBearerToken(ctx);
    if (string.IsNullOrEmpty(token)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    var dev = db.FindActiveDeviceByTokenHash(AdminAuth.HashDeviceToken(token));
    if (dev == null) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    db.TouchDevice(dev.Id);

    var deviceId = ctx.Request.Headers["X-Device-Id"].FirstOrDefault() is { Length: > 0 } hdr ? hdr : dev.DeviceId;
    bool newSession = ctx.Request.Query["newSession"].FirstOrDefault() == "1";
    string sessionId = newSession ? db.RotateActiveSession(deviceId) : db.GetOrCreateActiveSession(deviceId);
    bool ttsEnabled = ctx.Request.Query["tts"].FirstOrDefault() != "0";
    bool useAdpcm = string.Equals(ctx.Request.Query["codec"].FirstOrDefault(), "adpcm", StringComparison.OrdinalIgnoreCase);
    string? textQuery = ctx.Request.Query["text"].FirstOrDefault()?.Trim();

    byte[] pcmInput = [];
    int inputRate = 16000;
    if (string.IsNullOrEmpty(textQuery))
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        var raw = ms.ToArray();
        if (raw.Length > 44 && raw[0] == 'R' && raw[1] == 'I' && raw[2] == 'F' && raw[3] == 'F')
        {
            int sr = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(24, 4));
            if (sr is 16000 or 24000) inputRate = sr;
            pcmInput = raw.AsSpan(44).ToArray();
        }
        else
        {
            pcmInput = raw;
        }
    }

    ctx.Response.StatusCode = StatusCodes.Status200OK;
    ctx.Response.ContentType = "application/octet-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    var writeLock = new SemaphoreSlim(1, 1);
    async Task WriteFrameAsync(byte type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = new byte[5];
        header[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1, 4), payload.Length);
        await writeLock.WaitAsync(ct);
        try
        {
            await ctx.Response.Body.WriteAsync(header, ct);
            if (payload.Length > 0) await ctx.Response.Body.WriteAsync(payload, ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
        finally { writeLock.Release(); }
    }

    Task WriteUtf8Async(byte type, string s, CancellationToken ct) =>
        WriteFrameAsync(type, Encoding.UTF8.GetBytes(s), ct);

    var ct = ctx.RequestAborted;
    var callbacks = new TurnCallbacks(
        OnStatus: s => WriteUtf8Async(1, s, ct),
        OnAsr: q => WriteUtf8Async(2, q, ct),
        OnText: (a, _) => WriteUtf8Async(3, a, ct),
        OnAudioFrame: bytes => WriteFrameAsync(4, bytes, ct),
        OnControl: cmd => WriteUtf8Async(5, JsonSerializer.Serialize(new { action = cmd.Action, value = cmd.Value, label = cmd.Label }), ct),
        OnMetrics: _ => Task.CompletedTask);

    try
    {
        if (!string.IsNullOrEmpty(textQuery))
            await orchestrator.RunTextTurnAsync(sessionId, deviceId, dev.RoleId, textQuery, useAdpcm, ttsEnabled, callbacks, ct);
        else
            await orchestrator.RunVoiceTurnAsync(sessionId, deviceId, dev.RoleId, pcmInput, inputRate, useAdpcm, ttsEnabled, callbacks, ct);

        await WriteFrameAsync(7, ReadOnlyMemory<byte>.Empty, ct);
    }
    catch (OperationCanceledException) { }
    catch (Exception ex)
    {
        try { await WriteUtf8Async(6, ex.Message, CancellationToken.None); } catch { }
    }
});

// --- Unified WebSocket voice channel for ESP32 S3Voice & Web Console ---
app.Map("/ws/voice", async (HttpContext ctx, HubDatabase db, AdminAuth auth, VoiceOrchestrator orchestrator) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    string deviceId;
    string? defaultRoleId = null;

    var token = ExtractBearerToken(ctx);
    if (!string.IsNullOrEmpty(token))
    {
        var dev = db.FindActiveDeviceByTokenHash(AdminAuth.HashDeviceToken(token));
        if (dev == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        db.TouchDevice(dev.Id);
        deviceId = ctx.Request.Headers["X-Device-Id"].FirstOrDefault() is { Length: > 0 } hdr ? hdr : dev.DeviceId;
        defaultRoleId = dev.RoleId;
    }
    else if (auth.IsAdminRequest(ctx))
    {
        deviceId = "web-console";
    }
    else
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var sendLock = new SemaphoreSlim(1, 1);

    async Task SendJsonAsync(object payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally { sendLock.Release(); }
    }

    async Task SendBinaryAsync(byte[] payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        await sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(payload, WebSocketMessageType.Binary, true, ct);
        }
        finally { sendLock.Release(); }
    }

    string sessionId = db.GetOrCreateActiveSession(deviceId);
    string codec = "pcm16";
    int sampleRate = 16000;
    string? activeRoleId = defaultRoleId;
    bool ttsEnabled = true;

    using var captureBuf = new MemoryStream();
    const int MaxCaptureBytes = 16000 * 2 * 20; // 20 seconds max at 16kHz mono PCM16

    CancellationTokenSource? turnCts = null;
    Task? activeTurnTask = null;

    async Task AbortActiveTurnAsync(bool notify)
    {
        if (turnCts != null)
        {
            try { await turnCts.CancelAsync(); } catch { }
            if (activeTurnTask != null)
            {
                try { await activeTurnTask; } catch { }
            }
            turnCts.Dispose();
            turnCts = null;
            activeTurnTask = null;
            if (notify)
            {
                await SendJsonAsync(new { type = "aborted" }, ctx.RequestAborted);
                await SendJsonAsync(new { type = "status", state = "idle" }, ctx.RequestAborted);
            }
        }
    }

    TurnCallbacks CreateCallbacks(CancellationToken turnCt) => new(
        OnStatus: s => SendJsonAsync(new { type = "status", state = s }, turnCt),
        OnAsr: t => SendJsonAsync(new { type = "asr", text = t }, turnCt),
        OnText: (t, isFinal) => SendJsonAsync(new { type = "text", text = t, final = isFinal }, turnCt),
        OnAudioFrame: bytes => SendBinaryAsync(bytes, turnCt),
        OnControl: cmd => SendJsonAsync(new { type = "control", action = cmd.Action, value = cmd.Value, label = cmd.Label }, turnCt),
        OnMetrics: m => SendJsonAsync(new { type = "metrics", asrMs = m.AsrMs, firstTokenMs = m.FirstTokenMs, firstAudioMs = m.FirstAudioMs, totalMs = m.TotalMs }, turnCt));

    void StartBackgroundTurn(Func<CancellationToken, Task> runner)
    {
        turnCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var ct = turnCts.Token;
        activeTurnTask = Task.Run(async () =>
        {
            try
            {
                await runner(ct);
                await SendJsonAsync(new { type = "done" }, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await SendJsonAsync(new { type = "error", message = ex.Message }, CancellationToken.None);
                await SendJsonAsync(new { type = "status", state = "idle" }, CancellationToken.None);
            }
        }, CancellationToken.None);
    }

    int CurrentTurnCount() => db.GetSessionTurns(sessionId).Count;

    await SendJsonAsync(new { type = "ready", sessionId, deviceId, codec, sampleRate, turnCount = CurrentTurnCount() }, ctx.RequestAborted);

    var recvBuf = new byte[16 * 1024];
    using var msgBuf = new MemoryStream();

    try
    {
        while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
        {
            msgBuf.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(recvBuf, ctx.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) goto done;
                msgBuf.Write(recvBuf, 0, result.Count);
                if (msgBuf.Length > 256 * 1024) break;
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                var raw = msgBuf.ToArray();
                var pcm = codec == "adpcm" ? ImaAdpcm.DecodeBlock(raw) : raw;
                if (captureBuf.Length + pcm.Length <= MaxCaptureBytes)
                    captureBuf.Write(pcm, 0, pcm.Length);
                continue;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var json = JsonNode.Parse(Encoding.UTF8.GetString(msgBuf.ToArray()))?.AsObject();
                var type = json?["type"]?.GetValue<string>() ?? "";
                switch (type)
                {
                    case "hello":
                        var reqCodec = json?["codec"]?.GetValue<string>();
                        if (reqCodec is "pcm16" or "adpcm") codec = reqCodec;
                        if (json?["sampleRate"]?.GetValue<int>() is int sr && sr is 16000 or 24000) sampleRate = sr;
                        if (json?["roleId"]?.GetValue<string>() is { Length: > 0 } rid) activeRoleId = rid;
                        if (json?["sessionId"]?.GetValue<string>() is { Length: > 0 and <= 40 } sid)
                        {
                            sessionId = sid;
                            db.SetActiveSession(deviceId, sessionId);
                        }
                        await SendJsonAsync(new { type = "ready", sessionId, deviceId, codec, sampleRate, turnCount = CurrentTurnCount() }, ctx.RequestAborted);
                        break;

                    case "new_session":
                        await AbortActiveTurnAsync(notify: false);
                        captureBuf.SetLength(0);
                        sessionId = db.RotateActiveSession(deviceId);
                        await SendJsonAsync(new { type = "ready", sessionId, deviceId, codec, sampleRate, turnCount = 0 }, ctx.RequestAborted);
                        break;

                    case "start":
                        await AbortActiveTurnAsync(notify: false);
                        captureBuf.SetLength(0);
                        if (json?["tts"] is JsonValue tv && tv.TryGetValue<bool>(out var b)) ttsEnabled = b;
                        if (json?["roleId"]?.GetValue<string>() is { Length: > 0 } srid) activeRoleId = srid;
                        await SendJsonAsync(new { type = "status", state = "listening" }, ctx.RequestAborted);
                        break;

                    case "stop":
                        var clip = captureBuf.ToArray();
                        captureBuf.SetLength(0);
                        await AbortActiveTurnAsync(notify: false);
                        var useAdpcm = codec == "adpcm";
                        var doTts = ttsEnabled;
                        var srCopy = sampleRate;
                        var roleCopy = activeRoleId;
                        var sidCopy = sessionId;
                        StartBackgroundTurn(ct => orchestrator.RunVoiceTurnAsync(
                            sidCopy, deviceId, roleCopy, clip, srCopy, useAdpcm, doTts, CreateCallbacks(ct), ct));
                        break;

                    case "text_turn":
                        var text = (json?["text"]?.GetValue<string>() ?? "").Trim();
                        if (text.Length == 0) break;
                        await AbortActiveTurnAsync(notify: false);
                        var textTts = json?["tts"] is JsonValue ttv && ttv.TryGetValue<bool>(out var tb) ? tb : ttsEnabled;
                        var textRole = json?["roleId"]?.GetValue<string>() is { Length: > 0 } trid ? trid : activeRoleId;
                        var textAdpcm = codec == "adpcm";
                        var textSid = sessionId;
                        StartBackgroundTurn(ct => orchestrator.RunTextTurnAsync(
                            textSid, deviceId, textRole, text, textAdpcm, textTts, CreateCallbacks(ct), ct));
                        break;

                    case "abort":
                        captureBuf.SetLength(0);
                        await AbortActiveTurnAsync(notify: true);
                        break;
                }
            }
        }
    }
    catch (WebSocketException) { }
    catch (OperationCanceledException) { }
    done:
    await AbortActiveTurnAsync(notify: false);
    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
    {
        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
    }
});

// --- Remote desktop WAN signaling & fallback relay ---
app.MapRemoteDesktopRelay(admin, ExtractBearerToken);

app.Run();

static void SetSessionCookie(HttpContext ctx, string token)
{
    ctx.Response.Cookies.Append(AdminAuth.CookieName, token, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        Expires = DateTimeOffset.UtcNow.AddDays(7)
    });
}

static string? ExtractBearerToken(HttpContext ctx)
{
    var authz = ctx.Request.Headers.Authorization.FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(authz) && authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        return authz[7..].Trim();
    if (ctx.Request.Query.TryGetValue("token", out var q) && !string.IsNullOrWhiteSpace(q))
        return q.ToString().Trim();
    return null;
}

internal sealed record PasswordPayload(string Password);
internal sealed record ModelsFetchPayload(string? ChatEndpoint, string? ChatApiKey);

public partial class Program;
