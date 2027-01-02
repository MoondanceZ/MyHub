using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskHub.Scheduling;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class ScheduleSecretsJsonContext : JsonSerializerContext { }

/// <summary>
/// DPAPI-encrypted secret storage for scheduled task API keys (%LocalAppData%\DeskHub\schedule_secrets.dat).
/// Keeps API keys completely separate from plain-text SQLite tables.
/// </summary>
internal sealed class ScheduleSecretStore
{
    internal static readonly string DefaultLocation = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "schedule_secrets.dat");

    readonly object gate = new();
    readonly string? filePath;
    readonly Dictionary<string, string>? memoryOnly;

    internal ScheduleSecretStore(string? filePath = null, bool inMemory = false)
    {
        if (inMemory)
        {
            memoryOnly = new Dictionary<string, string>(StringComparer.Ordinal);
        }
        else
        {
            this.filePath = string.IsNullOrWhiteSpace(filePath) ? DefaultLocation : filePath;
        }
    }

    internal bool HasSecret(string? keyRef)
    {
        if (string.IsNullOrWhiteSpace(keyRef)) return false;
        return !string.IsNullOrWhiteSpace(GetSecret(keyRef));
    }

    internal string? GetSecret(string? keyRef)
    {
        if (string.IsNullOrWhiteSpace(keyRef)) return null;
        lock (gate)
        {
            var map = LoadLocked();
            return map.TryGetValue(keyRef, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;
        }
    }

    internal void SetSecret(string keyRef, string secret)
    {
        if (string.IsNullOrWhiteSpace(keyRef)) throw new ArgumentException("Invalid secret ref");
        string clean = (secret ?? "").Trim();
        lock (gate)
        {
            var map = LoadLocked();
            if (clean.Length == 0) map.Remove(keyRef);
            else map[keyRef] = clean;
            SaveLocked(map);
        }
    }

    internal void DeleteSecret(string? keyRef)
    {
        if (string.IsNullOrWhiteSpace(keyRef)) return;
        lock (gate)
        {
            var map = LoadLocked();
            if (map.Remove(keyRef)) SaveLocked(map);
        }
    }

    Dictionary<string, string> LoadLocked()
    {
        if (memoryOnly != null) return memoryOnly;
        if (filePath == null || !File.Exists(filePath)) return new(StringComparer.Ordinal);
        byte[]? plain = null;
        try
        {
            plain = ProtectedData.Unprotect(File.ReadAllBytes(filePath), null, DataProtectionScope.CurrentUser);
            var loaded = JsonSerializer.Deserialize(plain, ScheduleSecretsJsonContext.Default.DictionaryStringString);
            return loaded != null ? new Dictionary<string, string>(loaded, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        }
        catch
        {
            return new(StringComparer.Ordinal);
        }
        finally
        {
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    void SaveLocked(Dictionary<string, string> map)
    {
        if (memoryOnly != null || filePath == null) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(map, ScheduleSecretsJsonContext.Default.DictionaryStringString);
        string tmp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllBytes(tmp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(tmp, filePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
