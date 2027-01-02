using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using pc_receiver;

// Only the real receiver and bridge logic are linked. No Windows keyboard,
// microphone, audio device, persistent settings or running GUI are involved.
using var server = new AudioReceiverServer();
var probe = new Probe();
using var bridge = new WeTypeBridgeSession(probe, probe);
var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
server.ClientStateChanged += connected => { if (!connected) ended.TrySetResult(); };
server.AudioFrameReceived += bridge.AddAudio;
server.ControlMessageReceived += async json => {
    using var doc = JsonDocument.Parse(json);
    switch (doc.RootElement.GetProperty("type").GetString()) {
        case "asr-start": await bridge.StartAsync(); break;
        case "asr-stop": await bridge.StopAsync(); break;
        default: throw new Exception("Unexpected control frame");
    }
};
await server.StartAsync(0);
foreach (bool drop in new[] {false,true,false}) {
    ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    probe.Events.Clear();
    using var process = Process.Start(new ProcessStartInfo(args[0], $"{server.BoundPort} {(drop?1:0)}")
        {UseShellExecute = false})!;
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    if (process.ExitCode != 0) throw new Exception("Firmware simulation failed");
    await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
    string expected = drop ? "down s300 1280 s350 drain up" :
        "down s300 1280 1280 320 s350 drain up down s300 1280 s350 drain up";
    string actual = string.Join(" ", probe.Events);
    if (actual != expected || bridge.IsActive || !probe.ValidSamples || AppLogger.Failed)
        throw new Exception($"Unexpected bridge sequence {actual}");
    Console.WriteLine($"PASS {(drop?"disconnect":"normal")} {actual}");
}
server.Stop();

sealed class Probe : IWeTypeAudioOutput, IWeTypeHotkeyController {
    public List<string> Events = new();
    int sample;
    public bool ValidSamples = true;
    public TimeSpan BufferedDuration => TimeSpan.Zero;
    public void ClearBuffer() { sample = -800; }
    public void AddSamples(byte[] bytes) {
        Events.Add(bytes.Length.ToString());
        for (var i=0; i<bytes.Length; i+=2)
            ValidSamples &= BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)) == sample++;
    }
    public void AddSilence(TimeSpan duration) => Events.Add($"s{duration.TotalMilliseconds}");
    public Task DrainAsync(TimeSpan timeout, CancellationToken token=default) {
        Events.Add("drain"); return Task.CompletedTask;
    }
    public void Press() => Events.Add("down");
    public void Release() => Events.Add("up");
}
namespace pc_receiver {
    public static class AppLogger {
        public static bool Failed;
        public static void Info(string msg) {}
        public static void Error(string msg, Exception error) {
            Failed = true;
            Console.Error.WriteLine(msg + error);
        }
    }
}
