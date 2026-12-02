using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace VoiceBridge.AudioBenchmark;

public sealed class ProcessLoopback : IDisposable
{
    private const int Rate = 44100;
    private const int Channels = 2;
    private readonly AudioClient client;
    private readonly EventWaitHandle ready = new(false, EventResetMode.AutoReset);

    private ProcessLoopback(AudioClient client)
    {
        this.client = client;
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback |
            AudioClientStreamFlags.EventCallback, 0, 0, new WaveFormat(Rate, 16, Channels), Guid.Empty);
        client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
        client.Start();
    }

    public static async Task<ProcessLoopback> OpenAsync()
    {
        var callback = new ActivationCallback();
        var parameters = new ActivationParameters(1, Environment.ProcessId, 0);
        StartActivation(parameters, callback, out var operation);
        try
        {
            var audioClient = new AudioClient(await callback.Result.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            try { return new ProcessLoopback(audioClient); }
            catch { audioClient.Dispose(); throw; }
        }
        finally { GC.KeepAlive(operation); }
    }

    private static unsafe void StartActivation(ActivationParameters parameters, ActivationCallback callback,
        out IActivationOperation operation)
    {
        var variant = new PropertyVariant { Type = 65, Size = sizeof(ActivationParameters), Data = (nint)(&parameters) };
        var iid = typeof(IAudioClient).GUID;
        Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(
            @"VAD\Process_Loopback", ref iid, ref variant, callback, out operation));
    }

    public unsafe double? FirstOutput(CancellationToken token)
    {
        var waits = new WaitHandle[] { token.WaitHandle, ready };
        using var capture = client.AudioCaptureClient;
        while (WaitHandle.WaitAny(waits) == 1)
        {
            while (capture.GetNextPacketSize() > 0)
            {
                var data = capture.GetBuffer(out var frames, out var flags, out _, out var qpc);
                try
                {
                    const AudioClientBufferFlags skip = AudioClientBufferFlags.Silent | AudioClientBufferFlags.TimestampError;
                    if ((flags & skip) != 0) continue;
                    var samples = new ReadOnlySpan<short>((void*)data, frames * Channels);
                    for (var i = 0; i < samples.Length; i++)
                        if (Math.Abs((int)samples[i]) >= 16)
                            return qpc / 10_000.0 + (i / Channels) * (1000.0 / Rate);
                }
                finally { capture.ReleaseBuffer(frames); }
            }
        }
        return null;
    }

    public void Dispose()
    {
        try { client.Stop(); }
        finally { client.Dispose(); ready.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ActivationParameters(int Type, int ProcessId, int Mode);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyVariant
    {
        [FieldOffset(0)] public ushort Type; // VT_BLOB
        [FieldOffset(8)] public int Size;
        [FieldOffset(16)] public nint Data;
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivationOperation
    {
        [PreserveSig]
        int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object audio);
    }

    [ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivationCallback
    {
        [PreserveSig]
        int ActivateCompleted(IActivationOperation operation);
    }

    [ComVisible(true), Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class ActivationCallback : IActivationCallback, IAgileObject
    {
        public TaskCompletionSource<IAudioClient> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActivateCompleted(IActivationOperation operation)
        {
            try
            {
                Marshal.ThrowExceptionForHR(operation.GetActivateResult(out var result, out var audio));
                Marshal.ThrowExceptionForHR(result);
                Result.TrySetResult((IAudioClient)audio);
            }
            catch (Exception exception) { Result.TrySetException(exception); }
            return 0;
        }
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(string path, ref Guid iid, ref PropertyVariant parameters,
        IActivationCallback callback, out IActivationOperation operation);
}
