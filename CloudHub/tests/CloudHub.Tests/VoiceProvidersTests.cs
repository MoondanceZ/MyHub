using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CloudHub.Models;
using CloudHub.Providers;
using Xunit;

namespace CloudHub.Tests;

public sealed class VoiceProvidersTests
{
    [Fact]
    public void NormalizeBaseUri_StripsCommonTrailingRouteSuffixes()
    {
        Assert.Equal("http://127.0.0.1:8317/v1/", AiSettings.NormalizeBaseUri("http://127.0.0.1:8317", "test").AbsoluteUri);
        Assert.Equal("http://127.0.0.1:8317/v1/", AiSettings.NormalizeBaseUri("http://127.0.0.1:8317/v1/chat/completions", "test").AbsoluteUri);
        Assert.Equal("https://api.openai.com/v1/", AiSettings.NormalizeBaseUri("https://api.openai.com/v1/responses", "test").AbsoluteUri);
        Assert.Equal("https://api.openai.com/v1/", AiSettings.NormalizeBaseUri("https://api.openai.com/v1/audio/transcriptions", "test").AbsoluteUri);
        Assert.Equal("https://api.openai.com/v1/", AiSettings.NormalizeBaseUri("https://api.openai.com/v1/audio/speech", "test").AbsoluteUri);
    }

    [Fact]
    public async Task ChatProvider_IgnoresEmptyChoicesUsageChunk()
    {
        var sse = string.Join("\n",
            """data: {"choices":[{"delta":{"content":"你好"}}]}""",
            """data: {"choices":[{"delta":{"content":"世界"}}]}""",
            """data: {"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":4}}""",
            "data: [DONE]");

        var provider = new OpenAiCompatibleChatProvider(new HttpClient(new StubHandler(_ => Ok(sse, "text/event-stream"))));
        var settings = new AiSettings { ChatEndpoint = "https://api.xiaomimimo.com/v1", ChatApiKey = "test-key", ChatModel = "mimo-v2.6-flash" };
        var msgs = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" });

        var updates = new List<string>();
        var res = await provider.StreamChatAsync(settings, msgs, null, t => updates.Add(t), CancellationToken.None);

        Assert.Equal("你好世界", res.Text);
        Assert.Equal(["你好", "你好世界"], updates);
    }

    [Fact]
    public async Task ChatProvider_ResponsesApi_ParsesTextAndToolCalls()
    {
        string? seenPath = null;
        var sse = string.Join("\n",
            """data: {"type":"response.output_text.delta","delta":"好的，"}""",
            """data: {"type":"response.output_text.delta","delta":"正在查询。"}""",
            """data: {"type":"response.output_item.done","item":{"type":"function_call","call_id":"fc_1","name":"get_current_time","arguments":"{}"}}""");

        var provider = new OpenAiCompatibleChatProvider(new HttpClient(new StubHandler(req =>
        {
            seenPath = req.RequestUri?.AbsolutePath;
            return Ok(sse, "text/event-stream");
        })));
        var settings = new AiSettings
        {
            ChatEndpoint = "http://127.0.0.1:8317/v1",
            ChatApiKey = "cliproxy-key",
            ChatModel = "gpt-5",
            ChatApiMode = "responses"
        };
        var msgs = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = "sys" },
            new JsonObject { ["role"] = "user", ["content"] = "几点了" });

        var res = await provider.StreamChatAsync(settings, msgs, BuiltinTools.GetToolDefinitions(), _ => { }, CancellationToken.None);

        Assert.Equal("/v1/responses", seenPath);
        Assert.Equal("好的，正在查询。", res.Text);
        Assert.Single(res.ToolCalls);
        Assert.Equal("get_current_time", res.ToolCalls[0].Name);
    }

    [Fact]
    public async Task ChatProvider_ListModels_ReturnsSortedUniqueModelIds()
    {
        var provider = new OpenAiCompatibleChatProvider(new HttpClient(new StubHandler(_ =>
            Ok("""{"data":[{"id":"gpt-5"},{"id":"claude-sonnet-4"},{"id":"gpt-5"}]}""", "application/json"))));
        var settings = new AiSettings { ChatEndpoint = "http://127.0.0.1:8317/v1", ChatApiKey = "k" };

        var res = await provider.ListModelsAsync(settings, CancellationToken.None);
        Assert.True(res.Ok);
        Assert.Equal(["claude-sonnet-4", "gpt-5"], res.Models);
    }

    [Fact]
    public async Task AsrProvider_OpenAiWhisper_SendsMultipartToTranscriptionsRoute()
    {
        string? seenPath = null;
        string? seenContentType = null;
        var provider = new MultiAsrProvider(new HttpClient(new StubHandler(req =>
        {
            seenPath = req.RequestUri?.AbsolutePath;
            seenContentType = req.Content?.Headers.ContentType?.MediaType;
            return Ok("""{"text":"今天北京天气不错"}""", "application/json");
        })));

        var settings = new AiSettings
        {
            AsrProvider = "openai_whisper",
            AsrEndpoint = "https://api.openai.com/v1",
            AsrApiKey = "sk-asr",
            AsrModel = "whisper-1"
        };

        var text = await provider.TranscribeWavAsync(settings, [1, 2, 3, 4], CancellationToken.None);
        Assert.Equal("/v1/audio/transcriptions", seenPath);
        Assert.Equal("multipart/form-data", seenContentType);
        Assert.Equal("今天北京天气不错", text);
    }

    [Fact]
    public async Task TtsProvider_OpenAiSpeech_StreamsRawPcmChunks()
    {
        string? seenPath = null;
        var rawPcm = new byte[1024];
        Array.Fill<byte>(rawPcm, 0x2A);

        var provider = new MultiTtsProvider(new HttpClient(new StubHandler(req =>
        {
            seenPath = req.RequestUri?.AbsolutePath;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(rawPcm) };
        })));

        var settings = new AiSettings
        {
            TtsProvider = "openai_speech",
            TtsEndpoint = "https://api.openai.com/v1",
            TtsApiKey = "sk-tts",
            TtsModel = "tts-1",
            TtsVoice = "coral"
        };

        int total = 0;
        await provider.SynthesizeStreamAsync(settings, "coral", "hello", chunk =>
        {
            Assert.True(chunk.Length % 2 == 0);
            total += chunk.Length;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal("/v1/audio/speech", seenPath);
        Assert.Equal(1024, total);
    }

    [Fact]
    public async Task TtsProvider_Mimo_IgnoresEmptyChoicesUsageChunk()
    {
        var sampleB64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
        var sse = string.Join("\n",
            $"data: {{\"choices\":[{{\"delta\":{{\"audio\":{{\"data\":\"{sampleB64}\"}}}}}}]}}",
            """data: {"choices":[],"usage":{"total_tokens":20}}""",
            "data: [DONE]");

        var provider = new MultiTtsProvider(new HttpClient(new StubHandler(_ => Ok(sse, "text/event-stream"))));
        var settings = new AiSettings { TtsProvider = "mimo", TtsApiKey = "test-key", TtsVoice = "冰糖" };

        int bytes = 0;
        await provider.SynthesizeStreamAsync(settings, "冰糖", "测试", chunk =>
        {
            bytes += chunk.Length;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(4, bytes);
    }

    private static HttpResponseMessage Ok(string body, string mediaType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
