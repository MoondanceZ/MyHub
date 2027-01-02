using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DeskHub;
using DeskHub.Monitoring;
using DeskHub.Sensors;
using DeskHub.Sessions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

if (args.Contains("--mcp-stdio-mock")) { await ScheduleChecks.RunStdioMcpMockAsync(); return; }
if (args.Contains("--assistant")) { await AssistantChecks.Run(); return; }
if (args.Contains("--clipboard"))
{
    ClipboardChecks.Run((ok, name) =>
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    });
    return;
}
if (args.Contains("--schedule"))
{
    await ScheduleChecks.Run((ok, name) =>
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    });
    return;
}
if (args.Contains("--wan"))
{
    DesktopChecks.RunWanChecks((ok, name) =>
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    });
    return;
}
if (args.Contains("--desktop"))
{
    await DesktopChecks.Run((ok, name) =>
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    });
    return;
}

if (args.Contains("--ai-live"))
{
    var sources = DeskHub.Sessions.SessionSources.Local();
    foreach (var read in new Func<DeskHub.Sessions.Session[]>[] { sources.Codex, sources.Antigravity, sources.Orca, sources.WorkBuddy, sources.DeepSeek })
    {
        var watch = Stopwatch.StartNew();
        var rows = read();
        Console.WriteLine($"{rows.FirstOrDefault()?.Source} {watch.ElapsedMilliseconds} ms " +
            string.Join(", ", rows.GroupBy(s => s.State).Select(g => $"{g.Key} {g.Count()}")));
    }
    Console.WriteLine($"Remaining {sources.ReadQuota()}");
    return;
}

void Assert(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
SessionChecks.Run(Assert);
if (args.Contains("--ai")) return;
async Task Wait(Func<bool> test)
{
    for (int i = 0; i < 500 && !test(); i++) await Task.Delay(10);
    if (!test()) throw new TimeoutException();
}
long now = 97_000_000;
var packet = ThermalChannel.Pack(now, ThermalSource.TctlTdie, 60.75);
Assert(ThermalChannel.Decode(packet, now + 1000) == (60.8, ThermalSource.TctlTdie), "Ryzen temperature and sensor");
Assert(ThermalChannel.Decode(packet, now + 5001) == default && ThermalChannel.Decode(packet, now - 1) == default,
    "Reject stale and future temperature samples");
foreach (double value in new[] { 0, double.NaN, -1, 131, double.PositiveInfinity })
    Assert(ThermalChannel.Decode(ThermalChannel.Pack(now, ThermalSource.TctlTdie, value), now) == default,
        $"Reject invalid temperature {value}");
Assert(ThermalChannel.Decode(packet | 0xf000L, now) == default, "Reject unknown sensor");
var zen = new ZenMetrics();
const uint unit = 16u << 8;
Assert(zen.Power(unit, 0, 0) == null && zen.Power(unit, 60u << 16, 1000) == 60, "Package joules to watts");
Assert(zen.Power(unit, 90u << 16, 1500) == 60 && zen.Power(unit, 90u << 16, 2500) == 0, "Measured interval and zero");
Assert(zen.Power(unit, uint.MaxValue - 65535, 20000) == null && zen.Power(unit, 0, 21000) == 1, "Resume and counter rollover");
Assert(zen.Power(unit, 100, 22000) != null && zen.Power(unit, 0, 23000) == null, "Reject implausible reset");
Assert(zen.Power(null, 0, 24000) == null && zen.Power(unit, 0, 25000) == null, "No bridging missing samples");
Assert(zen.Temperature(480u << 21, 0) == 60 && zen.Temperature((872u << 21) | (1u << 19), 1000) == 60, "Ryzen Tctl ranges");
Assert(zen.Temperature(null, 3900) == 60 && zen.Temperature(uint.MaxValue, 4000) == null, "Expire last-known Ryzen temperature");
var snap = new CpuSnapshot(now, 55.125, 62.7);
var wire = snap.Encode();
Assert(CpuSnapshot.Decode(wire, now) == snap && CpuSnapshot.Decode(wire, now + 3001) == default &&
    CpuSnapshot.Decode(wire, now - 1) == default && CpuSnapshot.Decode(wire.AsSpan(0, 20), now) == default, "Snapshot freshness and length");
wire[0] ^= 1;
Assert(CpuSnapshot.Decode(wire, now) == default && CpuSnapshot.Decode(new CpuSnapshot(now, double.NaN, -1).Encode(), now) == new CpuSnapshot(now, null, null),
    "Snapshot header and invalid data");
if (args.Contains("--sensors"))
{
    int valid = 0;
    for (int i = 0; i < 6; i++)
    {
        var snapshot = CpuSnapshot.Read();
        Console.WriteLine(snapshot);
        if (snapshot is { Celsius: > 0, Watts: > 0 }) valid++;
        await Task.Delay(1000);
    }
    Assert(valid >= 4, "Live service data");
    return;
}
var ip = IPAddress.Loopback;
var fake = new Probe();
using var server = new BridgeServer(ip, 0, fake, fake, s => { if (s != null) Console.WriteLine(s); }, 600);
var greeting = "\u0001\0\0\0\u001b{\"type\":\"session-accepted\"}"u8.ToArray();
byte[] Packet(byte kind, byte[] data)
{
    byte[] p = new byte[5 + data.Length]; p[0] = kind;
    BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(1), data.Length);
    data.CopyTo(p, 5); return p;
}
byte[] Cmd(string s) => Packet(1, Encoding.UTF8.GetBytes("{\"type\":\"" + s + "\"}"));
async Task<TcpClient> Open(int port)
{
    var c = new TcpClient();
    await c.ConnectAsync(ip, port);
    byte[] b = new byte[greeting.Length];
    await c.GetStream().ReadExactlyAsync(b);
    if (!b.SequenceEqual(greeting)) throw new Exception("Greeting");
    return c;
}
async Task Sim(string exe, string args, string expected)
{
    fake.Events.Clear();
    using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })!;
    await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    await Wait(() => server.State.Count == 0);
    string result = string.Join(" ", fake.Events);
    Assert(p.ExitCode == 0 && result == expected, Path.GetFileName(exe) + " " + result);
}
string s3 = Path.GetFullPath("../waveshare/build/device.exe");
if (args.Contains("--round-trial"))
{
    using var test = await Open(server.Port);
    var stream = test.GetStream();
    await stream.WriteAsync(Cmd("deskhub-monitor-v3"));
    await stream.WriteAsync(Cmd("deskhub-voice-v1"));
    await stream.WriteAsync(Packet(10, [1, .. new byte[64]]));
    await stream.WriteAsync(Cmd("assistant-start"));
    await stream.WriteAsync(Packet(2, new byte[16000]));
    await stream.WriteAsync(Cmd("assistant-stop"));
    await stream.WriteAsync(Packet(7, [1,0,0,0,0,1,1,.. new PanelSettings().Encode()]));
    await stream.WriteAsync(Packet(1, """{"type":"deskhub-theme-v1","theme":2}"""u8.ToArray()));
    await stream.WriteAsync(Packet(1, """{"type":"deskhub-theme-v1","theme":3}"""u8.ToArray()));
    await stream.WriteAsync(Packet(1, """{"type":"deskhub-profile-v1","mode":"hub","host":"cloudhub.example","switchV1":true,"dual":false}"""u8.ToArray()));
    await Wait(() => server.Panels.SingleOrDefault()?.ProfileHost == "cloudhub.example");
    Assert(server.Panels.Single() is { Theme: 2, Revision: 1 }, "Theme telemetry does not change settings or accept invalid values");
    Assert(server.PhoneSources.Length == 0 && server.Panels.Single() is { SupportsSwitch:true, CanSwitch:false },
        "Device reports its own assistant and cannot be selected as a phone");
    Assert(fake.Events.IsEmpty && server.State.Active == null, "Retired assistant frames cannot trigger dictation or submit audio");
    await stream.WriteAsync(Cmd("asr-start"));
    await stream.WriteAsync(Packet(2, new byte[1280]));
    await stream.WriteAsync(Cmd("asr-stop"));
    await Wait(() => fake.Events.Contains("up"));
    Assert(string.Join(" ",fake.Events) == "down s300 1280 s350 drain up", "Normal device dictation remains available");
    await Wait(() => server.State.Active == null);
    fake.Events.Clear();
    var dir = Directory.CreateTempSubdirectory("DeskMic-");
    try
    {
        var pair = RandomNumberGenerator.GetBytes(16);
        string keyId = ProfileSwitch.Remember(pair, dir.FullName);
        var challenge = RandomNumberGenerator.GetBytes(32);
        var pairingKey = HMACSHA256.HashData(pair, "DeskHub.Switch.v1"u8);
        var micKey = HMACSHA256.HashData(pairingKey, new byte[] { 32 }.Concat(challenge).ToArray());
        string profile = $$"""{"type":"deskhub-profile-v1","mode":"hub","micV1":true,"keyId":"{{keyId}}","nonce":"{{Convert.ToHexString(challenge)}}"}""";
        await stream.WriteAsync(Packet(1, Encoding.UTF8.GetBytes(profile)));
        await Wait(() => server.Panels.Single().SupportsMic);
        async Task<uint> Control(int op)
        {
            using var deadline = new CancellationTokenSource(3000);
            while (true)
            {
                byte[] header = new byte[5];
                await stream.ReadExactlyAsync(header,deadline.Token);
                byte[] payload = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1))];
                await stream.ReadExactlyAsync(payload,deadline.Token);
                if (header[0]!=9) continue;
                Assert(payload.Length==37 && payload[0]==op &&
                    HMACSHA256.HashData(micKey, payload.AsSpan(0,5)).SequenceEqual(payload.Skip(5)), $"Authenticated mic control {op}");
                return BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(1));
            }
        }
        void Observe(int state,long at) => server.ObserveCapture(state,at,dir.FullName);
        byte[] Ack(uint id) => Packet(1,Encoding.UTF8.GetBytes($$"""{"type":"deskhub-mic-start","id":{{id}}}"""));
        Observe(1,0); // already in use when enabled
        Observe(0,10);
        Observe(1,20);
        uint first = await Control(16);
        Assert(first==1,"Ignore capture already active on startup");
        await stream.WriteAsync(Ack(first+1));
        await stream.WriteAsync(Packet(2,new byte[640]));
        await stream.WriteAsync(Ack(first));
        await stream.WriteAsync(Packet(2,new byte[320]));
        await Wait(() => fake.Events.Contains("320"));
        Assert(server.AppRecording && string.Join(" ",fake.Events)=="320","App receives low latency PCM without hotkey feedback or stale ACK");
        Observe(1,230);
        Assert(await Control(17)==2,"Renew while application records");
        Observe(0,240);
        Assert(await Control(18)==3,"Release on close");
        await stream.WriteAsync(Packet(2,new byte[160]));
        await stream.WriteAsync(Cmd("asr-stop"));
        await Wait(() => server.State.Active==null);
        Assert(string.Join(" ",fake.Events)=="320 drain","No synthetic input or extra silence on application stop");
        Observe(1,260);
        var next = await Control(16);
        await stream.WriteAsync(Ack(next));
        await Wait(() => server.AppRecording);
        await stream.WriteAsync(Cmd("asr-stop"));
        await Wait(() => server.State.Active==null);
        await Control(18);
        Observe(1,500);
        Observe(0,600);
        Observe(1,700);
        Assert(await Control(16)==6,"Local stop latches until the app releases the microphone");
        Observe(-1,710);
        await Control(18);
        Observe(0,800);
        await stream.WriteAsync(Cmd("asr-start"));
        await Wait(() => fake.Held);
        Observe(1,900);
        await stream.WriteAsync(Cmd("asr-stop"));
        await Wait(() => server.State.Active==null);
        Observe(1,1000);
        Observe(0,1100);
        Observe(1,1200);
        Assert(await Control(16)==8,"Device hotkey and application capture do not feed back");
        Observe(0,1201);
        await Control(18);
    }
    finally { dir.Delete(true); }
    return;
}
if (args.Contains("--screen") || args.Contains("--screen-live"))
{
    bool realMetrics = args.Contains("--screen-live");
    Reading sample = new(Cpu: 37.6, Gpu: 72.5, Memory: 63.5, CpuTemp: 58.1, GpuTemp: 64.3,
        CpuWatts: 49.7, UsedGiB: 20.32, TotalGiB: 32, Down: 13107200, Up: 688128);
    if (realMetrics)
    {
        using var probe = new SystemProbe();
        probe.Read();
        await Task.Delay(1100);
        sample = probe.Read();
        Console.WriteLine($"Live CPU {sample.Cpu:0.0}% / GPU {sample.Gpu:0.0}% / RAM {sample.Memory:0.0}% / {sample.CpuTemp} C / {sample.CpuWatts} W");
    }
    var missing = MonitorFrame.Encode(new(Cpu: double.NaN, Gpu: -1, Memory: 101, Up: double.PositiveInfinity));
    Assert(missing.Length == 34 && missing.Skip(6).All(b => b == 255), "Missing or invalid metrics keep null sentinel");
    using var feed = new SessionMonitor(a => a(), true);
    Session[] active = [
        new("Codex", "one", "点击设备 AI 来源查看会话详情和翻页", Session.Running, 1797577200000, "x"),
        new("Antigravity", "two", "private", Session.Waiting, 1, "y"),
        new("Orca", "three", "private", Session.Running, 1797577200000, "z", "Codex"),
        new("WorkBuddy", "four", "检查设备声音桥接和标题显示", Session.Running, 1, "w"),
        new("DeepSeek Harness", "five", "private", Session.Ended, 1, "h")
    ];
    string[] health = Enumerable.Repeat("已连接", 5).ToArray();
    feed.Changed += () => server.Publish(feed.Screen);
    var quota = new Quota(9, 100, 98, 0);
    if (realMetrics)
    {
        var sources = SessionSources.Local();
        try { sources.Codex(); } catch (FileNotFoundException) { }
        quota = sources.ReadQuota();
        Console.WriteLine($"Live remaining {quota}");
    }
    feed.Update(active, health, [], quota);
    Assert(feed.Screen.Details.Length == 46 && feed.Screen.Details[5] == 1 &&
        feed.Screen.Details[8] == 0 && feed.Screen.Details[9] == 8 && feed.Screen.Details[24] == 18,
        "Bounded numeric directory, activity and Orca provider");
    using var legacy = await Open(server.Port);
    using var aiOnly = await Open(server.Port);
    var aiStream = aiOnly.GetStream();
    await aiStream.WriteAsync(Cmd("deskhub-ai-v2"));
    var aiFrame = new byte[27];
    await aiStream.ReadExactlyAsync(aiFrame).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    using var device = Process.Start(new ProcessStartInfo(s3, $"{server.Port} {(realMetrics ? 3 : 2)}")
        { WorkingDirectory = Path.GetFullPath("../waveshare"), UseShellExecute = false, CreateNoWindow = true })!;
    await Wait(() => server.MonitorCount == 1);
    // The firmware simulator runs rendering checks before it subscribes. A sample
    // sent before process startup can expire during those checks on a busy PC.
    server.Publish(sample);
    Assert(server.DisplayCount == 2, "AI and monitor subscriptions coexist");
    Session[] alerts = [active[0] with { State = Session.Complete }, active[3] with { State = Session.Complete }, active[4]];
    feed.Notify = false;
    feed.Update([active[1], .. alerts], health, alerts, quota);
    using var rejoined = await Open(server.Port);
    var network = rejoined.GetStream();
    await network.WriteAsync(Cmd("deskhub-ai-v1"));
    byte[] bytes = new byte[19];
    await network.ReadExactlyAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(bytes.SequenceEqual(ScreenSummary.Legacy(feed.Screen.Snapshot)) && bytes[6] == 3 && bytes[10] == 0 && bytes[18] == 0, "Legacy v1 framing, no old alerts after reconnect");
    server.Publish(new Reading(Cpu: 0, Up: 0));
    feed.MarkRead();
    server.SetSessionTitles(true);
    foreach (var expected in new[] { 3, 0 })
    {
        await aiStream.ReadExactlyAsync(aiFrame).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert(aiFrame[0] == 3 && aiFrame[6] == expected, "AI-only client skips monitor frames");
    }
    await Wait(() => server.Panels.Length == 1);
    var panel = server.Panels.Single();
    Assert(panel.ClockReady && panel.Settings == new PanelSettings(), "Firmware settings snapshot");
    var completion = new ScreenSummary(feed, [alerts[1]]);
    Assert(completion.NoticeId == 4 && completion.NoticeFrame()[32] == 4, "Notice identifies the completed session, not the selected detail");
    server.Publish(completion);
    await aiStream.ReadExactlyAsync(aiFrame).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(aiFrame.SequenceEqual(completion.Update), "Legacy AI notice stays anonymous");
    var revised = panel.Settings with { Scheduled = true, Start = 1350 };
    Assert(server.WritePanel(panel, revised), "Send overnight schedule");
    await Wait(() => server.Panels.Single().Pending == 0);
    Assert(server.Panels.Single().Settings == revised, "Firmware acknowledged new sleep window");
    Assert(!server.RequestPair(panel.Id, 5), "Network pairing is no longer available");
    Assert(server.RequestPair(panel.Id, 6), "Send independent assistant pairing request to firmware");
    await device.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
    Assert(device.ExitCode == 0 && !legacy.GetStream().DataAvailable, "Firmware renders events, legacy clients receive no AI data");
    // The sending process may exit while the server is still draining the last PCM frame.
    await Wait(() => server.MonitorCount == 0);
    var events = string.Join(" ", fake.Events);
    Assert(events == "down s300 1280 1280 320 s350 drain up down s300 1280 s350 drain up" && !fake.Held,
        "Audio after display subscription: " + events);
    using var oldPanel = await Open(server.Port);
    var oldStream = oldPanel.GetStream();
    await oldStream.WriteAsync(Cmd("deskhub-monitor-v1"));
    await oldStream.ReadExactlyAsync(aiFrame).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(aiFrame.SequenceEqual(feed.Screen.Snapshot), "0.9.0 monitor still gets AI v2");
    using var newPanel = await Open(server.Port);
    var newStream = newPanel.GetStream();
    await newStream.WriteAsync(Cmd("deskhub-monitor-v2"));
    byte[] fullFrame = new byte[31];
    await newStream.ReadExactlyAsync(fullFrame).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Assert(fullFrame.SequenceEqual(ScreenSummary.WithQuota(feed.Screen.Snapshot, quota)), "Remaining limits on reconnect");
    feed.Update(feed.Rows, health, [], new Quota(1, 0, null, 100));
    using var limitTimeout = new CancellationTokenSource(3000);
    await newStream.ReadExactlyAsync(fullFrame.AsMemory(0, 5), limitTimeout.Token);
    if (fullFrame[0] == 4)
    {
        await newStream.ReadExactlyAsync(new byte[29], limitTimeout.Token);
        await newStream.ReadExactlyAsync(fullFrame.AsMemory(0, 5), limitTimeout.Token);
    }
    await newStream.ReadExactlyAsync(fullFrame.AsMemory(5), limitTimeout.Token);
    Assert(fullFrame.AsSpan(27).SequenceEqual(new byte[]{1,0,255,100}) && fullFrame[10]==0 &&
        !aiStream.DataAvailable, "Quota-only refresh without alerts or old AI traffic");
    server.SetSessionTitles(false);
    using var detailClient = await Open(server.Port);
    var detailStream = detailClient.GetStream();
    await detailStream.WriteAsync(Cmd("deskhub-monitor-v3"));
    async Task<byte[]> Next()
    {
        using var timeout = new CancellationTokenSource(3000);
        for (;;)
        {
            byte[] header = new byte[5];
            await detailStream.ReadExactlyAsync(header, timeout.Token);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1))];
            await detailStream.ReadExactlyAsync(body, timeout.Token);
            if (header[0] != 4) return [..header, ..body];
        }
    }
    Assert((await Next())[0] == 3 && (await Next()).SequenceEqual(feed.Screen.Details), "Anonymous detail subscription");
    var titleRequest = Packet(1, "{\"type\":\"deskhub-title-v1\",\"id\":1}"u8.ToArray());
    await detailStream.WriteAsync(titleRequest);
    await Task.Delay(80);
    var updated = feed.Rows.Select(s => s.Key=="one" ? s with {Time=s.Time+60000} : s).ToArray();
    feed.Update(updated, health, [], feed.Quota);
    Assert((await Next()).SequenceEqual(feed.Screen.Details) && !newStream.DataAvailable, "Titles disabled; time-only refresh goes to v3");
    server.SetSessionTitles(true);
    Assert((await Next())[5] == 129, "Title opt-in propagated");
    await detailStream.WriteAsync(titleRequest);
    var bitmap = await Next();
    Assert(bitmap.SequenceEqual(ScreenTitle.Render(1, active[0].Title)) && bitmap.Skip(8).Any(b => b != 0), "Chinese two-line title on demand");
    await newStream.WriteAsync(titleRequest);
    await Task.Delay(80);
    Assert(!newStream.DataAvailable, "Legacy subscription cannot request session titles");
    server.SetSessionTitles(false);
    Assert((await Next()).SequenceEqual(feed.Screen.Details), "Disable titles without reconnecting");
    completion = new ScreenSummary(feed, [alerts[1]]);
    server.Publish(completion);
    Assert((await Next()).Length == 31, "v3 retains the original notice frame");
    using var noticeClient = await Open(server.Port);
    detailStream = noticeClient.GetStream();
    await detailStream.WriteAsync(Cmd("deskhub-monitor-v4"));
    Assert((await Next()).Length == 31 && (await Next())[5] == 1, "v4 starts without old notices or titles");
    server.Publish(completion);
    Assert((await Next()).Length == 31, "Disabled title sync omits the completion ID");
    server.SetSessionTitles(true);
    Assert((await Next())[5] == 129, "v4 title permission enabled");
    server.Publish(completion);
    Assert((await Next()).SequenceEqual(completion.NoticeFrame()), "v4 sends only the matching notice ID");
    var prompt = new ScreenSummary(feed, [active[1]]);
    server.Publish(prompt);
    var oldFrame = await Next();
    Assert(oldFrame.Length == 31 && oldFrame[13] == 1 && oldFrame[14] == 0, "v4 sees waiting without a fake completion");
    using var promptClient = await Open(server.Port);
    detailStream = promptClient.GetStream();
    await detailStream.WriteAsync(Cmd("deskhub-monitor-v5"));
    Assert((await Next()).Length == 31 && (await Next())[5] == 129, "v5 reconnect has no old prompts");
    server.Publish(prompt);
    var promptFrame = await Next();
    Assert(promptFrame[5] == 5 && promptFrame[14] == 1 && promptFrame[32] == 2, "v5 pending input with matching session");
    server.SetSessionTitles(false);
    await Next();
    server.Publish(prompt);
    Assert((await Next()).SequenceEqual(prompt.NoticeFrame(false)) && prompt.NoticeFrame(false)[32] == 0,
        "v5 pending input without title or ID");
    return;
}
await Sim(s3, $"{server.Port} 0", "down s300 1280 1280 320 s350 drain up down s300 1280 s350 drain up");
await Sim(s3, $"{server.Port} 1", "down s300 1280 s350 drain up");
server.Volume = 50;
await Sim(@"D:\Flutter\bin\cache\dart-sdk\bin\dart.exe", $"Checks/phone.dart {server.Port}", "down s300 1280 1280 1280 s350 drain up");
Assert(fake.Sample == -6000, "Dart PCM16 gain");
using var a = await Open(server.Port);
using var b = await Open(server.Port);
var sa = a.GetStream(); var sb = b.GetStream();
fake.Events.Clear();
await sa.WriteAsync(Cmd("asr-start"));
await Wait(() => fake.Held);
await sb.WriteAsync(Cmd("asr-start"));
await sb.WriteAsync(Packet(2, [1, 0]));
await sb.WriteAsync(Cmd("asr-stop"));
await Task.Delay(100);
Assert(fake.Held && !fake.Events.Contains("2"), "speaker exclusion");
await sa.WriteAsync(Cmd("asr-stop"));
await Wait(() => !fake.Held);
await sb.WriteAsync(Cmd("vocotype-start"));
await Wait(() => fake.Held);
await sb.WriteAsync(new byte[] { 2, 0, 0 });
await Wait(() => !fake.Held);
Assert(server.State.Active == null, "partial frame timeout releases shortcut");
await sa.WriteAsync(Cmd("asr-start"));
await Wait(() => fake.Held);
int port = server.Port;
server.Dispose();
Assert(!fake.Held, "stop releases shortcut");
using var reuse = new BridgeServer(ip, port, fake, fake, _ => { });
Assert(WeTypeHotkeyService.NativeInputSize == 40, "x64 SendInput structure");
bool live = args.Contains("--live-audio-only");
if (args.Contains("--cable") || live)
{
    using var e = new MMDeviceEnumerator();
    using var device = e.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
        .First(d => d.FriendlyName.StartsWith("CABLE Output (VB-Audio"));
    var devices = CableOutput.List();
    int livePort = 0;
    if (live)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DeskHub","bridge.json");
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
        var settings = json.RootElement;
        if(settings.GetProperty("BridgeHotkeyEnabled").GetBoolean())
            throw new InvalidOperationException("Disable input method integration before a live tone test");
        livePort = settings.GetProperty("Port").GetInt32();
        devices = [settings.GetProperty("WeTypeOutputDeviceName").GetString()!];
        ip = IPAddress.Parse(NetworkAddressHelper.GetPreferredLocalIp());
    }
    Assert(devices.Length > 0, "VB-CABLE devices");
    foreach (string name in devices)
    {
        using var audio = live ? null : new CableOutput(name);
        using var listener = live ? null : new BridgeServer(ip, 0, audio!, fake, _ => { });
        using var capture = new WasapiCapture(device);
        var fmt = capture.WaveFormat;
        int hits = 0;
        // Measure a synthetic 1 kHz tone at the virtual endpoint only. No recording is stored.
        capture.DataAvailable += (_, ev) =>
        {
            double x = 0, y = 0; int n = ev.BytesRecorded / fmt.BlockAlign;
            for (int j = 0; j < n; j++)
            {
                double s = fmt.BitsPerSample == 32 ? BitConverter.ToSingle(ev.Buffer, j * fmt.BlockAlign) : BitConverter.ToInt16(ev.Buffer, j * fmt.BlockAlign) / 32768d;
                double phase = j * 2000 * Math.PI / fmt.SampleRate;
                x += s * Math.Cos(phase); y += s * Math.Sin(phase);
            }
            if (n > 100 && Math.Sqrt(x * x + y * y) / n > .004) Interlocked.Increment(ref hits);
        };
        capture.StartRecording();
        using var peer = await Open(listener?.Port ?? livePort);
        var stream = peer.GetStream();
        await stream.WriteAsync(Cmd("asr-start"));
        byte[] tone = new byte[1280];
        for (int j = 0; j < 640; j++) BinaryPrimitives.WriteInt16LittleEndian(tone.AsSpan(j * 2), (short)(1800 * Math.Sin(j * Math.PI / 8)));
        for (int i = 0; i < 10; i++) { await stream.WriteAsync(Packet(2, tone)); await Task.Delay(40); }
        await stream.WriteAsync(Cmd("asr-stop"));
        await Wait(() => !fake.Held);
        await Task.Delay(live ? 1000 : 150);
        capture.StopRecording();
        Assert(hits > 0, name + " -> CABLE Output 1kHz, blocks=" + hits);
    }
}
class Probe : IWeTypeAudioOutput, IWeTypeHotkeyController
{
    public readonly System.Collections.Concurrent.ConcurrentQueue<string> Events = new();
    public volatile bool Held;
    public short Sample;
    public void Press() { Events.Enqueue("down"); Held = true; }
    public void Release() { if (Held) Events.Enqueue("up"); Held = false; }
    public void AddSilence(TimeSpan t) => Events.Enqueue("s" + t.TotalMilliseconds);
    public TimeSpan BufferedDuration => TimeSpan.Zero;
    public void ClearBuffer() { }
    public void AddSamples(byte[] bytes) { Events.Enqueue(bytes.Length.ToString()); Sample = BinaryPrimitives.ReadInt16LittleEndian(bytes); }
    public Task DrainAsync(TimeSpan t, CancellationToken c) { Events.Enqueue("drain"); return Task.CompletedTask; }
}
