using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace CloudHub.Remote;

/// <summary>
/// Lightweight RFC 5389 STUN Binding responder hosted inside CloudHub.
/// Allows DeskHub and MobileHub to discover their reflexive public IP:Port
/// using the existing cloud server with zero external STUN dependencies.
/// </summary>
public sealed class UdpReflectorService : BackgroundService
{
    public const int DefaultPort = 8096;
    public const uint StunMagicCookie = 0x2112A442;
    public const ushort StunBindingRequest = 0x0001;
    public const ushort StunBindingResponse = 0x0101;
    public const ushort AttrMappedAddress = 0x0001;
    public const ushort AttrXorMappedAddress = 0x0020;

    private readonly ILogger<UdpReflectorService> _logger;
    private readonly IHostEnvironment _env;
    private readonly int _port;

    public int ListeningPort { get; private set; }

    public UdpReflectorService(ILogger<UdpReflectorService> logger, IHostEnvironment env, IConfiguration config)
    {
        _logger = logger;
        _env = env;
        var raw = Environment.GetEnvironmentVariable("CLOUDHUB_STUN_PORT")
            ?? config["CloudHub:StunPort"];
        if (int.TryParse(raw, out var configured))
        {
            _port = configured;
        }
        else
        {
            _port = env.IsEnvironment("Testing") ? 0 : DefaultPort;
        }
    }

    public int AdvertisedPort => ListeningPort > 0 ? ListeningPort : (_port > 0 ? _port : DefaultPort);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_port <= 0)
        {
            _logger.LogInformation("CloudHub UDP STUN reflector disabled (port={Port}, env={Env})", _port, _env.EnvironmentName);
            return;
        }

        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, _port));
            ListeningPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            _logger.LogInformation("CloudHub UDP STUN reflector listening on 0.0.0.0:{Port}", ListeningPort);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var received = await udp.ReceiveAsync(stoppingToken);
                    if (TryBuildStunBindingResponse(received.Buffer, received.RemoteEndPoint, out var response))
                    {
                        await udp.SendAsync(response, response.Length, received.RemoteEndPoint);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // Ignore transient ICMP Port Unreachable or peer reset errors on UDP sockets.
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error handling UDP STUN packet");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to bind CloudHub UDP STUN reflector on port {Port}; clients will fall back to public STUN", _port);
        }
        finally
        {
            ListeningPort = 0;
            udp?.Dispose();
        }
    }

    public static bool TryBuildStunBindingResponse(
        ReadOnlySpan<byte> request,
        IPEndPoint remoteEndPoint,
        out byte[] response)
    {
        response = [];
        if (request.Length < 20) return false;
        ushort msgType = BinaryPrimitives.ReadUInt16BigEndian(request[..2]);
        uint cookie = BinaryPrimitives.ReadUInt32BigEndian(request.Slice(4, 4));
        if (msgType != StunBindingRequest || cookie != StunMagicCookie) return false;

        var addr = remoteEndPoint.Address;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        ushort port = (ushort)remoteEndPoint.Port;

        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            var ipBytes = addr.GetAddressBytes();
            // 20-byte header + 12-byte XOR-MAPPED-ADDRESS + 12-byte MAPPED-ADDRESS = 44 bytes
            response = new byte[44];
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), StunBindingResponse);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), 24);
            BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), StunMagicCookie);
            request.Slice(8, 12).CopyTo(response.AsSpan(8, 12));

            // XOR-MAPPED-ADDRESS (0x0020)
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20, 2), AttrXorMappedAddress);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22, 2), 8);
            response[24] = 0x00;
            response[25] = 0x01; // IPv4
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26, 2), (ushort)(port ^ (StunMagicCookie >> 16)));
            uint ipVal = BinaryPrimitives.ReadUInt32BigEndian(ipBytes);
            BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(28, 4), ipVal ^ StunMagicCookie);

            // MAPPED-ADDRESS (0x0001) for compatibility
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(32, 2), AttrMappedAddress);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(34, 2), 8);
            response[36] = 0x00;
            response[37] = 0x01; // IPv4
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(38, 2), port);
            ipBytes.CopyTo(response.AsSpan(40, 4));
            return true;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var ipBytes = addr.GetAddressBytes();
            // 20-byte header + 24-byte XOR-MAPPED-ADDRESS (4 header + 20 value) = 44 bytes
            response = new byte[44];
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), StunBindingResponse);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), 24);
            BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), StunMagicCookie);
            request.Slice(8, 12).CopyTo(response.AsSpan(8, 12));

            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20, 2), AttrXorMappedAddress);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22, 2), 20);
            response[24] = 0x00;
            response[25] = 0x02; // IPv6
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26, 2), (ushort)(port ^ (StunMagicCookie >> 16)));

            Span<byte> mask = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask[..4], StunMagicCookie);
            request.Slice(8, 12).CopyTo(mask[4..]);
            for (int i = 0; i < 16; i++)
            {
                response[28 + i] = (byte)(ipBytes[i] ^ mask[i]);
            }
            return true;
        }

        return false;
    }
}
