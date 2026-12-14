using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VoiceBridge.Core;
using VoiceBridge.WeChat;
using Xunit;

namespace VoiceBridge.Tests;

/// <summary>
/// The lines that let a later report say why something stopped: which Worker ran,
/// what it was doing, and how it ended. The tag joins the host's lines to the
/// Worker's own, which reach the same file through stderr.
/// </summary>
public sealed class WorkerDiagnosticsTests
{
    private static TimeSpan Limit => TestSupport.Limit;

    [Fact]
    public async Task A_refused_start_names_the_worker_its_own_lines_and_its_exit()
    {
        using var token = new CancellationTokenSource(Limit);
        await using var source = TestSupport.Fixture(script: "bad_worker.py");
        File.Delete(WorkerLog.FilePath);
        await Assert.ThrowsAnyAsync<BridgeException>(() =>
            source.PrepareAsync(new SessionStamp(Guid.NewGuid(), 1), TestSupport.DemoTarget, token.Token).WaitAsync(Limit));
        // The attach (spawn), the rejection and the end are all in the file now.
        Assert.True(WorkerLog.Flush(TimeSpan.FromSeconds(2)));
        await source.DisposeAsync();
        await TestSupport.UntilLogContains(" spawn #", "script=bad_worker.py", "python=", "bits=");
        // Every line of this run comes from the one worker it started: no other
        // test's tag can be read out of a file emptied just before the start.
        var tag = Tag(TestSupport.ReadLog().Split('\n'), "spawn");
        Assert.NotNull(tag);
        // The host rejected the reply, and says which data it could not read.
        await TestSupport.UntilLogContains("warn #" + tag, "malformed", "JsonException");
        // The end names the reason, the exit code and whether the worker died: a
        // worker that was asked to stop and left was not forced, however quickly.
        await TestSupport.UntilLogContains("end #" + tag, "uptime=", " exit=", "forced=", "died=");
    }

    /// <summary>
    /// The Worker stops answering in the middle of answering the start. The line
    /// "died" has the exit code, and the Worker's own stderr says which phase it
    /// was in, so a crash can be told from a hang. A Worker that answers the exit
    /// code of its own fault ends with 3; one that dies below Python leaves the
    /// fault code, which is not 0 either.
    /// </summary>
    [Theory]
    [InlineData("segv")]
    [InlineData("crash")]
    [InlineData("thread")]
    public async Task A_worker_that_dies_while_answering_leaves_its_phase_and_exit_code(string mode)
    {
        using var environment = new Crashing(mode);
        using var token = new CancellationTokenSource(Limit);
        await using var source = TestSupport.Fixture(script: "crash_worker.py");
        try
        {
            File.Delete(WorkerLog.FilePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Another test's drain holds the file for a moment; the tags below
            // still tell this run's lines from the others.
        }
        // The start reply never comes, so the wait times out and the death is read.
        await Assert.ThrowsAnyAsync<BridgeException>(() =>
            source.PrepareAsync(new SessionStamp(Guid.NewGuid(), 1), TestSupport.DemoTarget, token.Token)
                .WaitAsync(TimeSpan.FromSeconds(20)));
        // The death and the end of the run are in the file before it is disposed.
        Assert.True(WorkerLog.Flush(TimeSpan.FromSeconds(2)));
        // The run ended, and the line that names the death is there, with a code
        // that says the process ended by itself instead of being stopped.
        await TestSupport.UntilLogContains("died #", "phase=query");
        var lines = TestSupport.ReadLog().Split('\n');
        // The newest tag in the file is this run's: the one whose end line is here.
        var tag = Tag(lines, "died");
        Assert.NotNull(tag);
        Assert.Contains(lines, line => line.Contains($"died #{tag}") && line.Contains("exit=") && !line.Contains("exit=0"));
        // The start was never answered, so the death is found while its reply is
        // awaited: the line names the request that was in flight.
        Assert.Contains(lines, line => line.Contains($"died #{tag}") &&
            (line.Contains("during=stdout-closed:capabilities") || line.Contains("during=start:capabilities")));
        // Its own last line names the stage it died in, through the same tag.
        Assert.Contains(lines, line => line.Contains($"[{tag} ") && line.Contains("phase=query"));
        // Python that can still speak says what it met; a fault below it leaves
        // the stack of the faulted thread, or in the worst case a bare code.
        if (mode == "segv")
            Assert.Contains(lines, line => line.Contains("access violation"));
        if (mode == "crash")
            Assert.Contains(lines, line => line.Contains("Fatal Python error") || line.Contains("Windows fatal exception"));
        // The death line follows the worker's own last words instead of overtaking them.
        var own = Array.FindLastIndex(lines, line => line.Contains($"[{tag} ") && !line.Contains("[WVB_"));
        var dead = Array.FindLastIndex(lines, line => line.Contains($"died #{tag}"));
        Assert.True(own >= 0 && dead > own, $"died line at {dead} does not follow the worker's line at {own}");
        // The end of the run keeps reading the same code once the process is gone.
        await source.DisposeAsync();
        Assert.Contains(TestSupport.ReadLog().Split('\n'), line => line.Contains($"end #{tag}") && line.Contains("exit="));
    }

    /// <summary>
    /// The mode of the crash probe for one test, put back when the test ends. The
    /// tests of this class never run in parallel, so the variable is not shared.
    /// </summary>
    private sealed class Crashing : IDisposable
    {
        public Crashing(string mode) => Environment.SetEnvironmentVariable("WVB_CRASH_MODE", mode);

        public void Dispose() => Environment.SetEnvironmentVariable("WVB_CRASH_MODE", null);
    }

    /// <summary>
    /// The Worker failed a query and reported it. That is not an unexpected
    /// exception, so the window keeps its sentence and nothing is blamed on one.
    /// </summary>
    [Fact]
    public async Task A_failure_the_worker_reported_is_not_named_as_an_exception()
    {
        var options = new WatchOptions(WatchMode.PollingOnly, 100, 30, []);
        var source = TestSupport.Fixture(options, script: "fault_worker.py");
        var reported = 0;
        var controller = new SessionController { Diagnose = _ => System.Threading.Interlocked.Increment(ref reported) };
        controller.Start(TestSupport.DemoTarget, true, 30, false, () => source, new ProbeSpeech(), new ProbePlayer());
        await TestSupport.Until(() => controller.Status.State == BridgeState.Running);
        // fault_worker.py answers one busy poll and then fails the query for good.
        source.RequestDemo();
        await TestSupport.Until(() => controller.Status.State == BridgeState.Error);
        Assert.Equal("消息数据库查询失败。", controller.Status.Error);
        Assert.Equal(0, Volatile.Read(ref reported));
    }

    [Fact]
    public void Describes_an_exception_without_its_message()
    {
        var line = SessionController.Describe(new InvalidOperationException("你说你好呀"), "probe");
        Assert.Contains("stage=probe", line);
        Assert.Contains("System.InvalidOperationException", line);
        // Chat text can appear in an exception message, so it never reaches the line.
        Assert.DoesNotContain("你好呀", line);
    }

    [Fact]
    public async Task App_log_keeps_the_line_a_crash_writes_last()
    {
        await DiagnosticLog.App.WriteAsync("单元测试：崩溃行");
        var text = await UntilFile(DiagnosticLog.AppPath, () => "单元测试：崩溃行");
        Assert.Contains("单元测试：崩溃行", text);
        // The two files share one writer, so a report can read both in one place.
        await WorkerLog.AppWriter.WriteAsync("单元测试：应用文件");
        Assert.Contains("单元测试：应用文件",
            await UntilFile(WorkerLog.AppWriter.FilePath, () => "单元测试：应用文件"));
    }

    /// <summary>
    /// The newest lines are what a crash needs, so cutting the file keeps them and
    /// keeps what it dropped beside the file: a crash just after a cut is still
    /// readable in the previous part, and a second cut never overwrites it.
    /// </summary>
    [Fact]
    public async Task Cutting_a_large_file_keeps_its_newest_lines_and_the_dropped_part()
    {
        Assert.Equal(Path.Combine("root", "worker.2.log"), DiagnosticLog.Part(Path.Combine("root", "worker.log"), 2));
        var directory = Directory.CreateTempSubdirectory("wvb-log-");
        var path = Path.Combine(directory.FullName, "worker.log");
        try
        {
            // 4 KB is not a real limit, but it makes the cuts happen at once.
            var log = new DiagnosticLog(path, maxBytes: 4096);
            Assert.True(log.Write("最早的一行：这是一条足够长的诊断行，用来把文件撑大"));
            for (var index = 0; index < 200; index++)
            {
                Assert.True(log.Write($"中间行 {index:000}：这是一条足够长的诊断行，用来把文件撑大"));
                if (index % 50 == 0)
                    await TestSupport.Until(() => log.Length <= 4096);
            }
            // The line a crash writes last.
            Assert.True(log.Write("WVB_CRASH 最后一行：故障描述"));
            await TestSupport.Until(() => log.Trims >= 2 && log.Length <= 4096);
            Assert.Contains("WVB_CRASH 最后一行", Read(path));
            // The part that was cut away names where the log began: every cut moved
            // the part holding the first line one up, and the oldest part is the
            // one that goes, so this asks that the line survived to some part.
            var parts = Directory.GetFiles(directory.FullName).Select(part => Path.GetFileName(part)).ToArray();
            var moved = parts.Select(part => File.ReadAllText(Path.Combine(directory.FullName, part))).ToArray();
            Assert.Contains(moved, cut => cut.Contains("中间行 199"));
            // The writer says where the newest dropped part is, so a report can open
            // it without guessing; older lines have moved to the parts above it.
            Assert.NotNull(log.Previous);
            Assert.Equal(Path.Combine(directory.FullName, "worker.1.log"), log.Previous.FilePath);
            // Three cuts keep three parts at most: the first line has been dropped
            // by then, which is what the line next to it says.
            Assert.True(moved.Length <= DiagnosticLog.KeptParts + 1, $"{moved.Length} parts were kept");
            Assert.Equal(0, log.LostLines);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>
    /// A new run of the app keeps the previous run's worker log as part 1 and
    /// says so on its first line: a crash of the earlier run is still readable
    /// without guessing which file holds it.
    /// </summary>
    [Fact]
    public void A_new_run_keeps_the_previous_log_and_names_its_last_line()
    {
        var directory = Directory.CreateTempSubdirectory("wvb-run-");
        var path = Path.Combine(directory.FullName, "worker.log");
        try
        {
            var first = new DiagnosticLog(path);
            Assert.True(first.Write("上一次运行：WVB_CRASH 进程故障：访问冲突"));
            // A small limit only makes the point that a run of the app is not cut.
            var second = new DiagnosticLog(path, maxBytes: 1024);
            second.StartRun();
            // The app's own file is never cut, so nothing is moved aside for good
            // until a new run starts, which is when it says what it moved.
            var lines = File.ReadAllLines(path);
            Assert.Single(lines);
            Assert.Contains("上一次运行", lines[0]);
            Assert.Contains("已保存为 worker.1.log", lines[0]);
            Assert.Contains("WVB_CRASH 进程故障", File.ReadAllText(DiagnosticLog.Part(path, 1)));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<string> UntilFile(string path, Func<string> text)
    {
        var content = "";
        await TestSupport.Until(() =>
        {
            try
            {
                content = Read(path);
            }
            catch (IOException)
            {
                return false;
            }
            return content.Contains(text());
        });
        return content;
    }

    /// <summary>
    /// The tag of the worker a test started: the git-style one of the
    /// <paramref name="kind"/> line ("spawn", "died") that is newest in the file.
    /// </summary>
    private static string? Tag(string[] lines, string kind)
    {
        var found = lines.Select(line => System.Text.RegularExpressions.Regex.Match(line, kind + @" #(W\d+) "))
            .Where(match => match.Success).Select(match => match.Groups[1].Value).ToArray();
        return found.LastOrDefault();
    }
}


