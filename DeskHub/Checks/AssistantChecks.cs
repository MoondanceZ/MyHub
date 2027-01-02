using DeskHub;
using DeskHub.Assistant;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

internal static class AssistantChecks
{
    static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    sealed class MimoStub : HttpMessageHandler
    {
        internal Uri? Target;
        internal string? Auth;
        internal string? Payload;
        internal int Calls;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string Reply = """{"choices":[{"message":{"content":"我说了什么？"}}]}""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            Target = message.RequestUri;
            Auth = message.Headers.Authorization?.ToString();
            Payload = await message.Content!.ReadAsStringAsync(ct);
            if (Status == HttpStatusCode.RequestTimeout) await Task.Delay(Timeout.Infinite, ct);
            return new(Status) { Content = new StringContent(Reply) };
        }
    }

    public static async Task Run()
    {
        await CheckMicrophone();
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        string origin = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}";
        port.Stop();
        var settings = new AssistantSettings { Endpoint = origin, Key = Guid.NewGuid().ToString("N") };
        var mask = new string('*',20);
        Check(AssistantSettings.MaskKey("  abcd-private-part-1234 ") == "abcd" + mask + "1234" &&
            AssistantSettings.MaskKey("01234567") == "01" + mask + "67" &&
            AssistantSettings.MaskKey("tiny") == mask && AssistantSettings.MaskKey("") == "",
            "Fixed 20-star key display with protected short keys");
        foreach (string invalid in new[] { "http://example.com", "https://user@example.com", "https://example.com/management.html",
            "https://example.com/v1?k=x", "https://example.com/#secret", "ftp://localhost" })
        {
            try { (settings with { Endpoint = invalid }).Normalize(); throw new Exception("Unsafe base"); }
            catch (ArgumentException) { }
        }
        Check(settings.Normalize().Endpoint == origin + "/v1" && (settings with { Endpoint = origin + "/proxy/v1/" })
            .BaseUri().AbsolutePath == "/proxy/v1/", "Validate endpoint and preserve proxy prefix");
        Check(!AssistantSettings.SupportsTextTrial("gpt-realtime-2.1") && AssistantSettings.SupportsTextTrial(settings.Model),
            "Exclude legacy audio models from text dialogue");
        string path = Path.GetTempFileName();
        try
        {
            var seed = """{"Endpoint":"https://api.example.com/v1","Realtime":"old","RealtimeVoice":"old","Speech":"old"}"""u8.ToArray();
            File.WriteAllBytes(path, ProtectedData.Protect(seed, null, DataProtectionScope.CurrentUser));
            Check(AssistantSettings.Load(path) == new AssistantSettings { Endpoint = "https://api.example.com/v1" },
                "Old voice settings are ignored on upgrade");
            Check(AssistantSettings.Load(path).Role.Effective == AssistantRole.Neighbor, "Use companion prompt with existing credentials");
            var roles = new AssistantRole { Selected = 2, Companion = "天晴了", Custom = "  RoleTest-39\r\n你是英语陪练。  " };
            settings = settings with { MimoKey = Guid.NewGuid().ToString("N"), Role = roles.Normalize() };
            Check(settings.Role.Effective == "RoleTest-39\n你是英语陪练。" &&
                (settings.Role with { Selected = 1 }).Effective == AssistantRole.Brief &&
                (settings.Role with { Selected = 0 }).Effective == "天晴了", "Role edits remain independent and retain line breaks");
            foreach (var invalid in new[] { "  ", new string('a', AssistantRole.Limit + 1) })
            {
                try { roles.Edit(invalid).Normalize(); throw new Exception("Invalid custom prompt accepted"); }
                catch (RolePromptException) { Check(true, "Invalid role cannot be saved"); }
            }
            settings.Save(path);
            Check(AssistantSettings.Load(path) == settings.Normalize() && !File.ReadAllText(path).Contains(settings.Key) &&
                !File.ReadAllText(path).Contains(settings.MimoKey) && !File.ReadAllText(path).Contains("RoleTest-39"), "DPAPI settings and role round trip");
            (settings with { MimoVoice = "茉莉" }).Save(path);
            Check(AssistantSettings.Load(path).MimoVoice == "茉莉", "Save MiMo synthesis voice");
            (settings with { MimoKey = " " + settings.Key + " " }).Save(path);
            var shared = AssistantSettings.Load(path);
            Check(shared.Key == settings.Key && shared.MimoKey == settings.Key,
                "Shared key survives encrypted save and reload");
            (settings with { MimoKey = "" }).Save(path);
            Check(AssistantSettings.Load(path) is { MimoKey: "", Key.Length: > 0 }, "Clear ASR credential independently");
            (settings with { Key = "" }).Save(path);
            Check(AssistantSettings.Load(path).Key.Length == 0, "Remove saved key");
        }
        finally { File.Delete(path); }

        using var listener = new HttpListener();
        listener.Prefixes.Add(origin + "/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var probe = new AssistantProbe(settings);
        async Task<HttpListenerContext> Accept(string target, string? key = null)
        {
            var c = await listener.GetContextAsync().WaitAsync(ct);
            if (c.Request.Url!.AbsolutePath != "/v1/" + target || c.Request.Headers["Authorization"] != "Bearer " + (key ?? settings.Key))
                throw new InvalidDataException("Unexpected endpoint or authentication");
            return c;
        }
        var stub = new MimoStub();
        using var mimoHttp = new HttpClient(stub);
        var asr = new AssistantProbe(settings, mimoHttp);
        byte[] raw = [1, 2, 3, 4, 5, 6];
        var missing = new AssistantProbe(settings with { MimoKey = "" }, mimoHttp);
        Check(await missing.QuestionTranscript(raw, ct) == null &&
            !(await missing.Run(Capability.Transcribe, ct)).Passed && stub.Calls == 0, "No ASR calls without MiMo key");
        var sameKey = new AssistantProbe((settings with { MimoKey = settings.Key }).Normalize(), mimoHttp);
        Check(await sameKey.QuestionTranscript(raw, ct) == "我说了什么？" &&
            stub.Auth == "Bearer " + settings.Key && stub.Target?.Host == "api.xiaomimimo.com",
            "Shared key reaches the MiMo speech endpoint");
        try { (settings with { MimoKey = "bad key" }).Normalize(); throw new Exception("Invalid MiMo key accepted"); }
        catch (ArgumentException) { Check(true, "MiMo key format still validated"); }
        Check(await asr.QuestionTranscript(raw, ct) == "我说了什么？", "MiMo question transcript");
        Check(stub.Target?.AbsoluteUri == "https://api.xiaomimimo.com/v1/chat/completions" &&
            stub.Auth == "Bearer " + settings.MimoKey && !stub.Payload!.Contains(settings.Key), "Fixed ASR origin and independent bearer");
        var question = JsonNode.Parse(stub.Payload!)!;
        var parts = question["messages"]![0]!["content"]!.AsArray();
        var data = parts[0]!["input_audio"]!["data"]!.ToString();
        const string prefix = "data:audio/wav;base64,";
        Check(question["model"]!.ToString() == "mimo-v2.5-asr" && question["asr_options"]!["language"]!.ToString() == "auto" &&
            parts.Count == 1 && parts[0]!["type"]!.ToString() == "input_audio" && data.StartsWith(prefix), "MiMo audio-only payload");
        var wav = Convert.FromBase64String(data[prefix.Length..]);
        Check(wav.AsSpan(44).SequenceEqual(raw) && BitConverter.ToInt32(wav, 24) == 24000 &&
            BitConverter.ToInt32(wav, 40) == raw.Length, "Transcribe the actual question audio as 24 kHz WAV");
        stub.Reply = """{"choices":[{"message":{"content":"Seven, two, nine."}}]}""";
        Check((await new AssistantProbe(settings with { Key = "" }, mimoHttp).Run(Capability.Transcribe, ct)).Passed &&
            stub.Payload!.Contains("UklGR"), "MiMo probe works without proxy key");
        stub.Status = HttpStatusCode.Unauthorized;
        Check((await asr.Run(Capability.Transcribe, ct)).Message == "401 密钥无效", "MiMo auth error");
        try { await asr.QuestionTranscript(raw, ct); throw new Exception("Accepted invalid ASR key"); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { }
        stub.Status = HttpStatusCode.RequestTimeout;
        using (var abort = new CancellationTokenSource(100))
        {
            try { await asr.QuestionTranscript(raw, abort.Token); throw new Exception("Ignored cancellation"); }
            catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
        }
        async Task<ProbeResult> Test(Capability id, string endpoint, string response, int code = 200)
        {
            var task = probe.Run(id, ct);
            var c = await Accept(endpoint);
            var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync(ct);
            if (code == 200)
            {
                if (id == Capability.Audio) Check(body.Contains("input_audio") && body.Contains("UklGR"), "Send audio input WAV");
                if (id == Capability.Tool) Check(body.Contains("deskhub_ping"), "No-op tool schema");
                if (id == Capability.Stream) Check(JsonNode.Parse(body)!["stream"]!.GetValue<bool>(), "Stream requested");
            }
            c.Response.StatusCode = code;
            if (code == 302) c.Response.RedirectLocation = origin + "/redirect";
            byte[] bytes = response == "wav" ? Sample() : Encoding.UTF8.GetBytes(response);
            c.Response.Close(bytes, false);
            return await task;
        }
        Check((await Test(Capability.Models, "models", """{"data":[{"id":"b"},{"id":"a"},{"id":"a"}]}""")).Models is ["a","b"], "Discover models");
        const string chat = "chat/completions";
        const string ok = """{"choices":[{"message":{"content":"OK"}}]}""";
        Check((await Test(Capability.Chat, chat, ok)).Passed, "Chat text");
        Check(!(await Test(Capability.Chat, chat, """{"error":"bad"}""")).Passed, "Reject 200 error");
        Check((await Test(Capability.Stream, chat, "data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n")).Passed, "Stream text");
        Check(!(await Test(Capability.Stream, chat, ok)).Passed, "Non-stream fallback fails");
        Check((await Test(Capability.Audio, chat, ok.Replace("OK","729"))).Passed, "Correct audio response");
        Check(!(await Test(Capability.Audio, chat, ok)).Passed, "Dropped audio rejected");
        Check((await Test(Capability.Tool, chat, """{"choices":[{"message":{"tool_calls":[{"function":{"name":"deskhub_ping"}}]}}]}""")).Passed, "Tool call");
        Check(!(await Test(Capability.Tool, chat, ok)).Passed, "Text is not a tool call");
        Check(!(await Test(Capability.Models, "models", "", 302)).Passed, "Redirect blocked");
        Check((await Test(Capability.Models, "models", settings.Key, 401)).Message == "401 密钥无效", "No credential echo");

        stub.Status = HttpStatusCode.OK;
        stub.Reply = """{"choices":[{"message":{"content":"[静音]"}}]}""";
        var dialogue = new AssistantProbe.TextDialogue(asr);
        Check(await dialogue.Ask(raw, _ => throw new Exception("Published silence"), ct) == null,
            "Silent input never goes to the chat model");
        var bridge = new Probe();
        using var receiver = new BridgeServer(IPAddress.Loopback, 0, bridge, bridge, _ => { }) { Volume = 0 };
        using var sender = new TcpClient();
        await sender.ConnectAsync(IPAddress.Loopback, receiver.Port, ct);
        var wire = sender.GetStream();
        await wire.ReadExactlyAsync(new byte[32], ct);
        var source = receiver.PhoneSources.Single();
        using var phone = receiver.OpenPhone(source)!;
        byte[] start = "\u0001\0\0\0\u0014{\"type\":\"asr-start\"}"u8.ToArray();
        byte[] release = "\u0001\0\0\0\u0013{\"type\":\"asr-stop\"}"u8.ToArray();
        byte[] chunk = new byte[1285];
        chunk[0] = 2;
        chunk[3] = 5; // 1280 bytes = 40 ms at 16 kHz
        for (int j = 5; j < chunk.Length; j += 2) chunk[j] = 123;
        var remaining = new Queue<string>(["北京", "东京"]);
        int answered = 0;
        await TrialMicrophone.RunTurns(true, async () =>
        {
            if (answered + remaining.Count != 2) throw new Exception("Mic restarted during reply");
            if (remaining.Count == 0) return null;
            var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = phone.Listen((_, active) => { if (active) pressed.TrySetResult(); }, ct);
            await wire.WriteAsync(start, ct);
            await pressed.Task.WaitAsync(ct);
            for (int i = 0; i < 10; i++) await wire.WriteAsync(chunk, ct);
            Check(!pending.IsCompleted, "Phone waits for release");
            await wire.WriteAsync(release, ct);
            var bytes = await pending;
            Check(bytes is { Length: 19200 } && BitConverter.ToInt16(bytes) == 123 && bridge.Events.IsEmpty,
                "Phone 16 to 24 kHz bypasses muted cable and shortcut");
            return bytes;
        }, async clip =>
        {
            string city = remaining.Dequeue();
            var words = answered == 0 ? "中国的首都是哪里？" : "如果换成日本呢？";
            stub.Reply = """{"choices":[{"message":{"content":"QUESTION"}}]}""".Replace("QUESTION", words);
            string caption = "";
            var asking = dialogue.Ask(clip, text => caption = text, ct);
            var req = await Accept("chat/completions");
            var body = await new StreamReader(req.Request.InputStream).ReadToEndAsync(ct);
            var input = JsonNode.Parse(body)!;
            var messages = input["messages"]!.AsArray();
            Check(messages[0]!["role"]!.ToString() == "system" && messages[0]!["content"]!.ToString() == settings.Role.Effective &&
                messages.Count(m => m!["role"]!.ToString() == "system") == 1, "Use one selected system prompt before each turn");
            Check(!stub.Payload!.Contains("RoleTest-39"), "Do not send the role to ASR");
            Check(caption == words && input["model"]!.ToString() == settings.Model &&
                messages.Last()!["content"]!.ToString() == words && messages.Last()!["role"]!.ToString() == "user" &&
                !body.Contains("input_audio") && !body.Contains(settings.MimoKey), "Send only recognized text to selected model");
            Check(messages.Count == 2 + answered * 2 && (answered == 0 ||
                (messages[1]!["content"]!.ToString() == "中国的首都是哪里？" && messages[2]!["content"]!.ToString() == "北京")),
                "Only completed text pairs in history");
            req.Response.Close(Encoding.UTF8.GetBytes(ok.Replace("OK",city)),false);
            Check(await asking == city, "Selected model produces answer " + city);
            answered++;
        }, ct);
        Check(answered == 2, "Two phone turns share text context");
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shortClip = phone.Listen((status, _) => { if (status.Contains("太短")) again.TrySetResult(); }, ct);
        await wire.WriteAsync(start, ct);
        await wire.WriteAsync(chunk, ct);
        await wire.WriteAsync(release, ct);
        await again.Task.WaitAsync(ct);
        Check(!shortClip.IsCompleted, "Brief phone tap keeps the session open");
        await wire.WriteAsync(start, ct);
        for (int i = 0; i < 10; i++) await wire.WriteAsync(chunk, ct);
        sender.Dispose();
        try { await shortClip.WaitAsync(ct); throw new Exception("Accepted disconnected phone audio"); }
        catch (IOException) { Check(bridge.Events.IsEmpty, "Disconnect discards incomplete phone turn"); }
        using var next = new TcpClient();
        await next.ConnectAsync(IPAddress.Loopback, receiver.Port, ct);
        var nextWire = next.GetStream();
        await nextWire.ReadExactlyAsync(new byte[32], ct);
        Check(receiver.OpenPhone(source) == null, "Reconnect cannot inherit AI audio route");
        await nextWire.WriteAsync(start, ct);
        await nextWire.WriteAsync(release, ct);
        Check(SpinWait.SpinUntil(() => bridge.Events.Contains("up"), 2000), "Normal hotkey restored after phone trial");
        const string sse = """
            data: {"choices":[{"delta":{"audio":{"data":"AQIDBA=="}}}]}

            data: {"choices":[{"delta":{"audio":{"data":"BQYHCA=="}}}]}

            data: [DONE]
            """;
        var longText = new string('语', 52) + "，" + new string('长', 26) + "🙂尾";
        Check(AssistantProbe.SegmentLength(longText) == 53 &&
            AssistantProbe.SegmentLength(new string('长', 79) + "🙂尾") == 81,
            "Long answers split at natural pauses and preserve UTF-16 pairs");
        var fast = new AssistantProbe(settings with { Model = "xiaomi/MiMo-v2.6-flash" }, mimoHttp);
        var checkChat = fast.Run(Capability.Chat, ct);
        var checkRequest = await Accept(chat);
        var checkBody = JsonNode.Parse(await new StreamReader(checkRequest.Request.InputStream).ReadToEndAsync(ct))!;
        checkRequest.Response.Close(Encoding.UTF8.GetBytes(ok), false);
        Check((await checkChat).Passed && checkBody["thinking"]?["type"]?.ToString() == "disabled",
            "MiMo capability check disables thinking");
        var fastLink = new AssistantProbe.TextDialogue(fast);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var heard = new MemoryStream();
        const string opening = "今天气温是23.5度，";
        const string closing = "适合散步。";
        string visible = "";
        stub.Reply = ok;
        int before = stub.Calls;
        var response = fastLink.Respond(raw, _ => { }, (text, _) => visible = text,
            pcm => { heard.Write(pcm); arrived.TrySetResult(); }, ct);
        var delayed = await Accept(chat);
        var posted = JsonNode.Parse(await new StreamReader(delayed.Request.InputStream).ReadToEndAsync(ct))!;
        Check(posted["thinking"]?["type"]?.ToString() == "disabled" && posted["stream"]!.GetValue<bool>(),
            "MiMo dialogue disables thinking and requests streaming");
        stub.Reply = sse;
        delayed.Response.SendChunked = true;
        delayed.Response.ContentType = "text/event-stream";
        var wireText = delayed.Response.OutputStream;
        await wireText.WriteAsync(Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"hidden\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"" + opening + "\"}}]}\n\n"), ct);
        await wireText.FlushAsync(ct);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Check(!response.IsCompleted && visible == opening &&
            JsonNode.Parse(stub.Payload!)!["messages"]![0]!["content"]!.ToString() == opening,
            "First caption and PCM before chat completion, no reasoning or decimal split");
        await wireText.WriteAsync(Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"content\":\"" + closing + "\"}}]}\n\ndata: [DONE]\n\n"), ct);
        delayed.Response.Close();
        var complete = await response;
        Check(complete.Error == null && complete.Answer == opening + closing && visible == complete.Answer &&
            stub.Calls == before + 3 && JsonNode.Parse(stub.Payload!)!["messages"]![0]!["content"]!.ToString() == closing &&
            heard.Length == 16 && heard.ToArray().SequenceEqual(complete.Audio!), "Two ordered TTS segments match replay");
        stub.Reply = ok;
        before = stub.Calls;
        var silent = fastLink.Respond(raw, _ => { }, (text, _) => visible = text, null, ct);
        var quietRequest = await Accept(chat);
        quietRequest.Response.ContentType = "application/json";
        quietRequest.Response.Close(Encoding.UTF8.GetBytes(ok.Replace("OK", opening)), false);
        Check((await silent).Audio == null && stub.Calls == before + 1 && visible == opening,
            "Muted turn accepts JSON fallback with no TTS");
        var broken = fastLink.Respond(raw, _ => { }, (_, _) => { }, _ => { }, ct);
        var brokenRequest = await Accept(chat);
        brokenRequest.Response.Close(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\n"), false);
        try { await broken; throw new Exception("Accepted partial chat"); }
        catch (InvalidDataException) { Check(true, "Discard truncated chat stream"); }

        using (var cancelChat = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var cancelResponse = fastLink.Respond(raw, _ => { }, (_, _) => { },
                _ => throw new Exception("Played cancelled speech"), cancelChat.Token);
            var paused = await Accept(chat);
            stub.Status = HttpStatusCode.RequestTimeout;
            int calls = stub.Calls;
            paused.Response.SendChunked = true;
            paused.Response.ContentType = "text/event-stream";
            await paused.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                "data: {\"choices\":[{\"delta\":{\"content\":\"" + opening + "\"}}]}\n\n"), ct);
            await paused.Response.OutputStream.FlushAsync(ct);
            Check(SpinWait.SpinUntil(() => Volatile.Read(ref stub.Calls) > calls, 3000), "Speech starts with chat still open");
            cancelChat.Cancel();
            try { await cancelResponse.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Accepted cancelled turn"); }
            catch (OperationCanceledException) { Check(!ct.IsCancellationRequested, "Cancel in-flight chat and TTS together"); }
            paused.Response.Abort();
            stub.Status = HttpStatusCode.OK;
        }
        stub.Reply = ok;
        int bytesHeard = 0;
        var longReply = fastLink.Respond(raw, _ => { }, (_, _) => { }, pcm => bytesHeard += pcm.Length, ct);
        var longRequest = await Accept(chat);
        var second = "data: {\"choices\":[{\"delta\":{\"audio\":{\"data\":\"" + new string('A', 64000) + "\"}}}]}\n\n";
        stub.Reply = string.Concat(Enumerable.Repeat(second, 16)) + "data: [DONE]\n\n";
        longRequest.Response.ContentType = "text/event-stream";
        longRequest.Response.Close(Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"content\":\"" + opening + closing + "\"}}]}\n\ndata: [DONE]\n\n"), false);
        var extended = await longReply;
        Check(extended.Error == null && bytesHeard == 32 * 48000 && extended.Audio?.Length == bytesHeard,
            "Two streamed speech requests cross 30 seconds and replay in full");

        stub.Reply = sse;
        using var sound = new MemoryStream();
        var tts = new AssistantProbe(settings with { MimoVoice = "苏打" }, mimoHttp);
        var saved = await tts.Synthesize("东京", part => sound.Write(part), ct);
        var ttsRequest = JsonNode.Parse(stub.Payload!)!;
        var target = ttsRequest["messages"]!.AsArray().Single()!;
        Check(stub.Auth == "Bearer " + settings.MimoKey && stub.Target?.Host == "api.xiaomimimo.com" &&
            ttsRequest["model"]!.ToString() == "mimo-v2.5-tts" && ttsRequest["audio"]!["voice"]!.ToString() == "苏打" &&
            ttsRequest["audio"]!["format"]!.ToString() == "pcm16" && ttsRequest["stream"]!.GetValue<bool>() &&
            !stub.Payload!.Contains("RoleTest-39") && target["role"]!.ToString() == "assistant" && target["content"]!.ToString() == "东京", "TTS sends only answer to MiMo");
        Check(saved is [1,2,3,4,5,6,7,8] && sound.ToArray().SequenceEqual(saved), "Streaming audio matches panel and replay PCM");
        Check((await tts.Run(Capability.Speak, ct)).Passed, "MiMo synthesis probe");
        Check((await tts.PreviewVoice(ct)).Length == 8 && !stub.Payload!.Contains("input_audio"), "Preview without mic");
        foreach (var invalid in new[] { "", "data: [DONE]", sse.Replace("data: [DONE]", ""), sse.Replace("AQIDBA==", "AQ==") })
        {
            stub.Reply = invalid;
            try { await tts.PreviewVoice(ct); throw new Exception("Invalid TTS accepted"); }
            catch (InvalidDataException) { Check(true, "Reject incomplete, silent or unaligned PCM"); }
        }
        stub.Status = HttpStatusCode.RequestTimeout;
        using (var cancel = new CancellationTokenSource(100))
        {
            try { await tts.PreviewVoice(cancel.Token); throw new Exception("Ignored preview cancellation"); }
            catch (OperationCanceledException) { Check(cancel.IsCancellationRequested, "Cancel waiting voice preview"); }
        }
        using var stop = new CancellationTokenSource();
        var pending = probe.Run(Capability.Models, stop.Token);
        var request = await Accept("models");
        stop.Cancel();
        try { await pending.WaitAsync(ct); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { Check(!ct.IsCancellationRequested, "Cancel hung request"); }
        request.Response.Abort();

        // CloudHub site probe + streaming binary turn (16 kHz -> 24 kHz upsample)
        var hubSettings = new AssistantSettings { Mode = "hub", HubEndpoint = origin, HubToken = "ch_local_test_token" };
        var hubProbe = new AssistantProbe(hubSettings);
        var hubCheckTask = hubProbe.Run(Capability.Hub, ct);
        var hubProbeCtx = await listener.GetContextAsync().WaitAsync(ct);
        Check(hubProbeCtx.Request.Url!.AbsolutePath == "/api/device/probe" &&
            hubProbeCtx.Request.Headers["Authorization"] == "Bearer ch_local_test_token", "CloudHub probe path and bearer");
        hubProbeCtx.Response.Close(Encoding.UTF8.GetBytes("""{"ok":true,"deviceName":"测试设备","roleName":"助手","chatModel":"gpt-test"}"""), false);
        var hubProbeRes = await hubCheckTask;
        Check(hubProbeRes.Passed && hubProbeRes.Message.Contains("测试设备"), "CloudHub probe reports device and model");

        var hubDlg = new AssistantProbe.TextDialogue(hubProbe);
        string hubAsr = "", hubCap = "";
        using var hubPcm = new MemoryStream();
        var hubTurnTask = hubDlg.Respond(raw, q => hubAsr = q, (a, _) => hubCap = a, chunk => hubPcm.Write(chunk), ct);
        var hubTurnCtx = await listener.GetContextAsync().WaitAsync(ct);
        Check(hubTurnCtx.Request.Url!.AbsolutePath == "/api/device/voice-turn" &&
            hubTurnCtx.Request.Url.Query.Contains("tts=1") &&
            hubTurnCtx.Request.Headers["Authorization"] == "Bearer ch_local_test_token", "CloudHub voice-turn endpoint and query");
        using var hubResp = new MemoryStream();
        void WriteHubFrame(byte type, byte[] data)
        {
            hubResp.WriteByte(type);
            Span<byte> len = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            hubResp.Write(len);
            hubResp.Write(data);
        }
        WriteHubFrame(2, Encoding.UTF8.GetBytes("今天天气如何"));
        WriteHubFrame(3, Encoding.UTF8.GetBytes("今天晴天。"));
        WriteHubFrame(4, new byte[160]); // 80 samples at 16 kHz -> 120 samples (240 bytes) at 24 kHz
        WriteHubFrame(7, []);
        hubTurnCtx.Response.Close(hubResp.ToArray(), false);
        var hubTurn = await hubTurnTask;
        Check(hubTurn.Error == null && hubAsr == "今天天气如何" && hubCap == "今天晴天。" &&
            hubTurn.Audio?.Length == 240 && hubPcm.Length == 240, "CloudHub binary stream decodes ASR, answer and 24 kHz audio");

        // Custom OpenAI Responses API + OpenAI Whisper + OpenAI Speech
        var custom3 = new AssistantSettings
        {
            Mode = "custom", ChatApiMode = "responses", Endpoint = origin, Key = "k-chat", Model = "gpt-5",
            AsrProvider = "openai_whisper", AsrEndpoint = origin, AsrKey = "k-asr", AsrModel = "whisper-1",
            TtsProvider = "openai_speech", TtsEndpoint = origin, TtsKey = "k-tts", TtsModel = "tts-1", MimoVoice = "coral"
        };
        var p3 = new AssistantProbe(custom3);
        var respChatTask = p3.Run(Capability.Chat, ct);
        var respChatCtx = await Accept("responses", "k-chat");
        respChatCtx.Response.Close(Encoding.UTF8.GetBytes("""{"output_text":"OK"}"""), false);
        Check((await respChatTask).Passed, "OpenAI Responses API chat check");

        var whisperTask = p3.QuestionTranscript(raw, ct);
        var whisperCtx = await Accept("audio/transcriptions", "k-asr");
        var whisperBody = await new StreamReader(whisperCtx.Request.InputStream).ReadToEndAsync(ct);
        whisperCtx.Response.Close(Encoding.UTF8.GetBytes("""{"text":"你好世界"}"""), false);
        Check(whisperBody.Contains("whisper-1") && await whisperTask == "你好世界", "OpenAI Whisper multipart ASR");

        var speechTask = p3.Synthesize("测试语音", _ => { }, ct);
        var speechCtx = await Accept("audio/speech", "k-tts");
        var speechJson = JsonNode.Parse(await new StreamReader(speechCtx.Request.InputStream).ReadToEndAsync(ct))!;
        speechCtx.Response.Close([1, 2, 3, 4, 5, 6], false);
        var speechBytes = await speechTask;
        Check(speechJson["response_format"]!.ToString() == "pcm" && speechJson["voice"]!.ToString() == "coral" &&
            speechBytes is [1, 2, 3, 4, 5, 6], "OpenAI Speech raw 24 kHz PCM TTS");
    }

    static async Task CheckMicrophone()
    {
        var silence = new byte[TrialInput.FrameBytes];
        byte[] tone = new byte[silence.Length];
        for (int i = 0; i < tone.Length; i += 2) BitConverter.TryWriteBytes(tone.AsSpan(i), (short)(3000 * Math.Sin(.03 * i)));
        var input = new TrialInput(true);
        for (int i = 0; i < 4500; i++)
        {
            if (input.Push(i == 38 ? tone : silence) && i < 4499) throw new Exception("Early idle timeout");
        }
        Check(!input.Speaking && input.Idle && input.Finish() == null, "90 s silence and one transient do not send a turn");
        input = new(true);
        for (int i = 0; i < 27; i++) input.Push(silence);
        for (int i = 0; i < 9; i++) input.Push(tone);
        var levels = new float[64];
        input.CopyLevels(levels);
        Check(input.Speaking && levels[0] == 0 && levels[^1] > .5, "Input meter uses actual PCM levels");
        for (int i = 0; i < 18; i++)
            if (input.Push(silence)) throw new Exception("Cut off mid-sentence");
        input.Push(tone);
        for (int i = 0; i < 22; i++)
            if (input.Push(silence)) throw new Exception("End triggered too soon");
        Check(input.Push(silence) && input.Finish()!.AsSpan(10 * tone.Length, tone.Length).SequenceEqual(tone),
            "Keep onset across pre-roll wrap, tolerate short pause and finish on silence");

        var hum = new byte[tone.Length];
        for (int i = 0; i < tone.Length; i += 2) BitConverter.TryWriteBytes(hum.AsSpan(i), (short)(BitConverter.ToInt16(tone, i) / 6));
        input = new(true);
        for (int i = 0; i < 60; i++) input.Push(hum);
        Check(!input.Speaking, "Adapt to steady background at microphone start");
        for (int i = 0; i < 12; i++) input.Push(tone);
        for (int i = 0; i < 31; i++) input.Push(hum);
        Check(input.Speaking && input.Push(hum), "Recognize speech and end above background noise");

        foreach (string name in new[] { "Capital", "Country" })
        {
            using var file = typeof(AssistantChecks).Assembly.GetManifestResourceStream($"DeskHub.Assistant.{name}.pcm")!;
            byte[] clip = new byte[file.Length + 50 * silence.Length];
            file.ReadExactly(clip.AsSpan(0, (int)file.Length));
            input = new(true);
            bool done = false;
            for (int i = 0; i + silence.Length <= clip.Length; i += silence.Length)
                if (input.Push(clip.AsSpan(i, silence.Length))) { done = true; break; }
            Check(done && input.Finish()!.Length > file.Length * .65, "Detect Chinese example " + name);
        }

        input = new(false);
        for (int i = 0; i < 60; i++)
            if (input.Push(i < 10 ? tone : silence)) throw new Exception("Auto-send in manual mode");
        Check(input.Finish()!.Length == 60 * tone.Length, "Manual recording retains pauses and waits for send");
        try
        {
            for (int i = 0; i < 750; i++) input.Push(tone);
            throw new Exception("No limit");
        }
        catch (TimeoutException) { Check(true, "Bound recording duration"); }
        using var cancel = new CancellationTokenSource();
        try
        {
            await TrialMicrophone.RunTurns(true, () => { cancel.Cancel(); return Task.FromResult<byte[]?>(tone); },
                _ => throw new Exception("Sent cancelled clip"), cancel.Token);
            throw new Exception("Cancellation ignored");
        }
        catch (OperationCanceledException) { Check(true, "Stop before upload"); }
    }

    static byte[] Sample()
    {
        using var file = typeof(AssistantChecks).Assembly.GetManifestResourceStream("DeskHub.Assistant.Digits.wav")!;
        using var tmp = new MemoryStream();
        file.CopyTo(tmp);
        return tmp.ToArray();
    }
}
