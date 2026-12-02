using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VoiceBridge.Audio;

internal sealed class WasapiPlayback : IDisposable
{
    private readonly EventWaitHandle ready = new(false, EventResetMode.ManualReset);
    private readonly EventWaitHandle space = new(false, EventResetMode.AutoReset);
    private readonly EventWaitHandle done = new(false, EventResetMode.ManualReset);
    private readonly WasapiInterop.EngineHandle engine;
    private readonly int frameBytes;

    public WasapiPlayback(int sampleRate, int channels, string device, float volume, bool recoverInitial)
    {
        frameBytes = channels * sizeof(short);
        try
        {
            Marshal.ThrowExceptionForHR(WasapiInterop.Create(sampleRate, channels, device, volume, recoverInitial ? 1 : 0,
                ready.SafeWaitHandle, space.SafeWaitHandle, done.SafeWaitHandle, out engine));
            Finished = WaitAsync(done, CancellationToken.None);
        }
        catch
        {
            engine?.Dispose();
            done.Dispose();
            space.Dispose();
            ready.Dispose();
            throw;
        }
    }

    public Task Finished { get; }
    public async Task WaitReadyAsync(CancellationToken token)
    {
        await WaitAsync(ready, token).ConfigureAwait(false);
        Marshal.ThrowExceptionForHR(WasapiInterop.ReadyStatus(engine));
    }

    public void CheckResult() => Marshal.ThrowExceptionForHR(WasapiInterop.Result(engine));
    public void Start() => WasapiInterop.Start(engine);
    public void RequestStop() => WasapiInterop.Stop(engine);
    public void Complete() => WasapiInterop.Complete(engine);
    public void SetVolume(float volume) => WasapiInterop.SetVolume(engine, volume);
    public void SelectDevice(string id) => Marshal.ThrowExceptionForHR(WasapiInterop.SelectDevice(engine, id));
    public Task WaitForSpaceAsync(CancellationToken token) => WaitAsync(space, token);

    // Pin caller-owned memory only across this bounded copy. A full ring writes
    // a prefix of the span and lets the producer wait outside the render thread.
    public unsafe int Write(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* address = bytes)
            return (int)WasapiInterop.Write(engine, address, (uint)(bytes.Length / frameBytes)) * frameBytes;
    }

    private static async Task WaitAsync(EventWaitHandle signal, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (signal.WaitOne(0)) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(signal,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
            completion, Timeout.Infinite, executeOnlyOnce: true);
        try { await completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally { wait.Unregister(null); }
    }

    public void Dispose()
    {
        engine.Dispose();
        done.Dispose();
        space.Dispose();
        ready.Dispose();
    }
}

internal static class WasapiInterop
{
    private const string Dll = "AudioEngine.dll";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory;
    private const CallingConvention Convention = CallingConvention.Cdecl;

    internal sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private EngineHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle()
        {
            Destroy(handle);
            return true;
        }
    }

    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_create", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = Convention)]
    internal static extern int Create(int rate, int channels, string device, float volume, int recoverInitial, SafeWaitHandle ready,
        SafeWaitHandle space, SafeWaitHandle done, out EngineHandle engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_destroy", ExactSpelling = true, CallingConvention = Convention)]
    private static extern void Destroy(nint engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_ready_status", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern int ReadyStatus(EngineHandle engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_result", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern int Result(EngineHandle engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_start", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern void Start(EngineHandle engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_stop", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern void Stop(EngineHandle engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_complete", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern void Complete(EngineHandle engine);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_volume", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern void SetVolume(EngineHandle engine, float volume);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_device", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = Convention)]
    internal static extern int SelectDevice(EngineHandle engine, string device);
    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Dll, EntryPoint = "ae_write", ExactSpelling = true, CallingConvention = Convention)]
    internal static extern unsafe uint Write(EngineHandle engine, byte* pcm, uint frames);
}
