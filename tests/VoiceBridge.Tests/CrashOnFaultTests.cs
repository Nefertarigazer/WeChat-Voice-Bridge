using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VoiceBridge.Core;
using VoiceBridge.WeChat;
using Xunit;

namespace VoiceBridge.Tests;

/// <summary>
/// A fault that no exception describes ends a worker with nothing on stderr when
/// no console is attached: the window only showed "消息 Worker 已退出" and the
/// exit code went away with the process. These probes die on purpose, so the
/// host has to keep the code in <c>worker.log</c>, and the Python diagnostics
/// have to keep the stack of every thread.
/// </summary>
public sealed class CrashOnFaultTests
{

    [Fact]
    public void Every_known_fault_has_a_name()
    {
        Assert.Contains("访问冲突", CrashOnFault.Code(unchecked((int)0xC0000005)));
        Assert.Contains("栈溢出", CrashOnFault.Code(unchecked((int)0xC00000FD)));
        Assert.Contains("堆损坏", CrashOnFault.Code(unchecked((int)0xC0000374)));
        Assert.Contains("未处理的 .NET 异常", CrashOnFault.Code(unchecked((int)0xE0434352)));
        Assert.Contains("未处理的进程异常", CrashOnFault.Code(0x12345678));
    }

    [Fact]
    public void Describe_names_the_code_and_the_address()
    {
        var line = CrashOnFault.Describe(unchecked((int)0xC0000005), 0x7FF6_1234_5678);
        Assert.StartsWith(CrashOnFault.Marker, line);
        Assert.Contains("0xC0000005", line);
        Assert.Contains("0x7FF612345678", line);
    }

    [Fact]
    public void The_line_for_a_process_that_ended_without_an_exception_says_so()
    {
        var line = CrashOnFault.LastLine(4242);
        Assert.StartsWith(CrashOnFault.Marker, line);
        Assert.Contains("4242", line);
        // The reader has to know the newest lines are the clue, not a missing one.
        Assert.Contains("之前的日志", line);
    }

    [Fact]
    public async Task A_report_names_the_worker_that_was_running()
    {
        // The filter names a Worker by the processes the host kept open, without
        // the account, the contact or the chat text. Other tests run in parallel
        // and may be holding workers of their own, so only this probe is looked for.
        Assert.Equal("unknown", CrashOnFault.DescribeThread(0));
        using var probe = await Launch("exit");
        var handle = probe.Process.SafeHandle.DangerousGetHandle();
        CrashOnFault.WatchChild(handle, "W98");
        try
        {
            Assert.Contains("W98", CrashOnFault.RunningChildren().Split('|'));
        }
        finally
        {
            CrashOnFault.ForgetChild(handle);
        }
        Assert.DoesNotContain("W98", CrashOnFault.RunningChildren().Split('|'));
        // A thread that serves no worker is named as such, never by guesswork.
        Assert.Equal("unknown", CrashOnFault.DescribeThread(0));
    }

    /// <summary>
    /// The line the window is missing today: which process died, during which
    /// request, with which code. The writer shares the app's file and format.
    /// </summary>
    [Fact]
    public async Task A_worker_that_dies_is_written_with_its_code_and_stage()
    {
        using var probe = await Launch("segv");
        var diagnostics = WorkerDiagnostics.ForListening("crash_worker.py");
        diagnostics.Attach(probe.Process, "none");
        try
        {
            // The launcher reads the probe to its end, so its code is there to be
            // read at the moment the caller finds it gone, like the host's own
            // launcher does.
            await probe.StderrAsync();
            var code = probe.ExitCode;
            // The probe raises the OSError a native fault becomes when Python can
            // still speak, so it ends with 1; a fault below Python would leave
            // 0xC0000005 (or 3 once faulthandler has reported it). What matters
            // here is that the code the process really ended with is the one the
            // line reports.
            Assert.Contains(code, new[] { 1, 3, unchecked((int)0xC0000005) });
            diagnostics.ObserveDeath("probe:query", $"exit={code}");
            await diagnostics.EndAsync("probe");
            // A fault in native code ends the process with 0xC0000005, or with 3
            // once Python's own handler has reported it first.
            Assert.NotNull(diagnostics.ExitCode);
            Assert.Equal(code, diagnostics.ExitCode!.Value);
        }
        finally
        {
            diagnostics.Dispose();
        }
        // The writer queues every line in the background; wait for the queue
        // before asking the file, so a line that exists is on disk.
        Assert.True(WorkerLog.Flush(TimeSpan.FromSeconds(5)), "the lines never reached the file");
        await TestSupport.UntilLogContains($"died #{diagnostics.Tag}", "exit=", "during=probe:query", "uptime=");
        // Ending the worker is a line of its own, whether or not it died first.
        await TestSupport.UntilLogContains($"end #{diagnostics.Tag}", "reason=probe", "died=true");
    }

    /// <summary>
    /// A dead process cannot be pinned: the start must still happen (the exit
    /// code is read from a dead process just fine) and the spawn line must say
    /// that the pin failed instead of throwing before the worker is watched.
    /// </summary>
    [Fact]
    public async Task Pinning_a_process_that_already_ended_is_reported_not_thrown()
    {
        // Waits for the end by itself, so the exit code is read while it is there.
        using var probe = await Launch("exit", waitForDeath: false);
        Assert.True(probe.Process.WaitForExit(30_000));
        var standing = WorkerPin.Pin(probe.Process);
        // A test runner may already sit in a job that forbids nesting (error 5),
        // which is why the outcome is reported on the spawn line rather than thrown.
        if (standing != "job")
            Assert.StartsWith("failed(", standing);
        Assert.Equal(7, probe.Process.ExitCode);
    }

    /// <summary>
    /// A fault below Python: no exception reaches a hook, so faulthandler has to
    /// write the stack of every thread before the process ends with its code.
    /// </summary>
    [Fact]
    public async Task A_native_fault_leaves_the_stack_of_the_faulted_thread()
    {
        var probe = await Launch("crash");
        Assert.Contains("phase=start", probe.Stderr);
        Assert.Contains("phase=query", probe.Stderr);
        Assert.Contains("Fatal Python error: Segmentation fault", probe.Stderr);
        Assert.Contains("Current thread 0x", probe.Stderr);
        // The frames name what was running, which is the part that finds the fault.
        Assert.Contains("faulthandler_segv", probe.Stderr);
        Assert.Equal(3, probe.ExitCode);
    }

    /// <summary>
    /// The same fault out of the main thread is the case nothing can report: no
    /// stack, no exception, no last line. Only the host can say what happened.
    /// </summary>
    [Fact]
    public async Task A_fault_out_of_the_main_thread_leaves_no_line_at_all()
    {
        var probe = await Launch("thread");
        Assert.Contains("phase=query", probe.Stderr);
        Assert.DoesNotContain("Traceback", probe.Stderr);
        Assert.Equal(3, probe.ExitCode);
    }

    /// <summary>An exception the hook does not special-case keeps its own type.</summary>
    [Fact]
    public async Task An_unexpected_exception_is_named_with_its_type()
    {
        var probe = await Launch("http");
        Assert.Contains("unhandled main-thread HTTPException", probe.Stderr);
        Assert.Contains("http_error", probe.Stderr);
        Assert.Contains("phase=query", probe.Stderr);
    }

    /// <summary>
    /// A Python exception on a helper thread does not end the process: the Worker
    /// stays alive with one thread gone, which is a hang the watchdog has to name.
    /// The host then stops waiting, and the file has to say why.
    /// </summary>
    [Fact]
    public async Task An_exception_on_another_thread_is_named_before_the_watchdog_ends_it()
    {
        var probe = await Launch("thread-exception", waitForDeath: false);
        try
        {
            // The helper's exception reaches the hook, not the console. The
            // shipped watchdog waits 45 s before it dumps and ends the process,
            // so the wait has to outlast it.
            var deadline = Stopwatch.StartNew();
            while (!probe.Process.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(75))
                await Task.Delay(50);
            Assert.True(probe.Process.HasExited, "the watchdog did not end the stuck probe");
        }
        finally
        {
            probe.Kill();
        }
        var stderr = await probe.StderrAsync();
        Assert.Contains("unhandled thread", stderr);
        Assert.Contains("ZeroDivisionError", stderr);
        Assert.Contains("phase=query", stderr);
        // faulthandler's timer dumped every thread before the process ended.
        Assert.Contains("Thread 0x", stderr);
    }

    /// <summary>
    /// Runs the probe with the host's environment, asks it one question and waits
    /// for it to die. The caller keeps the process until it is disposed.
    /// </summary>
    private static async Task<Probe> Launch(string mode, bool waitForDeath = true)
    {
        // The probe's lines go through this process's writer, which the tests
        // point at a folder of their own; touching TestSupport does that.
        TestSupport.UseTestFolder();
        var info = new ProcessStartInfo(PythonFixtureSource.ResolvePython())
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-I", "-B", "-u", Script(), "--fixture", Path.GetTempPath() })
            info.ArgumentList.Add(arg);
        // Python started with -I ignores PYTHONPATH, and a script does not have its
        // own folder on the path either: the probe finds worker_log.py by this one.
        info.Environment["PYTHONPATH"] = Path.Combine(AppContext.BaseDirectory, "worker");
        info.Environment["WVB_CRASH_MODE"] = mode;
        info.Environment["WVB_WORKER_TAG"] = "C1";
        var child = Process.Start(info) ?? throw new InvalidOperationException("the probe did not start");
        // The probe answers nothing: it dies on the request it is given.
        await child.StandardInput.WriteLineAsync("{\"type\":\"query\"}");
        await child.StandardInput.FlushAsync();
        // The probe speaks on stderr, which the host keeps in worker.log: it goes
        // through the same writer here, so the lines about its death are in the
        // file the tests read, and are handed back as text as well.
        var heard = new System.Text.StringBuilder();
        string Heard()
        {
            lock (heard) return heard.ToString();
        }
        var drained = WorkerLog.DrainAsync(child.StandardError, "C1", "listen", line =>
        {
            lock (heard) heard.Append(line).Append('\n');
        });
        if (!waitForDeath)
            return new Probe(child, ((Func<Task<string>>)(async () => { await drained; return Heard(); }))());
        // Handles are closed only after everything was read, so the exit code is
        // still there when this returns.
        Assert.True(child.WaitForExit(30_000), "the probe did not die");
        var code = child.ExitCode;
        await drained;
        return new Probe(child, code, Heard());
    }

    private static string Script() => Path.Combine(AppContext.BaseDirectory, "crash_worker.py");

    /// <summary>The probe, the code it died with and everything it wrote to stderr.</summary>
    private sealed class Probe : IDisposable
    {
        private readonly string? stderr;
        private readonly Task<string>? pending;

        public Probe(Process process, int exitCode, string stderr, Task<string>? pending = null)
        {
            Process = process;
            this.stderr = stderr;
            this.pending = pending;
        }

        public Probe(Process process, Task<string> pending)
        {
            Process = process;
            this.pending = pending;
        }

        public Process Process { get; }

        /// <summary>
        /// The code the probe ended with, as the system keeps it. The Process
        /// object can answer 1 for a process that ends with a fault code once its
        /// pipe is closed, so the code is read through the handle instead.
        /// </summary>
        public int ExitCode
        {
            get
            {
                try
                {
                    if (!Process.HasExited)
                        return int.MinValue;
                    return WorkerDiagnostics.Read(Process) ?? Process.ExitCode;
                }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
                {
                    return int.MinValue;
                }
            }
        }

        public string Stderr => stderr ?? "";

        public Task<string> StderrAsync() => pending ?? Task.FromResult(Stderr);

        public void Kill()
        {
            try
            {
                if (!Process.HasExited)
                    Process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // The probe already ended.
            }
        }

        public void Dispose()
        {
            Kill();
            Process.Dispose();
        }
    }
}
