using System.Buffers.Binary;
using System.Text.Json.Nodes;
using CloudHub.Models;
using CloudHub.Providers;
using CloudHub.Services;
using CloudHub.Storage;
using Xunit;

namespace CloudHub.Tests;

public sealed class OrchestratorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vh-orch-{Guid.NewGuid():N}");
    private readonly HubDatabase _db;

    public OrchestratorTests()
    {
        _db = new HubDatabase(Path.Combine(_dir, "cloudhub.db"));
    }

    [Fact]
    public async Task RejectsSilentAudioBeforeCallingAsr()
    {
        int asrCalls = 0;
        var orch = new VoiceOrchestrator(
            _db,
            new FakeAsr(_ => { asrCalls++; return "你好"; }),
            new FakeChat((_, _, _) => new ChatStreamResult("嗨", [], 5)),
            new FakeTts((_, _) => Task.CompletedTask),
            new BuiltinTools());

        var silentPcm = new byte[16000 * 2]; // 1s silence
        var statuses = new List<string>();
        bool ok = await orch.RunVoiceTurnAsync(
            "s1", "dev1", "default", silentPcm, 16000, false, true,
            new TurnCallbacks(s => { statuses.Add(s); return Task.CompletedTask; },
                _ => Task.CompletedTask, (_, _) => Task.CompletedTask,
                _ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask),
            CancellationToken.None);

        Assert.False(ok);
        Assert.Equal(0, asrCalls);
        Assert.Contains("idle", statuses);
    }

    [Fact]
    public async Task ExecutesToolCallAndStreamsSegmentedAudio()
    {
        int chatRound = 0;
        var ttsSegments = new List<string>();
        var controls = new List<DeviceControlCommand>();
        var audioFrames = new List<byte[]>();

        var orch = new VoiceOrchestrator(
            _db,
            new FakeAsr(_ => "把音量调到65"),
            new FakeChat((_, _, onUpdate) =>
            {
                chatRound++;
                if (chatRound == 1)
                {
                    return new ChatStreamResult("", [new ChatToolCall("c1", "control_device", """{"action":"set_volume","value":"65","label":"音量"}""")], 10);
                }
                var full = "好的，已经帮你把桌面屏音量调到了65%。如果你觉得声音还是偏大或偏小，随时再告诉我调整。";
                onUpdate("好的，已经帮你把桌面屏音量调到了65%。");
                onUpdate(full);
                return new ChatStreamResult(full, [], 15);
            }),
            new FakeTts(async (text, emit) =>
            {
                ttsSegments.Add(text);
                await emit(new byte[300 * 2]); // 24kHz -> 200 samples 16kHz
            }),
            new BuiltinTools());

        var loudPcm = new byte[16000 * 2];
        for (int i = 0; i < 16000; i++)
            BinaryPrimitives.WriteInt16LittleEndian(loudPcm.AsSpan(i * 2), (short)(Math.Sin(i * 0.1) * 5000));

        TurnMetrics? metrics = null;
        bool ok = await orch.RunVoiceTurnAsync(
            "s2", "dev1", "default", loudPcm, 16000, false, true,
            new TurnCallbacks(
                _ => Task.CompletedTask,
                _ => Task.CompletedTask,
                (_, _) => Task.CompletedTask,
                bytes => { audioFrames.Add(bytes); return Task.CompletedTask; },
                cmd => { controls.Add(cmd); return Task.CompletedTask; },
                m => { metrics = m; return Task.CompletedTask; }),
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(2, chatRound);
        Assert.Single(controls);
        Assert.Equal("set_volume", controls[0].Action);
        Assert.Equal("65", controls[0].Value);
        Assert.True(ttsSegments.Count >= 2);
        Assert.Equal(ttsSegments.Count, audioFrames.Count);
        Assert.NotNull(metrics);

        var turns = _db.ListRecentTurns(5);
        Assert.Single(turns);
        Assert.Equal("control_device", turns[0].ToolsUsed);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class FakeAsr(Func<byte[], string?> fn) : IAsrProvider
    {
        public Task<string?> TranscribeWavAsync(AiSettings s, byte[] wav, CancellationToken ct) => Task.FromResult(fn(wav));
        public Task<ProbeStatus> ProbeAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ProbeStatus(true, "ok", 1));
    }

    private sealed class FakeChat(Func<AiSettings, JsonArray, Action<string>, ChatStreamResult> fn) : IChatProvider
    {
        public Task<ChatStreamResult> StreamChatAsync(AiSettings s, JsonArray m, JsonArray? t, Action<string> onUpdate, CancellationToken ct) =>
            Task.FromResult(fn(s, m, onUpdate));
        public Task<ModelListResult> ListModelsAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ModelListResult(true, [], "ok", 1));
        public Task<ProbeStatus> ProbeAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ProbeStatus(true, "ok", 1));
    }

    private sealed class FakeTts(Func<string, Func<byte[], Task>, Task> fn) : ITtsProvider
    {
        public Task SynthesizeStreamAsync(AiSettings s, string v, string text, Func<byte[], Task> emit, CancellationToken ct) => fn(text, emit);
        public Task<ProbeStatus> ProbeAsync(AiSettings s, CancellationToken ct) => Task.FromResult(new ProbeStatus(true, "ok", 1));
    }
}
