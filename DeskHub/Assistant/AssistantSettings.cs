using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskHub.Assistant;

internal sealed record AssistantSettings
{
    // Scheme: "hub" (CloudHub cloud site) or "custom" (independent Chat / ASR / TTS APIs)
    public string Mode { get; set; } = "custom";

    // CloudHub site scheme
    public string HubEndpoint { get; set; } = "";
    public string HubToken { get; set; } = "";

    // Custom 1: Chat LLM
    public string ChatApiMode { get; set; } = "chat_completions"; // chat_completions | responses
    public string Endpoint { get; set; } = "";
    public string Key { get; set; } = "";
    public string Model { get; set; } = "gemini-3.5-flash-lite";

    // Custom 2: Independent ASR
    public string AsrProvider { get; set; } = "mimo"; // mimo | openai_whisper
    public string AsrEndpoint { get; set; } = "";
    public string AsrKey { get; set; } = "";
    public string AsrModel { get; set; } = "mimo-v2.5-asr";

    // Custom 3: Independent TTS
    public string TtsProvider { get; set; } = "mimo"; // mimo | openai_speech
    public string TtsEndpoint { get; set; } = "";
    public string TtsKey { get; set; } = "";
    public string TtsModel { get; set; } = "mimo-v2.5-tts";

    // Legacy MiMo fields kept for seamless upgrade & backward compatibility
    public string MimoKey { get; set; } = "";
    public string MimoVoice { get; set; } = "冰糖";
    public AssistantRole Role { get; set; } = new();

    internal static readonly string[] Voices = ["冰糖", "茉莉", "苏打", "白桦", "Mia", "Chloe", "Milo", "Dean"];
    internal static readonly string[] OpenAiVoices = ["alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer"];
    internal const string DefaultMimoEndpoint = "https://api.xiaomimimo.com/v1";

    internal bool IsHubMode => string.Equals(Mode, "hub", StringComparison.OrdinalIgnoreCase);
    internal bool UseResponsesApi => string.Equals(ChatApiMode, "responses", StringComparison.OrdinalIgnoreCase);
    internal bool IsOpenAiAsr => string.Equals(AsrProvider, "openai_whisper", StringComparison.OrdinalIgnoreCase);
    internal bool IsOpenAiTts => string.Equals(TtsProvider, "openai_speech", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => "AssistantSettings";
    internal static readonly string Location = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub", "assistant.dat");

    internal static Uri ParseEndpoint(string rawUrl, string label, bool appendV1 = true)
    {
        var raw = (rawUrl ?? "").Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
            uri.AbsolutePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"请填写有效的 HTTPS {label}，不含管理页或参数");
        var clean = uri.AbsoluteUri.TrimEnd('/');
        if (appendV1)
        {
            foreach (var suffix in new[] { "/chat/completions", "/responses", "/models", "/audio/transcriptions", "/audio/speech" })
            {
                if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    clean = clean[..^suffix.Length].TrimEnd('/');
                    break;
                }
            }
            var norm = new Uri(clean);
            return new Uri(clean + (norm.AbsolutePath == "/" ? "/v1/" : "/"));
        }
        return new Uri(clean + "/");
    }

    internal Uri BaseUri() => ParseEndpoint(Endpoint, "接口地址", appendV1: true);
    internal Uri HubBaseUri() => ParseEndpoint(HubEndpoint, "CloudHub 站点地址", appendV1: false);
    internal Uri AsrBaseUri() => ParseEndpoint(string.IsNullOrWhiteSpace(AsrEndpoint) ? DefaultMimoEndpoint : AsrEndpoint, "ASR 接口地址", appendV1: true);
    internal Uri TtsBaseUri() => ParseEndpoint(string.IsNullOrWhiteSpace(TtsEndpoint) ? DefaultMimoEndpoint : TtsEndpoint, "TTS 接口地址", appendV1: true);

    internal static bool SupportsTextTrial(string model) =>
        !string.IsNullOrWhiteSpace(model) && !model.Contains("realtime", StringComparison.OrdinalIgnoreCase);

    internal static string ValidSecret(string? raw, string label)
    {
        string key = (raw ?? "").Trim();
        if (key.Length > 4096 || key.Any(c => c <= ' ' || c >= 127))
            throw new ArgumentException($"请检查{label}格式");
        return key;
    }

    internal string ValidMimoKey() => ValidSecret(MimoKey, "小米 MiMo 密钥");
    internal string EffectiveAsrKey() => FirstNonEmpty(ValidSecret(AsrKey, "ASR 密钥"), ValidMimoKey());
    internal string EffectiveTtsKey() => FirstNonEmpty(ValidSecret(TtsKey, "TTS 密钥"), ValidSecret(AsrKey, "ASR 密钥"), ValidMimoKey());
    internal string EffectiveVoice() => string.IsNullOrWhiteSpace(MimoVoice) ? Voices[0] : MimoVoice.Trim();

    internal static string FirstNonEmpty(params string?[] vals)
    {
        foreach (var v in vals)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    internal static string MaskKey(string value)
    {
        var key = value.Trim();
        if (key.Length == 0) return "";
        const string mask = "********************";
        if (key.Length < 8 || key.Any(c => c <= ' ' || c >= 127)) return mask;
        int visible = Math.Min(4, key.Length / 4);
        return key[..visible] + mask + key[^visible..];
    }

    internal AssistantSettings Normalize()
    {
        string mode = IsHubMode ? "hub" : "custom";
        if (mode == "hub")
        {
            var hubUrl = HubBaseUri().AbsoluteUri.TrimEnd('/');
            var hubTok = ValidSecret(HubToken, "CloudHub 设备 Token");
            return this with
            {
                Mode = "hub",
                HubEndpoint = hubUrl,
                HubToken = hubTok,
                Role = (Role ?? new()).Normalize()
            };
        }

        var url = BaseUri().AbsoluteUri.TrimEnd('/');
        var chatKey = ValidSecret(Key, "对话 API Key");
        if (Model.Length > 160 || Model.Any(char.IsControl))
            throw new ArgumentException("请选择文字对话模型");

        string asrProto = IsOpenAiAsr ? "openai_whisper" : "mimo";
        string asrUrl = string.IsNullOrWhiteSpace(AsrEndpoint) ? "" : AsrBaseUri().AbsoluteUri.TrimEnd('/');
        string asrKey = ValidSecret(AsrKey, "ASR API Key");
        string asrModel = string.IsNullOrWhiteSpace(AsrModel) ? (asrProto == "mimo" ? "mimo-v2.5-asr" : "whisper-1") : AsrModel.Trim();

        string ttsProto = IsOpenAiTts ? "openai_speech" : "mimo";
        string ttsUrl = string.IsNullOrWhiteSpace(TtsEndpoint) ? "" : TtsBaseUri().AbsoluteUri.TrimEnd('/');
        string ttsKey = ValidSecret(TtsKey, "TTS API Key");
        string ttsModel = string.IsNullOrWhiteSpace(TtsModel) ? (ttsProto == "mimo" ? "mimo-v2.5-tts" : "tts-1") : TtsModel.Trim();
        string mimoKey = ValidMimoKey();
        string voice = string.IsNullOrWhiteSpace(MimoVoice) ? Voices[0] : MimoVoice.Trim();
        if (voice.Length > 64 || voice.Any(char.IsControl)) voice = Voices[0];

        return this with
        {
            Mode = "custom",
            ChatApiMode = UseResponsesApi ? "responses" : "chat_completions",
            Endpoint = url,
            Key = chatKey,
            Model = Model.Trim(),
            AsrProvider = asrProto,
            AsrEndpoint = asrUrl,
            AsrKey = asrKey,
            AsrModel = asrModel,
            TtsProvider = ttsProto,
            TtsEndpoint = ttsUrl,
            TtsKey = ttsKey,
            TtsModel = ttsModel,
            MimoKey = mimoKey,
            MimoVoice = voice,
            Role = (Role ?? new()).Normalize()
        };
    }

    internal void Save(string path)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Normalize(), SettingsJson.Default.AssistantSettings);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }

    internal static AssistantSettings Load(string path)
    {
        if (!File.Exists(path)) return new();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return (JsonSerializer.Deserialize(bytes, SettingsJson.Default.AssistantSettings) ?? throw new InvalidDataException()).Normalize(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

[JsonSerializable(typeof(AssistantSettings))]
internal partial class SettingsJson : JsonSerializerContext;
