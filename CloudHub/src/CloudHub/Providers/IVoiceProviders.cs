using System.Text.Json.Nodes;
using CloudHub.Models;

namespace CloudHub.Providers;

public sealed record ChatToolCall(string Id, string Name, string ArgumentsJson);

public sealed record ChatStreamResult(
    string Text,
    List<ChatToolCall> ToolCalls,
    int FirstTokenMs);

public sealed record ProbeStatus(bool Ok, string Message, int ElapsedMs);

public sealed record ModelListResult(bool Ok, string[] Models, string Message, int ElapsedMs);

public interface IAsrProvider
{
    Task<string?> TranscribeWavAsync(AiSettings settings, byte[] wavBytes, CancellationToken ct);
    Task<ProbeStatus> ProbeAsync(AiSettings settings, CancellationToken ct);
}

public interface IChatProvider
{
    Task<ChatStreamResult> StreamChatAsync(
        AiSettings settings,
        JsonArray messages,
        JsonArray? tools,
        Action<string> onFullTextUpdate,
        CancellationToken ct);

    Task<ModelListResult> ListModelsAsync(AiSettings settings, CancellationToken ct);
    Task<ProbeStatus> ProbeAsync(AiSettings settings, CancellationToken ct);
}

public interface ITtsProvider
{
    Task SynthesizeStreamAsync(
        AiSettings settings,
        string voice,
        string text,
        Func<byte[], Task> onPcm24kChunk,
        CancellationToken ct);

    Task<ProbeStatus> ProbeAsync(AiSettings settings, CancellationToken ct);
}
