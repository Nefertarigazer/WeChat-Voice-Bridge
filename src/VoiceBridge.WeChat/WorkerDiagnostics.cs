using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace VoiceBridge.WeChat;

/// <summary>
/// The host side of one worker process, as it appears in <c>worker.log</c>.
/// Lines carry a tag instead of the account, the contact or the chat text:
/// <c>W1</c>, <c>W2</c>… is the listening worker of one session, <c>B1</c>,
/// <c>B2</c>… is a browsing worker (contact list, preview). Every line the
/// Worker writes to stderr through <c>worker_log</c> carries the same tag, so
/// one process can be followed through the file.
/// </summary>
internal sealed class WorkerDiagnostics : IDisposable
{
    private static int listening = 1;
    private static int browsing = 1;
    private readonly string kind;
    private readonly string script;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private Process? process;
    private Timer? heartbeat;
    private int ending;
    private int ended;
    private int died;

    private WorkerDiagnostics(string tag, string kind, string script)
    {
        Tag = tag;
        this.kind = kind;
        this.script = script;
    }

    public string Tag { get; }

    /// <summary>What this worker is called in the host's lines: listen or browse.</summary>
    public string Kind => kind;

    /// <summary>
    /// The exit code, as soon as the process has ended. Recorded by the line that
    /// names the death and by the line that names the end of the run, so a report
    /// has it even when the worker had to be stopped.
    /// </summary>
    public int? ExitCode { get; private set; }

    /// <summary>True once the end line for this worker was written.</summary>
    public bool Ended => Volatile.Read(ref ended) != 0;

    public void Attach(Process child, string standing = "none")
    {
        process = child;
        // A crash report in this process then names the Worker it was driving.
        if (Handle is var handle && handle != IntPtr.Zero)
            CrashOnFault.WatchChild(handle, Tag);
        CrashOnFault.NameThread((uint)Environment.CurrentManagedThreadId, Tag);
        Write($"spawn #{Tag} {kind} pid={child.Id} script={script} standing={standing} {DescribeHost()} {DiagnosticLog.Worker.Status}");
        Watch();
    }

    /// <summary>
    /// The host's own heartbeat, every 30 seconds. Without it "worker.log stops,
    /// then the app is gone" cannot be told apart from "the app kept running but
    /// wrote nothing": the last beat gives the moment the host itself died.
    /// </summary>
    private void Watch()
    {
        if (heartbeat is not null)
            return;
        var (count, managed) = CrashOnFault.Threads();
        Write($"beat #{Tag} {kind} host alive threads={count} managed={managed} uptime={clock.Elapsed.TotalSeconds:0.0}s");
        heartbeat = new Timer(_ =>
        {
            try
            {
                var (live, mta) = CrashOnFault.Threads();
                Write($"beat #{Tag} {kind} host alive threads={live} managed={mta} uptime={clock.Elapsed.TotalSeconds:0.0}s");
            }
            catch (Exception)
            {
                // A beat is a convenience; it must never end the session.
            }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>How long this worker has been running, in seconds.</summary>
    public double Uptime => clock.Elapsed.TotalSeconds;

    /// <summary>
    /// True when the worker is over: the host ended it (the exit line is written
    /// there) or its process is no longer running.
    /// </summary>
    public bool IsOver => Volatile.Read(ref ended) != 0 || process is { HasExited: true };

    /// <summary>
    /// The handle a crash report uses to name this worker, so a fault in the host
    /// is reported as "W2 was running" instead of "something crashed".
    /// </summary>
    internal IntPtr Handle
    {
        get
        {
            try
            {
                return process?.SafeHandle.DangerousGetHandle() ?? IntPtr.Zero;
            }
            catch (Exception)
            {
                return IntPtr.Zero;
            }
        }
    }

    /// <summary>True once the line about the death of this worker was written.</summary>
    public bool DeathObserved => Volatile.Read(ref died) != 0;

    /// <summary>
    /// Record that the worker died on its own, by the code of the request that was
    /// in flight (or <c>idle</c>). This is how "the session stops on its own"
    /// becomes a line with an exit code: a crash in native code, a killed process
    /// and a deliberate exit all end the same way, and only the code tells them
    /// apart. Written once; a stop that follows still logs the final exit line.
    /// <paramref name="exit"/> is the code the caller read at the moment it found
    /// the worker gone, which is the only moment some codes can still be read.
    /// </summary>
    public void ObserveDeath(string context, string? exit = null)
    {
        if (Interlocked.Exchange(ref died, 1) != 0)
            return;
        if (exit is null)
        {
            // Read the code as the system keeps it, not as the Process object does:
            // a fault below Python is otherwise taken for a code it made up. A
            // worker still running has no code yet, and asking it for one throws.
            exit = process is { } child
                ? Native(child) ?? (child.HasExited ? $"exit={child.ExitCode}" : "exit=unknown(still-running)")
                : "exit=never-started";
        }
        Remember();
        // The worker's own last words (its traceback or faulthandler dump) are
        // already in the pipe, but the drain may not have written them yet: the
        // line about the death has to follow them, not overtake them. A worker
        // that was killed before it could say anything is not waited for long.
        var code = ExitCode;
        WorkerLog.Flush(TimeSpan.FromSeconds(code is null or 0 or 1 ? 0.2 : 2));
        // A code that came in already formatted ("exit=1") is not wrapped twice.
        var text = exit.StartsWith("exit=", StringComparison.Ordinal) ? exit["exit=".Length..] : exit;
        Write($"died #{Tag} {kind} exit={text} during={context} uptime={clock.Elapsed.TotalSeconds:0.0}s");
    }

    /// <summary>The exit code of this worker, once its process has ended.</summary>
    private void Remember()
    {
        try
        {
            if (process is { HasExited: true } child)
                ExitCode = Read(child) ?? child.ExitCode;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>
    /// Record why the host stopped waiting for this worker, then its exit code.
    /// Safe to call more than once: only the first reason is recorded and the
    /// exit line is written once, even when a stop and a dispose race.
    /// </summary>
    public async Task EndAsync(string reason, bool forced = false)
    {
        Interlocked.Exchange(ref ended, 1);
        if (Interlocked.Exchange(ref ending, 1) != 0)
        {
            if (process is { } other)
            {
                try { await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (Exception error) when (error is TimeoutException or InvalidOperationException) { }
            }
            // The line about the death can arrive after the caller stopped waiting
            // for it: keep its code and its last words before this run is closed.
            Remember();
            WorkerLog.Flush(TimeSpan.FromSeconds(Volatile.Read(ref died) == 0 ? 0.2 : 2));
            return;
        }
        string exit;
        try
        {
            if (process is { } child)
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                // A process that faulted below Python keeps the placeholder code of
                // a torn-down handle in the Process object, and it was that code
                // which the line about the death had to report. The real code is
                // read here, so the two lines of one run agree with each other.
                exit = Native(child) ?? $"exit={child.ExitCode}";
                ExitCode = Read(child);
            }
            else
            {
                exit = "exit=never-started";
            }
        }
        catch (TimeoutException)
        {
            exit = "exit=unknown(wait-timeout)";
        }
        catch (Exception error)
        {
            exit = $"exit=unknown({error.GetType().Name})";
        }
        Remember();
        // A code that was never claimed by ObserveDeath still says the process
        // died on its own rather than being stopped.
        var unclaimed = Volatile.Read(ref died) != 0 || ExitCode is not (null or 0);
        // The worker's last words (its traceback) are already in the pipe, but the
        // drain may not have written them yet: the line that ends its run follows
        // them, never overtakes them.
        WorkerLog.Flush(TimeSpan.FromSeconds(UnknownExit(exit) ? 0.2 : 2));
        Write($"end #{Tag} {kind} reason={reason} exit={ExitText(exit)} uptime={clock.Elapsed.TotalSeconds:0.0}s " +
              $"forced={forced} died={unclaimed.ToString().ToLowerInvariant()}");
        // The run is over once DisposeAsync returns; callers and reports read the
        // file right after, so the end line must not still be sitting in the queue.
        WorkerLog.Flush(TimeSpan.FromSeconds(2));
    }

    /// <summary>The code a line reports, without the prefix the reader adds.</summary>
    private static string ExitText(string exit) =>
        exit.StartsWith("exit=", StringComparison.Ordinal) ? exit["exit=".Length..] : exit;

    /// <summary>
    /// True when <see cref="EndAsync"/> had no code to wait for. Such an exit is
    /// reported, and the line is written at once: a flush in the middle of a dump
    /// that is never coming only delays the line that explains the stop.
    /// </summary>
    public static bool UnknownExit(string exit) =>
        exit.StartsWith("exit=unknown", StringComparison.Ordinal) || exit == "exit=never-started";

    /// <summary>
    /// The code the process ended with, as the system reports it. A run of native
    /// code below Python leaves codes like 0xC0000005, and reading them through
    /// the Process object can hand back 1 for them; this reads the handle once.
    /// </summary>
    public static string? Native(Process child)
    {
        try
        {
            using var handle = OpenProcess(ProcessQueryLimitedInformation, false, child.Id);
            if (!handle.IsInvalid && GetExitCodeProcess(handle, out var code) && code != StillActive)
                return $"exit={ExitOf(code)}";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        return null;
    }
    /// <summary>The code as a number for a report, from the same handle.</summary>
    public static int? Read(Process child)
    {
        var text = Native(child);
        if (text is null)
            return null;
        var value = text["exit=".Length..];
        var slash = value.IndexOf(" / ", StringComparison.Ordinal);
        return int.TryParse(slash < 0 ? value : value[..slash], out var code) ? code : null;
    }

    private static string ExitOf(int code) =>
        $"{code}{(code < 0 ? $" / 0x{unchecked((uint)code):X8}" : "")}";

    private const int ProcessQueryLimitedInformation = 0x1000;

    private const uint StillActive = 259;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int code);

    /// <summary>An unexpected condition that did not end the session.</summary>
    public void Warn(string detail) => Write($"warn #{Tag} {kind} {detail}");

    public void Write(string line) => WorkerLog.Write(line);

    public void Dispose()
    {
        heartbeat?.Dispose();
        heartbeat = null;
        if (Handle is var handle && handle != IntPtr.Zero)
            CrashOnFault.ForgetChild(handle);
        process?.Dispose();
    }

    public static WorkerDiagnostics ForListening(string script) =>
        new("W" + Interlocked.Increment(ref listening), "listen", Path.GetFileName(script));

    public static WorkerDiagnostics ForBrowsing(string script) =>
        new("B" + Interlocked.Increment(ref browsing), "browse", Path.GetFileName(script));

    /// <summary>App version, Python runtime and OS. No account, no path, no chat text.</summary>
    private static string DescribeHost()
    {
        var version = typeof(WorkerDiagnostics).Assembly.GetName().Version?.ToString() ?? "?";
        return $"python={PythonVersion()} host={version} bits={(Environment.Is64BitProcess ? 64 : 32)} " +
               $"os={Environment.OSVersion.Version}";
    }

    private static string PythonVersion()
    {
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "runtime", "python", "python.exe");
            if (File.Exists(executable))
                return FileVersionInfo.GetVersionInfo(executable).FileVersion ?? "bundle";
            return Environment.GetEnvironmentVariable("WVB_PYTHON") is { Length: > 0 } ? "env" : "missing";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }
}
