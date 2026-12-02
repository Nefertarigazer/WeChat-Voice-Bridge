using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using NAudio.Wave;
using VoiceBridge.Audio;
using VoiceBridge.AudioBenchmark;
using VoiceBridge.Core;
using VoiceBridge.FishAudio;

if (args.Length < 4 || !int.TryParse(args[3], out var trials) || trials < 1)
    throw new ArgumentException("Usage: AudioBenchmark voice.wav voice.mp3 text.txt trials [cpu]");

var wave = File.ReadAllBytes(args[0]);
var text = File.ReadAllText(args[2]).Trim();
using var waveReader = new WaveFileReader(new MemoryStream(wave));
if (waveReader.WaveFormat.SampleRate != AudioData.PcmSampleRate ||
    waveReader.WaveFormat is not { Channels: 1, BitsPerSample: 16, Encoding: WaveFormatEncoding.Pcm })
    throw new ArgumentException("Expected mono PCM16 24 kHz WAV.");
var pcm = new byte[waveReader.Length];
waveReader.ReadExactly(pcm);

const float volume = 0.12f;
var player = new WindowsPlayer("", volume);
player.Validate();
var settings = new SpeechProviderProfile { Id = "benchmark", Kind = SpeechProviderKind.Fish, Model = FishSpeech.Model };
var voice = new VoiceProfile { ProviderId = settings.Id, VoiceId = "benchmark_voice" };
var fixture = new ScheduledSpeechResponse(File.ReadAllBytes(args[1]), pcm, text);
using var factory = new SpeechProviderFactory(fixture, streamPcm: WindowsPlayer.UseNativeBackend);
var speech = factory.Create(settings, voice, () => "fixture-credential");
var cpu = args.Length > 4 && args[4] == "cpu";
Console.WriteLine("trial,format,first_response_ms,submit_ms,loopback_ttfa_ms,elapsed_ms,process_cpu_ms,handles,private_bytes");
using var process = Process.GetCurrentProcess();
for (var i = 0; i <= trials; i++)
{
    using var capture = cpu ? null : await ProcessLoopback.OpenAsync();
    using var captureDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var captureTask = capture is null ? Task.FromResult<double?>(null)
        : Task.Run(() => capture.FirstOutput(captureDeadline.Token));
    using var playbackDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = playbackDeadline.Token;
    process.Refresh();
    var cpuAtStart = process.TotalProcessorTime;
    var start = Stopwatch.GetTimestamp();
    var firstResponse = double.NaN;
    var audio = cpu ? new AudioData(wave, IsWave: true)
        : await speech.SynthesizeAsync(text, () => firstResponse = Elapsed(), token);
    var submit = double.NaN;
    await player.PlayAsync(audio, play =>
    {
        play();
        submit = Elapsed();
        return true;
    }, token);
    var elapsed = Elapsed();
    process.Refresh();
    var cpuTime = (process.TotalProcessorTime - cpuAtStart).TotalMilliseconds;
    await Task.Delay(50);
    await captureDeadline.CancelAsync();
    var firstOutput = await captureTask;
    var ttfa = firstOutput - (start * (1000.0 / Stopwatch.Frequency));
    if (!cpu && (ttfa is null || ttfa < 0))
        throw new InvalidOperationException("No non-silent sample from the benchmark process was captured.");
    process.Refresh();
    Console.WriteLine(FormattableString.Invariant(
        $"{i},{(cpu ? "wav" : fixture.Format)},{firstResponse:F3},{submit:F3},{ttfa:F3},{elapsed:F3},{cpuTime:F3},{process.HandleCount},{process.PrivateMemorySize64}"));

    double Elapsed() => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}

internal sealed class ScheduledSpeechResponse(byte[] mp3, byte[] pcm, string text) : HttpMessageHandler
{
    public string Format { get; private set; } = "";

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
            Content = new StreamContent(new ScheduledStream(body, (body.Length + chunkCount - 1) / chunkCount))
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(Format == "pcm" ? "audio/pcm" : "audio/mpeg");
        response.Content.Headers.ContentLength = body.Length;
        return response;
    }

    private sealed class ScheduledStream(byte[] bytes, int chunkSize) : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length) return 0;
            await Task.Delay(Position == 0 ? 100 : 8, cancellationToken);
            return Read(buffer.Span[..Math.Min(chunkSize, buffer.Length)]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
