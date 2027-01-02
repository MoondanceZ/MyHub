namespace CloudHub.Models;

public sealed record AiSettings
{
    public static readonly string[] MimoVoices = ["冰糖", "茉莉", "苏打", "白桦", "Mia", "Chloe", "Milo", "Dean"];
    public static readonly string[] OpenAiVoices = ["alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer"];

    // 1) Chat LLM (supports Xiaomi MiMo, CLIProxyAPI, OpenAI Chat Completions & Responses API)
    public string ChatEndpoint { get; init; } = "https://api.xiaomimimo.com/v1";
    public string ChatApiKey { get; init; } = "";
    public const string DefaultChatModel = "mimo-v2.6-flash";
    public string ChatModel { get; init; } = DefaultChatModel;
    public string ChatApiMode { get; init; } = "chat_completions"; // chat_completions | responses

    // 2) Independent ASR (mimo | openai_whisper)
    public string AsrProvider { get; init; } = "mimo";
    public string AsrEndpoint { get; init; } = "https://api.xiaomimimo.com/v1";
    public string AsrApiKey { get; init; } = "";
    public string AsrModel { get; init; } = "mimo-v2.5-asr";

    // 3) Independent TTS (mimo | openai_speech)
    public string TtsProvider { get; init; } = "mimo";
    public string TtsEndpoint { get; init; } = "https://api.xiaomimimo.com/v1";
    public string TtsApiKey { get; init; } = "";
    public string TtsModel { get; init; } = "mimo-v2.5-tts";
    public string TtsVoice { get; init; } = "冰糖";

    // Legacy fields kept for seamless migration of already-saved SQLite configs
    public string MimoApiKey { get; init; } = "";
    public string MimoVoice { get; init; } = "冰糖";

    // 4) Context & Tools
    public bool EnableTools { get; init; } = true;
    public int MaxHistoryTurns { get; init; } = 10;
    public string DefaultCity { get; init; } = "北京";
    public double DefaultLat { get; init; } = 39.9042;
    public double DefaultLon { get; init; } = 116.4074;
    public string ActiveRoleId { get; init; } = "default";

    public string EffectiveChatKey() => FirstNonEmpty(ChatApiKey, MimoApiKey);
    public string EffectiveAsrKey() => FirstNonEmpty(AsrApiKey, MimoApiKey, ChatApiKey);
    public string EffectiveTtsKey() => FirstNonEmpty(TtsApiKey, AsrApiKey, MimoApiKey, ChatApiKey);
    public string EffectiveTtsVoice() => FirstNonEmpty(TtsVoice, MimoVoice, "冰糖");

    public Uri ChatBaseUri() => NormalizeBaseUri(ChatEndpoint, "对话接口地址");
    public Uri AsrBaseUri() => NormalizeBaseUri(string.IsNullOrWhiteSpace(AsrEndpoint) ? "https://api.xiaomimimo.com/v1" : AsrEndpoint, "ASR 接口地址");
    public Uri TtsBaseUri() => NormalizeBaseUri(string.IsNullOrWhiteSpace(TtsEndpoint) ? "https://api.xiaomimimo.com/v1" : TtsEndpoint, "TTS 接口地址");

    public bool UseResponsesApi() =>
        string.Equals(ChatApiMode, "responses", StringComparison.OrdinalIgnoreCase);

    public bool IsMimoChat()
    {
        var uri = ChatBaseUri();
        var model = ChatModel.Trim();
        var shortName = model[(model.LastIndexOf('/') + 1)..];
        return uri.Host.Equals("api.xiaomimimo.com", StringComparison.OrdinalIgnoreCase)
            || shortName.StartsWith("mimo-", StringComparison.OrdinalIgnoreCase);
    }

    public static Uri NormalizeBaseUri(string rawUrl, string fieldName)
    {
        var raw = (rawUrl ?? "").Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new ArgumentException($"{fieldName}必须为有效的 HTTP/HTTPS URL");
        var clean = uri.AbsoluteUri.TrimEnd('/');
        foreach (var suffix in new[] { "/chat/completions", "/responses", "/models", "/audio/transcriptions", "/audio/speech" })
        {
            if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^suffix.Length].TrimEnd('/');
                break;
            }
        }
        var normalized = new Uri(clean);
        return new Uri(clean + (normalized.AbsolutePath == "/" ? "/v1/" : "/"));
    }

    public static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    public static string MaskKey(string? value)
    {
        var key = (value ?? "").Trim();
        if (key.Length == 0) return "";
        if (key.Length < 8) return "********";
        int visible = Math.Min(4, key.Length / 4);
        return $"{key[..visible]}************{key[^visible..]}";
    }
}

public sealed record AiSettingsView(
    string ChatEndpoint,
    string ChatApiKeyMasked,
    bool HasChatApiKey,
    string ChatModel,
    string ChatApiMode,
    string AsrProvider,
    string AsrEndpoint,
    string AsrApiKeyMasked,
    bool HasAsrApiKey,
    string AsrModel,
    string TtsProvider,
    string TtsEndpoint,
    string TtsApiKeyMasked,
    bool HasTtsApiKey,
    string TtsModel,
    string TtsVoice,
    bool EnableTools,
    int MaxHistoryTurns,
    string DefaultCity,
    double DefaultLat,
    double DefaultLon,
    string ActiveRoleId,
    string[] MimoVoices,
    string[] OpenAiVoices);

public sealed record AiSettingsUpdate(
    string ChatEndpoint,
    string? ChatApiKey,
    string ChatModel,
    string? ChatApiMode,
    string? AsrProvider,
    string? AsrEndpoint,
    string? AsrApiKey,
    string? AsrModel,
    string? TtsProvider,
    string? TtsEndpoint,
    string? TtsApiKey,
    string? TtsModel,
    string? TtsVoice,
    bool EnableTools,
    int MaxHistoryTurns,
    string DefaultCity,
    double DefaultLat,
    double DefaultLon,
    string ActiveRoleId);

public sealed record SessionSummary(
    string SessionId,
    string DeviceId,
    string Title,
    int TurnCount,
    string LastActiveAt);

public sealed record RolePreset(
    string Id,
    string Name,
    string SystemPrompt,
    string Voice,
    string CreatedAt);

public sealed record RoleUpsertRequest(
    string? Id,
    string Name,
    string SystemPrompt,
    string Voice);

public sealed record DeviceRecord(
    string Id,
    string Name,
    string DeviceId,
    string TokenPrefix,
    string RoleId,
    string CreatedAt,
    string? LastSeenAt,
    bool Revoked);

public sealed record DeviceCreateRequest(
    string Name,
    string DeviceId,
    string? RoleId);

public sealed record DeviceCreateResponse(
    DeviceRecord Device,
    string PlaintextToken);

public sealed record TurnRecord(
    long Id,
    string SessionId,
    string DeviceId,
    string RoleName,
    string UserText,
    string AssistantText,
    string ToolsUsed,
    int AsrMs,
    int FirstTokenMs,
    int FirstAudioMs,
    int TotalMs,
    string CreatedAt);

public sealed record TurnMetrics(int AsrMs, int FirstTokenMs, int FirstAudioMs, int TotalMs);

public sealed record DeviceControlCommand(string Action, string Value, string Label);
