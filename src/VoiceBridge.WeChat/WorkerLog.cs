using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace VoiceBridge.WeChat;

/// <summary>
/// Keeps the worker's stderr in a local diagnostics file. A Python traceback
/// only carries file names and error messages, never the API key or the chat
/// text, so the file stays free of anything the user does not want stored.
///
/// The host appends its own lines to the same file (spawn, exit code, rejected
/// protocol data, uncapped stderr). Together they tell which process ended the
/// session: a Python traceback means the worker failed, an exit line without a
/// trailing traceback means it was killed or exited on its own.
///
/// Two writers share the file: the drain of one or more workers (on a
/// background thread) and the host's own lines. The file of the running app is
/// never cut under them, because the newest lines are what explains a crash.
/// A test redirects this process's files to a temporary folder with
/// <see cref="Redirect"/>.
/// </summary>
public static class WorkerLog
{
    private static readonly object gate = new();
    private static DiagnosticLog? redirectedWorker;
    private static DiagnosticLog? redirectedApp;
    private static Task? writing = Task.CompletedTask;
    private static long version;
    private static long drainedVersion;
    private static int lines;
    private static int lost;

    public static string FilePath => Writer.FilePath;

    public static DiagnosticLog Writer => Volatile.Read(ref redirectedWorker) ?? DiagnosticLog.Worker;

    public static DiagnosticLog AppWriter => Volatile.Read(ref redirectedApp) ?? DiagnosticLog.App;

    /// <summary>Lines of worker stderr taken from the pipes since this process started.</summary>
    public static int Lines => Volatile.Read(ref lines);

    /// <summary>Lines of worker stderr that could not be written since the last drain started.</summary>
    public static int LostLines => Volatile.Read(ref lost);

    /// <summary>
    /// Send this process's diagnostics to <paramref name="directory"/> (a test is
    /// the only caller). Null restores the user's folder.
    /// </summary>
    public static void Redirect(string? directory)
    {
        lock (gate)
        {
            if (directory is null)
            {
                Volatile.Write(ref redirectedWorker, null);
                Volatile.Write(ref redirectedApp, null);
                return;
            }
            Directory.CreateDirectory(directory);
            Volatile.Write(ref redirectedWorker, new DiagnosticLog(Path.Combine(directory, "worker.log")));
            Volatile.Write(ref redirectedApp, new DiagnosticLog(Path.Combine(directory, "app.log")));
        }
    }

    internal static Task DrainAsync(StreamReader reader) => Task.Run(() => DrainCoreAsync(reader));
    /// <summary>
    /// Drain the stderr of a worker up to its close, then write the line that says
    /// so, after every line before it. That is what makes "the file simply stops
    /// here" a finding instead of a guess: after this line, anything missing was
    /// never written, neither by the host nor by the Worker.
    /// </summary>
    public static Task DrainAsync(StreamReader reader, string? tag = null, string? kind = null,
        Action<string>? echo = null) => Task.Run(async () =>
    {
        await DrainCoreAsync(reader, echo).ConfigureAwait(false);
        if (tag is { } name)
            await Enqueue($"drained #{name} {kind ?? ""} stderr=closed", count: false).ConfigureAwait(false);
    });

    /// <summary>A line about the host side of one worker: never chat text, never a key.</summary>
    public static Task WriteAsync(string line) => Enqueue(line, count: false);

    /// <summary>Fire-and-forget, for a caller that must not wait.</summary>
    public static void Write(string line) => _ = Enqueue(line, count: true);

    /// <summary>
    /// Write one line and wait for it, for the line that explains how a worker
    /// ended. Returns false when the line could not be written.
    /// </summary>
    public static bool WriteNow(string line)
    {
        try
        {
            Enqueue(line, count: true).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Wait until every line taken from a worker's pipe is on disk, so the next
    /// line (the exit line) follows the traceback that explains the death.
    /// Gives up after <paramref name="timeout"/> and returns false.
    /// </summary>
    public static bool Flush(TimeSpan timeout)
    {
        Task pending;
        long target;
        lock (gate)
        {
            target = version;
            pending = writing ?? Task.CompletedTask;
        }
        try
        {
            return pending.Wait(timeout) && Volatile.Read(ref drainedVersion) >= target;
        }
        catch (AggregateException)
        {
            // A failed write was counted; the caller still gets to add its line.
            return false;
        }
    }

    /// <summary>
    /// Lines are written one at a time in the order they were produced: two
    /// FileStream appends would otherwise interleave a traceback with the exit
    /// line. The queue is one task, so the caller's thread only waits for it.
    /// </summary>
    private static Task Enqueue(string line, bool count)
    {
        if (string.IsNullOrWhiteSpace(line))
            return Task.CompletedTask;
        lock (gate)
        {
            var previous = writing ?? Task.CompletedTask;
            writing = Task.Run(() =>
            {
                try
                {
                    previous.GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // The failed line was counted when it failed.
                }
                if (!Writer.Write(line))
                    Interlocked.Increment(ref lost);
                if (count)
                    Interlocked.Increment(ref lines);
                Volatile.Write(ref drainedVersion, Interlocked.Increment(ref version));
            });
            return writing;
        }
    }

    private static async Task DrainCoreAsync(StreamReader reader, Action<string>? echo = null)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                echo?.Invoke(line);
                await Enqueue(line, count: true).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // The pipe closed with the worker.
        }
        catch (ObjectDisposedException)
        {
            // The reader was disposed while the worker was stopping.
        }
    }
}
