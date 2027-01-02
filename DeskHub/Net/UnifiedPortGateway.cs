using System.Net;
using System.Net.Sockets;

namespace DeskHub.Net;

/// <summary>
/// Unified single-port TCP gateway for DeskHub (default :8765).
/// Performs zero-delay first-byte protocol dispatch so HTTP/WebSocket modules
/// (MobileHub REST, Control WS, Remote Desktop WS, Voice Bridge WS, and future extensions)
/// share the exact same port with raw binary hardware streams (ESP32-S3 round screen).
/// </summary>
internal sealed class UnifiedPortGateway : IDisposable
{
    internal const int DefaultPort = 8765;
    const int PeekTimeoutMs = 90;

    readonly TcpListener? listener;
    readonly CancellationTokenSource cts = new();
    int disposed;

    internal int Port { get; }
    internal bool Listening { get; }
    internal string? Error { get; }

    /// <summary>
    /// Handles HTTP/1.1 & WebSocket upgrade connections (0ms dispatch when client speaks HTTP).
    /// Signature: (tcp, stream, prefetchedBytes, ct)
    /// </summary>
    internal Func<TcpClient, NetworkStream, byte[], CancellationToken, Task>? HttpHandler { get; set; }

    /// <summary>
    /// Handles server-speaks-first binary stream clients (e.g. ESP32-S3 round screen).
    /// Signature: (tcp, stream, prefetchedBytes, ct)
    /// </summary>
    internal Func<TcpClient, NetworkStream, byte[], CancellationToken, Task>? BinaryHandler { get; set; }

    internal UnifiedPortGateway(int port = DefaultPort, bool testing = false)
    {
        int targetPort = port is >= 1 and <= 65535 ? port : DefaultPort;
        if (testing)
        {
            Port = targetPort;
            Listening = false;
            return;
        }

        try
        {
            listener = new TcpListener(IPAddress.Any, targetPort);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start(64);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Listening = true;
            _ = Task.Run(() => AcceptLoopAsync(cts.Token));
        }
        catch (Exception ex)
        {
            Port = targetPort;
            Listening = false;
            Error = $"统一网关端口 {targetPort} 启动失败：{ex.Message}";
        }
    }

    async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener != null)
        {
            try
            {
                var tcp = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => DispatchClientAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { try { await Task.Delay(150, ct); } catch { break; } }
        }
    }

    async Task DispatchClientAsync(TcpClient tcp, CancellationToken ct)
    {
        bool handedOff = false;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();

            // Peek initial bytes quickly: HTTP/WS clients immediately send ASCII verbs
            // ("GET ", "POST", "PUT ", "DELE", "OPTI", "HEAD", "PATC"), so they dispatch in <0.1ms.
            // Server-speaks-first binary hardware clients (ESP32 round screen) stay silent briefly
            // waiting for greeting, so after PeekTimeoutMs they fall through cleanly to BinaryHandler.
            byte[] prefetched = await PeekInitialBytesAsync(stream, ct);

            if (LooksLikeHttpRequest(prefetched))
            {
                var handler = HttpHandler;
                if (handler != null)
                {
                    handedOff = true;
                    await handler(tcp, stream, prefetched, ct);
                }
            }
            else
            {
                var handler = BinaryHandler;
                if (handler != null)
                {
                    handedOff = true;
                    await handler(tcp, stream, prefetched, ct);
                }
            }
        }
        catch { }
        finally
        {
            if (!handedOff)
            {
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    static async Task<byte[]> PeekInitialBytesAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4];
        int total = 0;
        using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        peekCts.CancelAfter(PeekTimeoutMs);
        try
        {
            while (total < 4)
            {
                int n = await stream.ReadAsync(buf.AsMemory(total, 4 - total), peekCts.Token);
                if (n <= 0) break;
                total += n;
                // Fail fast on first byte if clearly non-ASCII HTTP method letter (e.g., binary 0x01/0x02)
                if (total == 1 && !IsHttpMethodStart(buf[0])) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Expected timeout for server-speaks-first binary hardware (ESP32-S3)
        }
        catch (IOException) { }

        return total == 0 ? [] : (total == buf.Length ? buf : buf[..total]);
    }

    static bool IsHttpMethodStart(byte b) =>
        b is (byte)'G' or (byte)'P' or (byte)'O' or (byte)'D' or (byte)'H';

    internal static bool LooksLikeHttpRequest(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < 4) return false;
        return prefix.SequenceEqual("GET "u8)
            || prefix.SequenceEqual("POST"u8)
            || prefix.SequenceEqual("PUT "u8)
            || prefix.SequenceEqual("DELE"u8)
            || prefix.SequenceEqual("OPTI"u8)
            || prefix.SequenceEqual("HEAD"u8)
            || prefix.SequenceEqual("PATC"u8);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { cts.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        cts.Dispose();
    }
}
