using System.Buffers;
using System.Buffers.Binary;
using NAudio.Wave;
using VoiceBridge.Core;

namespace VoiceBridge.Audio;

internal sealed class NativePlayer(string device, float volume)
{
    private readonly object controls = new();
    private WasapiPlayback? active;
    private bool validatedSelection;

    public void SelectDevice(string id)
    {
        lock (controls)
        {
            if (device == id) return;
            device = id;
            validatedSelection = false;
            active?.SelectDevice(id);
        }
    }

    public void RememberUsableDevice(string id)
    {
        lock (controls)
            if (id == device || device.Length == 0) validatedSelection = true;
    }

    public void SetVolume(float value)
    {
        lock (controls)
        {
            volume = value;
            active?.SetVolume(value);
        }
    }

    public void Stop()
    {
        lock (controls) active?.RequestStop();
    }

    public async Task PlayAsync(AudioData audio, Func<Action, bool> startIfCurrent, CancellationToken token)
    {
        if (audio.Pcm is { } feed)
        {
            await PlayFeedAsync(AudioData.PcmSampleRate, 1, feed, startIfCurrent, token).ConfigureAwait(false);
            return;
        }

        using var bytes = new MemoryStream(audio.Bytes, writable: false);
        using WaveStream decoded = audio.IsWave ? new WaveFileReader(bytes) : new Mp3FileReader(bytes);
        if (decoded.WaveFormat is { Encoding: WaveFormatEncoding.Pcm, BitsPerSample: 16 })
        {
            await PlayFeedAsync(decoded.WaveFormat.SampleRate, decoded.WaveFormat.Channels,
                (write, cancellation) => ReadPcmAsync(decoded, write, cancellation), startIfCurrent, token).ConfigureAwait(false);
        }
        else
        {
            var samples = decoded.ToSampleProvider();
            await PlayFeedAsync(samples.WaveFormat.SampleRate, samples.WaveFormat.Channels,
                (write, cancellation) => DecodeAsync(samples, write, cancellation), startIfCurrent, token).ConfigureAwait(false);
        }
    }

    private async Task PlayFeedAsync(int rate, int channels, PcmFeed feed,
        Func<Action, bool> startIfCurrent, CancellationToken token)
    {
        WasapiPlayback playback;
        string selection;
        lock (controls)
        {
            if (active != null) throw new InvalidOperationException("A native playback is already active.");
            selection = device;
            active = playback = new WasapiPlayback(rate, channels, selection, volume, validatedSelection);
        }

        using (playback)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (token.UnsafeRegister(static state => ((WasapiPlayback)state!).RequestStop(), playback))
        {
            var primed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var primeBytes = rate * channels * sizeof(short) * 20 / 1000;
            var written = 0;
            var ready = playback.WaitReadyAsync(linked.Token);
            var producer = ProduceAsync();
            try
            {
                if (await Task.WhenAny(ready, producer).ConfigureAwait(false) == producer)
                    await producer.ConfigureAwait(false);
                await ready.ConfigureAwait(false);
                RememberUsableDevice(selection);
                if (await Task.WhenAny(primed.Task, producer, playback.Finished).ConfigureAwait(false) == producer)
                    await producer.ConfigureAwait(false);
                if (playback.Finished.IsCompleted)
                {
                    playback.CheckResult();
                    token.ThrowIfCancellationRequested();
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (written == 0)
                    throw new BridgeException("语音服务未返回可播放的音频。");
                if (!startIfCurrent(playback.Start))
                    return;
                var first = await Task.WhenAny(producer, playback.Finished).ConfigureAwait(false);
                if (first == producer) await producer.ConfigureAwait(false);
                await playback.Finished.ConfigureAwait(false);
                playback.CheckResult();
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                playback.RequestStop();
                try { await linked.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    try { await Task.WhenAll(producer, ready).ConfigureAwait(false); }
                    catch (Exception) { /* Preserve the initiating exception. */ }
                    await playback.Finished.ConfigureAwait(false);
                    lock (controls) active = null;
                }
            }

            async Task ProduceAsync()
            {
                await feed(PushAsync, linked.Token).ConfigureAwait(false);
                playback.Complete();
                primed.TrySetResult();
            }

            async ValueTask PushAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
            {
                if (data.Length % (channels * sizeof(short)) != 0)
                    throw new BridgeException("PCM 音频块格式无效。");
                while (!data.IsEmpty)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var count = playback.Write(data.Span);
                    if (count != 0)
                    {
                        data = data[count..];
                        if (written < primeBytes && (written += count) >= primeBytes)
                            primed.TrySetResult();
                    }
                    else
                        await playback.WaitForSpaceAsync(cancellation).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task ReadPcmAsync(WaveStream stream, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> push,
        CancellationToken token)
    {
        var block = stream.WaveFormat.BlockAlign;
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var capacity = buffer.Length / block * block;
            int count;
            while ((count = stream.Read(buffer, 0, capacity)) != 0)
                await push(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task DecodeAsync(ISampleProvider source, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> push,
        CancellationToken token)
    {
        var samples = ArrayPool<float>.Shared.Rent(4096);
        var pcm = ArrayPool<byte>.Shared.Rent(samples.Length * sizeof(short));
        try
        {
            var channels = source.WaveFormat.Channels;
            var capacity = samples.Length / channels * channels;
            int count;
            while ((count = source.Read(samples, 0, capacity)) != 0)
            {
                for (var i = 0; i < count; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)Math.Clamp(samples[i] * 32768, -32768, 32767));
                await push(pcm.AsMemory(0, count * sizeof(short)), token).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pcm);
            ArrayPool<float>.Shared.Return(samples);
        }
    }
}
