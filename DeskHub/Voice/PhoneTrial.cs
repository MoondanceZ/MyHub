using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace DeskHub;

// A trial binds to one existing TCP connection. A reconnect requires a new selection.
internal sealed record PhoneSource(TcpClient Client, string Label);

internal sealed partial class BridgeServer
{
    readonly Dictionary<TcpClient, PhoneSource> senders = [];
    PhoneTrial? phone, phoneOwner;
    internal PhoneSource[] PhoneSources
    {
        get
        {
            lock (gate) return senders.Values.Where(s => IsPhone(s.Client)).ToArray();
        }
    }

    bool IsPhone(TcpClient client) => !displays.ContainsKey(client) && !panels.ContainsKey(client);

    internal PhoneTrial? OpenPhone(PhoneSource source)
    {
        lock (gate)
        {
            if (disposed || owner != null || phone != null || !clients.ContainsKey(source.Client) ||
                !IsPhone(source.Client))
                return null;
            return phone = new PhoneTrial(this, source);
        }
    }

    internal sealed class PhoneTrial(BridgeServer server, PhoneSource source) : IDisposable
    {
        internal PhoneSource Source => source;
        sealed class Turn
        {
            internal readonly TaskCompletionSource<bool> Pressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<byte[]?> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly MemoryStream Audio = new();
            internal bool TooLong;
        }

        Turn? pending;
        // These three calls run under the bridge lock. Ignore presses while an answer is playing.
        internal void Press() => pending?.Pressed.TrySetResult(true);

        internal void Audio(byte[] pcm)
        {
            if (pending is not { } turn || !turn.Pressed.Task.IsCompleted || turn.TooLong) return;
            if (turn.Audio.Length + pcm.Length > 32000 * TrialMicrophone.Seconds) turn.TooLong = true;
            else turn.Audio.Write(pcm);
        }

        internal void Release()
        {
            if (pending is not { } turn || !turn.Pressed.Task.IsCompleted) return;
            pending = null;
            turn.Released.TrySetResult(turn.TooLong || turn.Audio.Length < 8000 ? [] : turn.Audio.ToArray());
        }

        internal async Task<byte[]?> Listen(Action<string, bool> state, CancellationToken token, string? hint = null)
        {
            string status = "请在手机上按住说话";
            if (hint != null) status = hint;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var turn = new Turn();
                lock (server.gate)
                {
                    if (server.phone != this) throw new IOException("手机连接已断开");
                    pending = turn;
                }
                state(status, false);
                try
                {
                    if (!await turn.Pressed.Task.WaitAsync(TimeSpan.FromSeconds(TrialInput.IdleSeconds), token))
                        throw new IOException("手机连接已断开");
                }
                catch (TimeoutException) { return null; }
                state("正在接收手机语音 · 松开发送", true);
                var pcm = await turn.Released.Task.WaitAsync(TimeSpan.FromSeconds(TrialMicrophone.Seconds + 3), token);
                token.ThrowIfCancellationRequested();
                if (pcm == null) throw new IOException("手机连接已断开");
                if (pcm.Length != 0) return Resample(pcm);
                status = turn.TooLong ? "超过 15 秒，未发送 · 请重新按住" : "录音太短，未发送 · 请重新按住";
            }
        }

        // The sender streams mono 16 kHz PCM16. The assistant pipeline uses 24 kHz PCM16.
        static byte[] Resample(byte[] pcm)
        {
            var samples = MemoryMarshal.Cast<byte, short>(pcm);
            var result = new byte[(samples.Length * 3 / 2) * 2];
            var output = MemoryMarshal.Cast<byte, short>(result.AsSpan());
            for (int i = 0; i < output.Length; i++)
            {
                int index = i * 2 / 3, weight = i * 2 % 3;
                int next = Math.Min(index + 1, samples.Length - 1);
                output[i] = (short)((samples[index] * (3 - weight) + samples[next] * weight) / 3);
            }
            return result;
        }

        public void Dispose()
        {
            lock (server.gate)
            {
                if (server.phone != this) return;
                server.phone = null;
                if (pending is { } turn)
                {
                    turn.Pressed.TrySetResult(false);
                    turn.Released.TrySetResult(null);
                    pending = null;
                }
            }
        }
    }
}
