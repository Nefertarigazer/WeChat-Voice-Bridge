using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;
using VoiceBridge.Audio;
using VoiceBridge.AudioBenchmark;
using VoiceBridge.Core;
using VoiceBridge.FishAudio;
using VoiceBridge.WeChat;

if (args is ["diagnostics"] or ["diagnostics", _] or ["diagnostics", "fade", _])
{
    await PlaybackDiagnostics.RunAsync(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2));
    return;
}
if (args.Length < 4 || !int.TryParse(args[3], out var trials) || trials < 1)
    throw new ArgumentException("Usage: AudioBenchmark voice.wav voice.mp3 text.txt trials [cpu|cpu-pcm|edge], or diagnostics [fade|route|resources]");

var wave = File.ReadAllBytes(args[0]);
var text = File.ReadAllText(args[2]).Trim();
using var waveReader = new WaveFileReader(new MemoryStream(wave));
if (waveReader.WaveFormat.SampleRate != AudioData.PcmSampleRate ||
    waveReader.WaveFormat is not { Channels: 1, BitsPerSample: 16, Encoding: WaveFormatEncoding.Pcm })
    throw new ArgumentException("Expected mono PCM16 24 kHz WAV.");
var pcm = new byte[waveReader.Length];
waveReader.ReadExactly(pcm);

var mode = args.Length > 4 ? args[4] : "";
var cpu = mode is "cpu" or "cpu-pcm";
var online = mode == "edge";
var volume = cpu ? 0.01f : 0.06f;
var player = new WindowsPlayer("", volume);
player.Validate();
var settings = online ? new SpeechProviderProfile { Id = "benchmark", Kind = SpeechProviderKind.EdgeTts } :
    new SpeechProviderProfile { Id = "benchmark", Kind = SpeechProviderKind.Fish, Model = FishSpeech.Model };
var voice = new VoiceProfile { ProviderId = settings.Id, VoiceId = online ? "zh-CN-XiaoxiaoNeural" : "benchmark_voice" };
var fixture = new ScheduledSpeechResponse(File.ReadAllBytes(args[1]), pcm, text);
using var edge = online ? new EdgeSpeechHost(Environment.GetEnvironmentVariable("WVB_EDGE_SCRIPT")
    ?? throw new InvalidOperationException("Set WVB_EDGE_SCRIPT to the packaged edge_speak.py.")) : null;
var edgeResponseEnd = 0L;
using var factory = new SpeechProviderFactory(fixture,
    edge: edge is null ? null : (request, token) => edge.SpeakAsync(request.Text, request.Voice, request.Speed, token),
    streamPcm: WindowsPlayer.UseNativeBackend,
    edgePcm: edge is null ? null : async (request, consume, token) =>
    {
        await EdgePcmDecoder.DecodeAsync((receive, cancellation) =>
            edge.SpeakStreamingAsync(request.Text, request.Voice, request.Speed, receive, cancellation), consume, token);
        edgeResponseEnd = Stopwatch.GetTimestamp();
    });
var speech = factory.Create(settings, voice, () => "fixture-credential");
Console.WriteLine("trial,format,first_response_ms,response_end_ms,submit_ms,loopback_ttfa_ms,elapsed_ms,process_cpu_ms,process_cycles,handles,private_bytes");
using var process = Process.GetCurrentProcess();
var timeouts = 0;
for (var i = 0; i <= trials;)
{
    using var capture = cpu ? null : await ProcessLoopback.OpenAsync();
    using var captureDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(26));
    var captureTask = capture is null ? Task.FromResult<double?>(null)
        : Task.Run(() => capture.FirstOutput(captureDeadline.Token));
    using var playbackDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = playbackDeadline.Token;
    process.Refresh();
    var cpuAtStart = process.TotalProcessorTime;
    var cyclesAtStart = ProcessCounters.Cycles(process.SafeHandle);
    var start = Stopwatch.GetTimestamp();
    var firstResponse = double.NaN;
    var submit = double.NaN;
    AudioData audio;
    try
    {
        audio = cpu ? (mode == "cpu-pcm" ? new AudioData([], Pcm: FeedPcmAsync) : new AudioData(wave, IsWave: true))
            : await speech.SynthesizeAsync(text, () => firstResponse = Elapsed(), token);
        await player.PlayAsync(audio, play =>
        {
            play();
            submit = Elapsed();
            return true;
        }, token);
    }
    catch (OperationCanceledException) when (online && token.IsCancellationRequested && ++timeouts <= 3)
    {
        Console.Error.WriteLine(FormattableString.Invariant($"Edge synthesis timed out after {Elapsed():F0} ms on trial {i}. Retrying."));
        captureDeadline.Cancel();
        await captureTask;
        continue;
    }
    var elapsed = Elapsed();
    var cycles = ProcessCounters.Cycles(process.SafeHandle) - cyclesAtStart;
    process.Refresh();
    var cpuTime = (process.TotalProcessorTime - cpuAtStart).TotalMilliseconds;
    await Task.Delay(50);
    await captureDeadline.CancelAsync();
    var firstOutput = await captureTask;
    var ttfa = firstOutput - (start * (1000.0 / Stopwatch.Frequency));
    var responseEnd = cpu ? double.NaN : online && audio.Pcm == null ? firstResponse :
        Stopwatch.GetElapsedTime(start, online ? edgeResponseEnd : fixture.ResponseEnd).TotalMilliseconds;
    var format = cpu ? (audio.Pcm == null ? "wav" : "pcm") : online ? (audio.Pcm == null ? "edge-mp3" : "edge-pcm") : fixture.Format;
    if (!cpu && (ttfa is null || ttfa < 0))
        throw new InvalidOperationException("No non-silent sample from the benchmark process was captured.");
    process.Refresh();
    Console.WriteLine(FormattableString.Invariant(
        $"{i},{format},{firstResponse:F3},{responseEnd:F3},{submit:F3},{ttfa:F3},{elapsed:F3},{cpuTime:F3},{cycles},{process.HandleCount},{process.PrivateMemorySize64}"));
    i++;

    double Elapsed() => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}

async Task FeedPcmAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> consume, CancellationToken token)
{
    const int block = AudioData.PcmSampleRate * sizeof(short) * 40 / 1000;
    for (var offset = 0; offset < pcm.Length; offset += block)
        await consume(pcm.AsMemory(offset, Math.Min(block, pcm.Length - offset)), token);
}

internal static class ProcessCounters
{
    public static ulong Cycles(SafeProcessHandle handle)
    {
        if (!QueryProcessCycleTime(handle, out var result))
            throw new System.ComponentModel.Win32Exception();
        return result;
    }

    [DllImport("Kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryProcessCycleTime(SafeProcessHandle process, out ulong cycles);
}

internal sealed class ScheduledSpeechResponse(byte[] mp3, byte[] pcm, string text) : HttpMessageHandler
{
    public string Format { get; private set; } = "";
    public long ResponseEnd { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        if (payload.RootElement.GetProperty("text").GetString() != text)
            throw new InvalidOperationException("The speech test text changed.");
        Format = payload.RootElement.GetProperty("format").GetString()!;
        var body = Format == "pcm" ? pcm : mp3;
        var chunkCount = (pcm.Length + 1919) / 1920;  // One chunk per 40 ms of source audio.
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ScheduledStream(body, (body.Length + chunkCount - 1) / chunkCount,
                () => ResponseEnd = Stopwatch.GetTimestamp()))
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(Format == "pcm" ? "audio/pcm" : "audio/mpeg");
        response.Content.Headers.ContentLength = body.Length;
        return response;
    }

    private sealed class ScheduledStream(byte[] bytes, int chunkSize, Action finished) : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length) { finished(); return 0; }
            await Task.Delay(Position == 0 ? 100 : 8, cancellationToken);
            return Read(buffer.Span[..Math.Min(chunkSize, buffer.Length)]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
