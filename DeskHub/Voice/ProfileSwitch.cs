using System.Security.Cryptography;

namespace DeskHub;

// A round stores one switch authorization, replaced only after local confirmation.
// The pair code, transfer key and API credentials are never used as switch tokens.
internal static class ProfileSwitch
{
    static string DirectoryName => Path.Combine(Path.GetDirectoryName(Assistant.AssistantSettings.Location)!, "RoundKeys");
    internal static bool ValidId(string id) => id.Length == 32 && id.All(char.IsAsciiHexDigit);
    internal static bool Available(string id, string? folder = null) => ValidId(id) && File.Exists(Path.Combine(folder ?? DirectoryName, id + ".dat"));

    internal static string Remember(byte[] pairKey, string? folder = null)
    {
        byte[] key = HMACSHA256.HashData(pairKey, "DeskHub.Switch.v1"u8);
        try
        {
            string id = Convert.ToHexString(SHA256.HashData(key).AsSpan(0, 16));
            string path = Path.Combine(folder ?? DirectoryName, id + ".dat");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            return id;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static byte[] Command(string id, string nonce, bool toHub, string? folder = null)
    {
        if (nonce.Length != 64) throw new ArgumentException();
        byte op = toHub ? (byte)14 : (byte)15;
        return [8, 0, 0, 0, 65, op, .. Convert.FromHexString(nonce), .. Sign(id, nonce, op, folder)];
    }

    internal static byte[] MicKey(string id, string nonce, string? folder = null) => Sign(id, nonce, 32, folder);

    static byte[] Sign(string id, string nonce, byte op, string? folder)
    {
        if (!ValidId(id) || nonce.Length != 64) throw new ArgumentException();
        var key = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(folder ?? DirectoryName, id + ".dat")),
            null, DataProtectionScope.CurrentUser);
        try
        {
            if (key.Length != 32 || id != Convert.ToHexString(SHA256.HashData(key).AsSpan(0, 16)))
                throw new CryptographicException();
            byte[] request = [op, .. Convert.FromHexString(nonce)];
            return HMACSHA256.HashData(key, request);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
