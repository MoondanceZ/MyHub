using System.Security.Cryptography;
using System.Text;
using CloudHub.Storage;

namespace CloudHub.Services;

public sealed class AdminAuth
{
    public const string CookieName = "ch_session";
    private const string LegacyCookieName = "vh_session";
    private const int Pbkdf2Iterations = 100_000;
    private readonly HubDatabase _db;
    private readonly byte[] _signingKey;

    public AdminAuth(HubDatabase db)
    {
        _db = db;
        var existing = db.GetKv("cookie_signing_key");
        if (string.IsNullOrEmpty(existing))
        {
            _signingKey = RandomNumberGenerator.GetBytes(32);
            db.SetKv("cookie_signing_key", Convert.ToBase64String(_signingKey));
        }
        else
        {
            _signingKey = Convert.FromBase64String(existing);
        }
    }

    public bool IsInitialized() => !string.IsNullOrEmpty(_db.GetKv("admin_password_hash"));

    public void SetupAdminPassword(string password)
    {
        if (IsInitialized()) throw new InvalidOperationException("管理员密码已初始化");
        ValidatePassword(password);
        SavePassword(password);
    }

    public bool ChangePassword(string currentPassword, string newPassword)
    {
        if (!VerifyPassword(currentPassword)) return false;
        ValidatePassword(newPassword);
        SavePassword(newPassword);
        return true;
    }

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6 || password.Length > 128)
            throw new ArgumentException("密码长度需在 6 到 128 位之间");
    }

    private void SavePassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        _db.SetKv("admin_password_salt", Convert.ToBase64String(salt));
        _db.SetKv("admin_password_hash", Convert.ToBase64String(hash));
    }

    public bool VerifyPassword(string password)
    {
        var saltB64 = _db.GetKv("admin_password_salt");
        var hashB64 = _db.GetKv("admin_password_hash");
        if (string.IsNullOrEmpty(saltB64) || string.IsNullOrEmpty(hashB64)) return false;
        var salt = Convert.FromBase64String(saltB64);
        var expected = Convert.FromBase64String(hashB64);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password ?? "", salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public string IssueSessionCookie()
    {
        var exp = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var payload = $"{exp}.{nonce}";
        var sig = ComputeHmac(payload);
        return $"{payload}.{sig}";
    }

    public bool ValidateSessionCookie(string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(cookieValue)) return false;
        var parts = cookieValue.Split('.');
        if (parts.Length != 3) return false;
        if (!long.TryParse(parts[0], out var exp)) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
        var payload = $"{parts[0]}.{parts[1]}";
        var expectedSig = ComputeHmac(payload);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(parts[2]),
            Encoding.ASCII.GetBytes(expectedSig));
    }

    public bool IsAdminRequest(HttpContext ctx) =>
        (ctx.Request.Cookies.TryGetValue(CookieName, out var token) && ValidateSessionCookie(token)) ||
        (ctx.Request.Cookies.TryGetValue(LegacyCookieName, out var legacy) && ValidateSessionCookie(legacy));

    public static (string PlaintextToken, string TokenHash, string Prefix) GenerateDeviceToken()
    {
        var raw = $"ch_{Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant()}";
        return (raw, HashDeviceToken(raw), raw[..11] + "...");
    }

    public static string HashDeviceToken(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private string ComputeHmac(string payload)
    {
        var mac = HMACSHA256.HashData(_signingKey, Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }
}
