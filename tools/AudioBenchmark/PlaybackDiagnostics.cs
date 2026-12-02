using System.Buffers.Binary;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using VoiceBridge.Audio;
using VoiceBridge.Core;

namespace VoiceBridge.AudioBenchmark;

internal static class PlaybackDiagnostics
{
    private const int CaptureRate = 44100;
    private const int ToneHz = 490;

    public static async Task RunAsync(string? check, string? endpointName)
    {
        if (!WindowsPlayer.UseNativeBackend) throw new InvalidOperationException("Select the native backend for diagnostics.");
        if (check is null or "fade") await FadeAsync(endpointName);
        if (check is null or "route") await RouteAsync();
        if (check is null or "resources") await ResourcesAsync();
    }

    private static async Task FadeAsync(string? endpointName)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = FindIdleEndpoint(enumerator, endpointName)
            ?? throw new InvalidOperationException("No matching idle endpoint for the dedicated tone.");
        using var capture = ProcessLoopback.OpenIdleEndpoint(device);
        using var captureStop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var waveform = Task.Run(() => capture.ReadWaveform(captureStop.Token));
        using var playbackStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = new WindowsPlayer(device.ID, 0.06f);
        var playback = player.PlayAsync(Tone(2000), start =>
        {
            start();
            submitted.TrySetResult();
            return true;
        }, playbackStop.Token);
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await Task.Delay(300);
        var cancelledAt = Stopwatch.GetTimestamp();
        playbackStop.Cancel();
        try
        {
            await playback.WaitAsync(TimeSpan.FromSeconds(1));
            throw new InvalidOperationException("Cancellation did not stop playback.");
        }
        catch (OperationCanceledException) when (playbackStop.IsCancellationRequested) { }
        var elapsed = Stopwatch.GetElapsedTime(cancelledAt);
        await Task.Delay(230);
        captureStop.Cancel();
        var trace = await waveform;
        var samples = trace.Samples.ToArray();
        var lastAfterCancel = trace.LastTime - cancelledAt * (1000.0 / Stopwatch.Frequency);
        var last = Array.FindLastIndex(samples, value => Math.Abs((int)value) > 16);
        if (last < CaptureRate / 5) throw new InvalidOperationException("Missing steady-state tone or fade.");
        var cycle = CaptureRate / ToneHz;
        var steady = Peak(samples, last - 12 * cycle, 4 * cycle);
        int? firstLow = null;
        var firstHigh = last;
        for (var position = last; position >= last - 10 * cycle; position -= cycle)
        {
            var peak = Peak(samples, position - cycle + 1, cycle);
            if (peak >= 0.2 * steady) firstLow ??= position;
            if (peak >= 0.8 * steady) { firstHigh = position; break; }
        }
        var transition = ((firstLow ?? last) - firstHigh) * 1000.0 / CaptureRate;
        var tailJump = 0;
        var jumpOffset = 0;
        for (var i = last - 10 * cycle; i <= Math.Min(last + cycle, samples.Length - 1); i++)
        {
            var step = Math.Abs(samples[i] - samples[i - 1]);
            if (step <= tailJump) continue;
            tailJump = step;
            jumpOffset = i - last;
        }
        Console.WriteLine(FormattableString.Invariant(
            $"fade {device.FriendlyName}: 80–20% {transition:F2} ms, peak {steady}, max adjacent tail step {tailJump} at {jumpOffset} frames relative to tail, cancel/drain {elapsed.TotalMilliseconds:F2} ms, last sample after cancellation {lastAfterCancel:F2} ms"));
        // A 15 ms cosine has a 6.14 ms 80–20% transition. Allow cycle-sized
        // quantization at both edges and Windows' endpoint resampling.
        if (transition is < 3.5 or > 10.5 || tailJump > steady * 0.20 || elapsed > TimeSpan.FromMilliseconds(150))
        {
            var peaks = Enumerable.Range(0, 12).Reverse().Select(i => Peak(samples, last - i * cycle - cycle + 1, cycle));
            Console.WriteLine($"fade tail period peaks: {string.Join(", ", peaks)}");
            throw new InvalidOperationException("Fade output has an unexpected envelope or abrupt discontinuity.");
        }
    }

    private static MMDevice? FindIdleEndpoint(MMDeviceEnumerator enumerator, string? endpointName)
    {
        using var system = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var candidates = WindowsPlayer.Devices().Where(device => device.Id.Length > 0 &&
            (endpointName is null || device.Name.Equals(endpointName, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(device => device.Id == system.ID);
        foreach (var candidate in candidates)
        {
            var device = enumerator.GetDevice(candidate.Id);
            var sessions = device.AudioSessionManager.Sessions;
            var active = false;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                active |= session.State == AudioSessionState.AudioSessionStateActive;
            }
            if (!active) return device;
            device.Dispose();
        }
        return null;
    }

    private static int Peak(short[] samples, int offset, int count)
    {
        var peak = 0;
        foreach (var sample in samples.AsSpan(offset, count)) peak = Math.Max(peak, Math.Abs((int)sample));
        return peak;
    }

    private static async Task RouteAsync()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var system = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var candidate = WindowsPlayer.Devices().FirstOrDefault(device => device.Id.Length > 0 && device.Id != system.ID);
        if (candidate is null) { Console.WriteLine("route: no second active endpoint"); return; }
        using var alternate = enumerator.GetDevice(candidate.Id);
        var player = new WindowsPlayer(system.ID, 0f);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var play = player.PlayAsync(Tone(4000), Start, deadline.Token);
        await WaitForSessionAsync(system, deadline.Token);
        player.SelectDevice(candidate.Id);
        await WaitForSessionAsync(alternate, deadline.Token);
        player.SelectDevice("{diagnostic-missing-endpoint}");
        await WaitForSessionAsync(system, deadline.Token);
        await play;
        Console.WriteLine($"route: active session moved {system.FriendlyName} -> {alternate.FriendlyName} -> default after missing endpoint");
    }

    private static async Task WaitForSessionAsync(MMDevice device, CancellationToken token)
    {
        var limit = Stopwatch.StartNew();
        var manager = device.AudioSessionManager;
        while (limit.Elapsed < TimeSpan.FromSeconds(2))
        {
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                if (session.GetProcessID == Environment.ProcessId && session.State == AudioSessionState.AudioSessionStateActive)
                    return;
            }
            await Task.Delay(20, token);
        }
        throw new InvalidOperationException($"No active benchmark audio session on {device.FriendlyName}.");
    }

    private static async Task ResourcesAsync()
    {
        var player = new WindowsPlayer("", 0f);
        var tone = Tone(75);
        using var process = Process.GetCurrentProcess();
        var priorHandles = 0;
        var priorPrivate = 0L;
        for (var i = 1; i <= 120; i++)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await player.PlayAsync(tone, Start, deadline.Token);
            if (i is not (20 or 60 or 120)) continue;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(150);
            process.Refresh();
            Console.WriteLine($"resources: cycle {i}, handles {process.HandleCount}, threads {process.Threads.Count}, private bytes {process.PrivateMemorySize64}");
            if (i == 120 && (process.HandleCount > priorHandles + 8 || process.PrivateMemorySize64 > priorPrivate + 2_097_152))
                throw new InvalidOperationException("Resources grew after warmup; inspect the repeated playback results.");
            priorHandles = process.HandleCount;
            priorPrivate = process.PrivateMemorySize64;
        }
    }

    private static AudioData Tone(int milliseconds)
    {
        var count = AudioData.PcmSampleRate * milliseconds / 1000;
        var samples = new byte[count * sizeof(short)];
        for (var i = 0; i < count; i++)
        {
            var sample = (short)(12000 * Math.Sin(2 * Math.PI * ToneHz * i / AudioData.PcmSampleRate));
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i * 2), sample);
        }
        return new([], Pcm: async (push, token) => await push(samples, token));
    }

    private static bool Start(Action play) { play(); return true; }
}
