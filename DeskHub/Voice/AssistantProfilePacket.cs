using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DeskHub;

internal static class AssistantProfilePacket
{
    // Seals v2 authenticated profile (kind=1 CloudHub site, kind=2 Custom 3-stage APIs).
    internal static byte[] Seal(byte[] key, Assistant.AssistantSettings saved)
    {
        var s = saved.Normalize();
        byte kind;
        string[] fields;
        int[] limits;

        if (s.IsHubMode)
        {
            if (s.HubBaseUri().Scheme != "https" || s.HubBaseUri().IsLoopback)
                throw new ArgumentException("CloudHub 站点需要设备可访问的 HTTPS 地址");
            if (string.IsNullOrWhiteSpace(s.HubToken))
                throw new ArgumentException("请先填写 CloudHub 设备 Token");
            kind = 1;
            fields = [s.HubEndpoint, s.HubToken];
            limits = [512, 1024];
        }
        else
        {
            if (s.BaseUri().Scheme != "https" || s.BaseUri().IsLoopback ||
                !Assistant.AssistantSettings.SupportsTextTrial(s.Model))
                throw new ArgumentException("需要设备可访问的 HTTPS 对话地址和文字模型");
            if (s.AsrBaseUri().Scheme != "https" || s.AsrBaseUri().IsLoopback)
                throw new ArgumentException("ASR 接口需要设备可访问的 HTTPS 地址");
            if (s.TtsBaseUri().Scheme != "https" || s.TtsBaseUri().IsLoopback)
                throw new ArgumentException("TTS 接口需要设备可访问的 HTTPS 地址");

            string asrKey = s.EffectiveAsrKey();
            string ttsKey = s.EffectiveTtsKey();
            kind = 2;
            fields =
            [
                s.ChatApiMode, s.Endpoint, s.Key, s.Model,
                s.AsrProvider, s.AsrBaseUri().AbsoluteUri.TrimEnd('/'), asrKey, s.AsrModel,
                s.TtsProvider, s.TtsBaseUri().AbsoluteUri.TrimEnd('/'), ttsKey, s.TtsModel,
                s.EffectiveVoice(), s.Role.Effective
            ];
            limits = [32, 512, 1024, 512, 32, 512, 1024, 256, 32, 512, 1024, 256, 64, 8192];
        }

        int size = 2; // [version=2][kind]
        for (int i = 0; i < fields.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(fields[i]) || fields[i].Contains('\0'))
                throw new ArgumentException("请先保存完整的 AI 助手配置，包括对话、ASR 和 TTS 密钥");
            int bytes = Encoding.UTF8.GetByteCount(fields[i]);
            if (bytes > limits[i] || (size += bytes + 1) > 8192)
                throw new ArgumentException("配置过长，请缩短角色提示词或检查密钥长度");
        }

        byte[] plain = new byte[size];
        try
        {
            plain[0] = 2;
            plain[1] = kind;
            int pos = 2;
            foreach (string field in fields)
                pos += Encoding.UTF8.GetBytes(field, plain.AsSpan(pos)) + 1;

            var envelope = new byte[size + 29];
            envelope[0] = 13;
            var nonce = envelope.AsSpan(1, 12);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(nonce, plain, envelope.AsSpan(29), envelope.AsSpan(13, 16), envelope.AsSpan(0, 1));

            using var packets = new MemoryStream();
            Span<byte> header = stackalloc byte[7];
            for (int offset = 0; offset < envelope.Length; offset += 3000)
            {
                int n = Math.Min(3000, envelope.Length - offset);
                header[0] = 9;
                BinaryPrimitives.WriteInt32BigEndian(header[1..], n + 2);
                header[5] = 13;
                header[6] = (byte)(offset + n == envelope.Length ? 1 : 0);
                packets.Write(header);
                packets.Write(envelope, offset, n);
            }
            return packets.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
