using CloudHub.Models;
using CloudHub.Services;
using CloudHub.Storage;
using Xunit;

namespace CloudHub.Tests;

public sealed class DatabaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vh-db-{Guid.NewGuid():N}");
    private readonly HubDatabase _db;

    public DatabaseTests()
    {
        _db = new HubDatabase(Path.Combine(_dir, "cloudhub.db"));
    }

    [Fact]
    public void DefaultModelMatchesMimoPresetForNewAndBlankSettings()
    {
        Assert.Equal("mimo-v2.6-flash", _db.GetSettings().ChatModel);
        var update = new AiSettingsUpdate(
            "", "", "  ", "chat_completions",
            "mimo", "", "", "", "mimo", "", "", "", "冰糖",
            true, 12, "北京", 39.90, 116.40, "default");
        _db.SaveSettings(update);
        Assert.Equal("mimo-v2.6-flash", _db.GetSettingsView().ChatModel);
        _db.SaveSettings(update with { ChatModel = "other-model" });
        Assert.Equal("other-model", _db.GetSettings().ChatModel);
    }

    [Fact]
    public void SeedsDefaultRolesAndPreservesSecretsOnBlankUpdate()
    {
        var roles = _db.ListRoles();
        Assert.Contains(roles, r => r.Id == "default");
        Assert.True(roles.Count >= 3);

        _db.SaveSettings(new AiSettingsUpdate(
            "http://127.0.0.1:8317/v1", "sk-chat-secret-1234", "gpt-5", "responses",
            "openai_whisper", "https://api.openai.com/v1", "sk-asr-secret-2222", "whisper-1",
            "mimo", "https://api.xiaomimimo.com/v1", "sk-tts-secret-3333", "mimo-v2.5-tts", "茉莉",
            true, 12, "北京", 39.90, 116.40, "default"));

        // Save again with empty keys: must preserve existing secrets across all 3 stages
        var updated = _db.SaveSettings(new AiSettingsUpdate(
            "http://127.0.0.1:8317/v1", "", "gpt-5", "chat_completions",
            "openai_whisper", "https://api.openai.com/v1", null, "whisper-1",
            "mimo", "https://api.xiaomimimo.com/v1", "", "mimo-v2.5-tts", "冰糖",
            false, 8, "北京", 39.90, 116.40, "tech"));

        Assert.Equal("sk-chat-secret-1234", updated.ChatApiKey);
        Assert.Equal("sk-asr-secret-2222", updated.AsrApiKey);
        Assert.Equal("sk-tts-secret-3333", updated.TtsApiKey);
        Assert.Equal("冰糖", updated.EffectiveTtsVoice());
        Assert.Equal("chat_completions", updated.ChatApiMode);
        Assert.False(updated.EnableTools);

        var view = _db.GetSettingsView();
        Assert.DoesNotContain("secret", view.ChatApiKeyMasked);
        Assert.DoesNotContain("secret", view.AsrApiKeyMasked);
        Assert.DoesNotContain("secret", view.TtsApiKeyMasked);
        Assert.True(view.HasChatApiKey && view.HasAsrApiKey && view.HasTtsApiKey);
    }

    [Fact]
    public void DeviceTokensAuthenticateAndRevokeCleanly()
    {
        var (plain, hash, prefix) = AdminAuth.GenerateDeviceToken();
        var dev = _db.CreateDevice("书桌屏", "C4:9E:7E:1E:12:18", "default", hash, prefix);

        var found = _db.FindActiveDeviceByTokenHash(AdminAuth.HashDeviceToken(plain));
        Assert.NotNull(found);
        Assert.Equal(dev.Id, found!.Id);

        Assert.True(_db.RevokeDevice(dev.Id));
        Assert.Null(_db.FindActiveDeviceByTokenHash(AdminAuth.HashDeviceToken(plain)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
