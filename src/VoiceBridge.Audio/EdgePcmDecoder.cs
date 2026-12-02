using NAudio.Wave;
using VoiceBridge.Core;

namespace VoiceBridge.Audio;

public static class EdgePcmDecoder
{
    private static readonly int[] BitRates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];

    public static async Task DecodeAsync(
        Func<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, CancellationToken, Task> readMp3,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writePcm, CancellationToken token)
    {
        // The bundled Edge helper requests MPEG-2 Layer III, mono, 24 kHz.
        var pending = new byte[8192];
        var pcm = new byte[4096];
        using var source = new MemoryStream(pending, writable: false);
        AcmMp3FrameDecompressor? decoder = null;
        var pendingBytes = 0;
        var produced = false;
        try
        {
            await readMp3(ReceiveAsync, token).ConfigureAwait(false);
            if (pendingBytes != 0 || !produced)
                throw new BridgeException("Edge 朗读的音频流不完整。");
        }
        finally { decoder?.Dispose(); }

        async ValueTask ReceiveAsync(ReadOnlyMemory<byte> input, CancellationToken cancellation)
        {
            while (!input.IsEmpty)
            {
                var copied = Math.Min(input.Length, pending.Length - pendingBytes);
                input.Span[..copied].CopyTo(pending.AsSpan(pendingBytes));
                pendingBytes += copied;
                input = input[copied..];
                var consumed = 0;
                while (pendingBytes - consumed >= 4)
                {
                    var length = FrameLength(pending.AsSpan(consumed, 4));
                    if (pendingBytes - consumed < length) break;
                    cancellation.ThrowIfCancellationRequested();
                    source.Position = consumed;
                    var frame = Mp3Frame.LoadFromStream(source)
                        ?? throw new BridgeException("Edge 朗读返回了无效的 MP3 音频帧。");
                    decoder ??= new AcmMp3FrameDecompressor(new Mp3WaveFormat(AudioData.PcmSampleRate, 1, length, frame.BitRate));
                    var bytes = decoder.DecompressFrame(frame, pcm, 0);
                    if (bytes > 0)
                    {
                        produced = true;
                        await writePcm(pcm.AsMemory(0, bytes), cancellation).ConfigureAwait(false);
                    }
                    consumed += length;
                }
                if (consumed != 0)
                {
                    pendingBytes -= consumed;
                    pending.AsSpan(consumed, pendingBytes).CopyTo(pending);
                }
            }
        }
    }

    private static int FrameLength(ReadOnlySpan<byte> header)
    {
        var rate = BitRates[(header[2] >> 4) & 15];
        if (header[0] != 255 || (header[1] & 254) != 242 || (header[2] & 12) != 4 ||
            (header[3] & 192) != 192 || rate == 0)
            throw new BridgeException("Edge 朗读返回的音频流格式不受支持。可切换到 NAudio 兼容播放。");
        return 72000 * rate / AudioData.PcmSampleRate + ((header[2] >> 1) & 1);
    }
}
