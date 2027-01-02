using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace DeskHub;

// One exchange per TCP connection and purpose. The device commits before it
// learns our public point. Compare the short code locally, never send it.
internal sealed class PairExchange : IDisposable
{
    readonly long started = Environment.TickCount64;
    ECDiffieHellman? desktop;
    byte[]? commitment;
    readonly byte[] material = new byte[24];
    long readyAt;
    internal bool Ready => readyAt != 0;
    internal const byte AssistantStage = 8;

    byte[] PublicPoint()
    {
        var q = desktop!.ExportParameters(false).Q;
        return [.. q.X!, .. q.Y!];
    }

    internal byte[] Accept(ReadOnlySpan<byte> digest)
    {
        if (commitment != null || Ready || digest.Length != 32 || Environment.TickCount64 - started >= 10000)
            throw new CryptographicException();
        commitment = digest.ToArray();
        desktop = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return [8,0,0,0,65,7, .. PublicPoint()];
    }

    internal void Open(ReadOnlySpan<byte> reveal)
    {
        if (desktop == null || commitment == null || Ready || Environment.TickCount64 - started >= 10000 ||
            reveal.Length != 65 || reveal[0] != AssistantStage ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(reveal), commitment))
            throw new CryptographicException();
        using var device = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = reveal[1..33].ToArray(), Y = reveal[33..].ToArray() }
        });
        byte[] transcript = [.. reveal, .. PublicPoint()];
        using var publicKey = device.PublicKey;
        var shared = desktop.DeriveRawSecretAgreement(publicKey);
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, material, SHA256.HashData(transcript), "DeskHub.Pair.v2"u8);
            readyAt = Environment.TickCount64;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            desktop.Dispose();
            desktop = null;
        }
    }

    internal static uint Parse(string input)
    {
        var digits = input.Replace(" ", "");
        if (digits.Length != 8 || !digits.All(char.IsAsciiDigit))
            throw new ArgumentException("请输入设备上的 8 位数字配对码");
        return uint.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
    }

    internal bool Matches(uint code) => Ready && Environment.TickCount64 - readyAt < 180000 &&
        BinaryPrimitives.ReadUInt64BigEndian(material.AsSpan(16)) % 100000000 == code;

    internal byte[] Key() => material[..16];

    public void Dispose()
    {
        desktop?.Dispose();
        desktop = null;
        readyAt = 0;
        CryptographicOperations.ZeroMemory(material);
    }
}

internal sealed partial class BridgeServer
{
    readonly Dictionary<TcpClient, PairExchange> exchanges = [];

    void ClearPair(TcpClient peer)
    {
        if (exchanges.Remove(peer, out var exchange)) exchange.Dispose();
    }

    bool QueuePair(TcpClient peer, byte[] data)
    {
        if (disposed || peer == owner || !displays.TryGetValue(peer, out var display) ||
            !display.Queue.Writer.TryWrite(data)) return false;
        panels[peer] = panels[peer] with { PairStage = 7, PairSent = Environment.TickCount64 };
        return true;
    }

    internal bool RequestPair(long id, byte op)
    {
        lock (gate)
        {
            var peer = panels.FirstOrDefault(item => item.Value.Id == id).Key;
            if (peer == null || op is not (3 or 6) || !QueuePair(peer, [8,0,0,0,1,op])) return false;
            ClearPair(peer);
            if (op == 6) exchanges[peer] = new PairExchange();
            return true;
        }
    }

    internal bool SubmitPair(long id, int stage, string input, Func<byte[], byte[]> seal)
    {
        uint code = PairExchange.Parse(input);
        lock (gate)
        {
            var peer = panels.FirstOrDefault(item => item.Value.Id == id).Key;
            if (peer == null || !exchanges.TryGetValue(peer, out var exchange) ||
                stage != PairExchange.AssistantStage || panels[peer].PairStage != stage || !exchange.Ready) return false;
            if (!exchange.Matches(code))
            {
                ClearPair(peer);
                QueuePair(peer, [8,0,0,0,1,3]);
                throw new ArgumentException("配对码不符或已过期，请重新配对");
            }
            var key = exchange.Key();
            try
            {
                var packet = seal(key);
                ClearPair(peer);
                return QueuePair(peer, packet);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }

    void PairReply(TcpClient client, ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            if (!panels.TryGetValue(client, out var panel) || data.IsEmpty) return;
            int stage = data[0];
            exchanges.TryGetValue(client, out var exchange);
            if (data.Length == 1)
            {
                if (stage is < 4 or 7 or 8 or > 11) return;
                ClearPair(client);
            }
            else if (exchange != null)
            {
                try
                {
                    if (data.Length == 33 && stage == 12)
                    {
                        if (QueuePair(client, exchange.Accept(data[1..]))) return;
                        throw new CryptographicException();
                    }
                    exchange.Open(data);
                }
                catch (Exception error) when (error is CryptographicException or ArgumentException)
                {
                    ClearPair(client);
                    stage = 5;
                }
            }
            else return;
            panels[client] = panel with { PairStage = stage, PairSent = Environment.TickCount64 };
        }
        notify(null);
    }
}
