using System.Collections.Concurrent;
using System.Threading.Channels;
using VoiceBridge.Core;
using VoiceBridge.WeChat;

namespace VoiceBridge.Tests;

internal sealed class ProbeSource : IMessageSource
{
    private readonly Channel<ChatMessage> inbox = Channel.CreateUnbounded<ChatMessage>();
    public TaskCompletionSource Entered { get; } = NewSignal();
    public TaskCompletionSource Ready { get; } = NewSignal();
    public TaskCompletionSource Stopped { get; } = NewSignal();
    public Func<ChatMessage, Admission>? LateDelivery { get; private set; }
    public SessionStamp Stamp { get; private set; }

    public async Task PrepareAsync(SessionStamp stamp, Target target, CancellationToken token)
    {
        Stamp = stamp;
        Entered.SetResult();
        await Ready.Task.WaitAsync(token);
    }

    public async Task RunAsync(Func<ChatMessage, Admission> admit, CancellationToken token)
    {
        LateDelivery = admit;
        await foreach (var message in inbox.Reader.ReadAllAsync(token))
            admit(message);
    }

    public void Send(ChatMessage message) => inbox.Writer.TryWrite(message);
    public ValueTask DisposeAsync() { Stopped.TrySetResult(); return ValueTask.CompletedTask; }
    public static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class ProbeSpeech(Func<string, CancellationToken, Task<AudioData>>? synthesize = null) : ISpeech
{
    public ConcurrentQueue<string> Calls { get; } = new();

    public async Task<AudioData> SynthesizeAsync(string text, Action firstAudio, CancellationToken token)
    {
        Calls.Enqueue(text);
        var audio = synthesize == null ? new AudioData([]) : await synthesize(text, token);
        firstAudio();
        return audio;
    }
}

internal sealed class ProbePlayer(bool block = false) : IPlayer
{
    public int Played;
    public int Stopped;
    public TaskCompletionSource Playing { get; } = ProbeSource.NewSignal();

    public async Task PlayAsync(AudioData audio, Func<Action, bool> startIfCurrent, CancellationToken token)
    {
        if (!startIfCurrent(() =>
        {
            Interlocked.Increment(ref Played);
            Playing.TrySetResult();
        }))
            return;
        if (block)
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    public void Stop() => Interlocked.Increment(ref Stopped);
}

internal static class TestSupport
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    public static Target DemoTarget => PythonFixtureSource.DemoTarget;

    public static ChatMessage Message(string id, string text = "哈哈哈") =>
        new(id, DemoTarget.AccountId, DemoTarget.ConversationId, Direction.Incoming, true, text, 10);

    static TestSupport()
    {
        // The tests start workers for real, and their stderr would otherwise be
        // appended to the user's own worker.log, where it looks like a crash of
        // the running app. A folder of this run keeps them apart from the user's
        // file, and the file is emptied once before the first test writes to it.
        _ = DirectoryPath;
    }

    /// <summary>
    /// Point this process's diagnostics at the folder of this run, and empty the
    /// files once. Every test class that starts a worker or reads worker.log
    /// calls this, so none of them writes to the folder of the running app.
    /// </summary>
    public static void UseTestFolder() => _ = DirectoryPath;

    private static string DirectoryPath => directory ??= Prepare();

    private static string? directory;

    private static string Prepare()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"wvb-tests-{Environment.ProcessId}");
        WorkerLog.Redirect(folder);
        try { File.Delete(WorkerLog.FilePath); } catch (Exception) { }
        try { File.Delete(DiagnosticLog.AppPath); } catch (Exception) { }
        return folder;
    }

    /// <summary>
    /// Wait until all <paramref name="fragments"/> are in the newest part of
    /// worker.log: the file is written from a queue in the background, and a
    /// line can be split over two appends.
    /// </summary>
    public static Task UntilLogContains(params string[] fragments) =>
        Until(() =>
        {
            var text = ReadLog();
            return fragments.All(text.Contains);
        });

    public static string ReadLog()
    {
        try
        {
            using var stream = new FileStream(WorkerLog.FilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static async Task Until(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(Limit);
        try
        {
            while (!predicate())
                await Task.Delay(10, deadline.Token);
        }
        catch (OperationCanceledException)
        {
            // The log of the run says what was there instead of what was awaited.
            throw new TimeoutException($"a line did not appear within {Limit}: {ReadLog()}");
        }
    }

    public static PythonFixtureSource Fixture(WatchOptions? options = null, string script = "worker/main.py") =>
        new(options ?? WatchOptions.Default, PythonFixtureSource.ResolvePython(), Path.Combine(AppContext.BaseDirectory, script));
}
