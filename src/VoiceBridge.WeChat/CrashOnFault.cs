using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;

namespace VoiceBridge.WeChat;

/// <summary>
/// A last-resort report for the failures .NET cannot turn into an exception: an
/// access violation or a stack overflow inside managed or native code ends the
/// process with no line at all. The report names the fault, the address, the
/// managed frames that were running when it could still be read, and which
/// Worker was being served on that thread.
///
/// Recording never replaces the crash: the filter passes the exception on, so
/// Windows Error Reporting and a crash dump still happen, and every failure
/// inside this class is swallowed. Only names and counts are written, never an
/// argument, a path or a value that could quote chat text.
///
/// A fault no exception describes (a CoreCLR fail-fast, a heap corruption check,
/// a stack overflow) never reaches any handler. <see cref="WatchForMissingExit"/>
/// covers that case, and <see cref="LastLine"/> names the log line it adds.
/// </summary>
public static class CrashOnFault
{
    /// <summary>The one line every crash leaves; a support report greps for it.</summary>
    public const string Marker = "WVB_CRASH";

    /// <summary>The line a fault leaves when it happens while a newer version runs.</summary>
    private const uint ContinueSearch = 0x00010002;  // EXCEPTION_CONTINUE_SEARCH
    private const int ReportLimit = 40;
    private const uint QueryLimitedInformation = 0x1000;

    private static Action<string, Exception?, string>? record;
    private static IntPtr handled;
    private static int reports;
    private static long started;
    private static int watching;
    private static uint threadId;
    private static IntPtr terminate;

    // What the report may name: the processes the host had running when the fault
    // happened and the worker each thread serves, never anything about the user.
    private static readonly ConcurrentDictionary<IntPtr, string> running = new();
    private static readonly ConcurrentDictionary<uint, string> threads = new();

    public static void Start(Action<string, Exception?, string> writer)
    {
        record = writer;
        started = Environment.TickCount64;
        handled = Marshal.GetFunctionPointerForDelegate<ExceptionFilter>(Filter);
        SetUnhandledExceptionFilter(handled);
        // DOTNET_EnableCrashReport asks CoreCLR to write to stderr; the host opens no
        // console, so that dump would be lost. The one line below survives instead.
        try { Environment.SetEnvironmentVariable("DOTNET_EnableCrashReport", "0"); }
        catch (Exception) { /* Diagnostics never block the process. */ }
    }

    /// <summary>The address Windows will call; kept so the runtime keeps it alive.</summary>
    public static IntPtr Entry => handled;

    /// <summary>Remember a child process, so a report says which Worker was running.</summary>
    public static void WatchChild(IntPtr handle, string name) => running[handle] = name;

    public static void ForgetChild(IntPtr handle) => running.TryRemove(handle, out _);

    /// <summary>Remember which child a thread drives, for a fault on that thread.</summary>
    public static void NameThread(uint thread, string name)
    {
        if (thread != 0)
            threads[thread] = name;
    }

    /// <summary>How many processes and threads a worker context has named.</summary>
    internal static (int Processes, int Threads) Watching => (running.Count, threads.Count);

    /// <summary>What the filter names for a fault on one thread.</summary>
    internal static string DescribeThread(uint thread) =>
        threads.TryGetValue(thread, out var name) ? name : "unknown";

    /// <summary>The whole line for a Windows exception record, without writing it.</summary>
    internal static string Describe(int code, long address)
    {
        var line = $"{Marker} 进程故障：{Code(code)} 0x{code:X8} 故障地址 0x{address:X} 线程 {threadId}";
        try
        {
            var frames = new System.Diagnostics.StackTrace(0, fNeedFileInfo: false).GetFrames();
            var ours = frames?.Where(item => item.GetMethod()?.DeclaringType?.Assembly == typeof(CrashOnFault).Assembly)
                .Take(3).Select(item => $"{item.GetMethod()?.DeclaringType?.Name}.{item.GetMethod()?.Name}").ToArray() ?? [];
            if (ours.Length > 0)
                line += $" frames={string.Join('<', ours)}";
        }
        catch (Exception)
        {
            // The fault is already fatal; a lost name must not lose the line.
        }
        return line;
    }

    /// <summary>The child processes that were running when the process died.</summary>
    internal static string RunningChildren()
    {
        var names = running.Values.Distinct().Order(StringComparer.Ordinal).ToArray();
        return names.Length == 0 ? "none" : string.Join('|', names);
    }

    /// <summary>
    /// Starts the thread that turns a missing exit into one line. A fault the
    /// exception filter never sees (a fail-fast, a corrupted heap, a stack
    /// overflow) ends the process from kernel mode. Every .NET process creates a
    /// terminate event that the runtime sets once it knows the process is ending;
    /// when that event is signalled and the process is still alive, it is about to
    /// die with nothing else written, and the newest lines of the file are the
    /// only clue there is.
    ///
    /// The thread is started with <see cref="Thread"/>, so it belongs to the
    /// runtime rather than to a native call the signal may interrupt.
    /// </summary>
    public static void WatchForMissingExit()
    {
        if (Interlocked.Exchange(ref watching, 1) != 0)
            return;
        try
        {
            terminate = CreateEventW(IntPtr.Zero, true, false, null);
            if (terminate == IntPtr.Zero)
                return;
            var waiter = new Thread(WaitForTerminate) { IsBackground = true, Name = "crash-watch" };
            waiter.Start();
        }
        catch (Exception)
        {
            // A waiter that cannot start costs nothing else.
        }
    }

    private static void WaitForTerminate()
    {
        try
        {
            if (terminate == IntPtr.Zero || WaitForSingleObject(terminate, 0xFFFFFFFF) != 0)
                return;
            record?.Invoke(LastLine(GetCurrentThreadId()), null,
                $"进程即将结束；已运行 {(Environment.TickCount64 - started) / 1000} 秒；仍在运行的子进程 {RunningChildren()}");
        }
        catch (Exception)
        {
            // Never stand between the process and its death.
        }
    }

    /// <summary>The line for a process that ended without an exception.</summary>
    internal static string LastLine(uint thread) =>
        $"{Marker} 进程结束而没有任何异常（__fastfail、堆损坏检查或栈溢出）：这一行之前的日志就是原因 线程 {thread}";

    private static IntPtr Filter(IntPtr info)
    {
        try
        {
            var exception = info == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(info, 0);
            var code = exception == IntPtr.Zero ? 0 : Marshal.ReadInt32(exception, 0);
            var address = exception == IntPtr.Zero ? 0 : Marshal.ReadIntPtr(exception, 16).ToInt64();
            var thread = ThreadId(info);
            threadId = thread;
            if (Interlocked.Increment(ref reports) > ReportLimit)
                return (int)ContinueSearch;
            var line = code == 0
                ? $"{Marker} 进程故障：未处理的进程异常 参数 0x{info.ToInt64():X} 线程 {thread} 正在服务={DescribeThread(thread)}"
                : Describe(code, address) + $" 正在服务={DescribeThread(thread)}";
            record?.Invoke(line, null,
                $"进程即将结束；已运行 {(Environment.TickCount64 - started) / 1000} 秒；仍在运行的子进程 {RunningChildren()}");
        }
        catch (Exception)
        {
            // Never stand between the process and its death.
        }
        return (int)ContinueSearch;
    }

    /// <summary>The thread Windows reports the fault on, or zero.</summary>
    internal static uint ThreadId(IntPtr info)
    {
        if (info == IntPtr.Zero)
            return 0;
        // EXCEPTION_POINTERS is followed by CONTEXT, which starts with its own
        // P1Home/P2Home/P3Home/P4Home (four 8-byte values) and then the thread id.
        var aligned = (info.ToInt64() + 8 + 15) & ~15L;
        return unchecked((uint)Marshal.ReadInt64(new IntPtr(aligned + 0x30)));
    }

    internal static string Code(int code) => (uint)code switch
    {
        0xC0000005 => "访问冲突",
        0xC000001D => "非法指令",
        0xC0000374 => "堆损坏",
        0xC0000409 => "安全检查失败",
        0xC00000FD => "栈溢出",
        0xC0000006 => "页内错误",
        0xE06D7363 => "未处理的 C++ 异常",
        0xE0434352 => "未处理的 .NET 异常",
        0xE0434F4D => "未处理的 COM 异常",
        _ => "未处理的进程异常"
    };

    /// <summary>Live threads of this process, so a fault can be matched to a worker.</summary>
    internal static (int Count, int Managed) Threads()
    {
        var count = 0;
        var managed = 0;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        foreach (System.Diagnostics.ProcessThread thread in process.Threads)
        {
            count++;
            try
            {
                using var handle = OpenThread(QueryLimitedInformation, false, (uint)thread.Id);
                if (handle.IsInvalid)
                    continue;
                // THREAD_BASIC_INFORMATION: ExitStatus (NTSTATUS), TebBaseAddress, UniqueProcess, UniqueThread.
                var basic = new long[6];
                if (NtQueryInformationThread(handle, 0, basic, 48, out _) == 0 && basic[4] != 0)
                    managed++;
            }
            catch (Exception)
            {
                // A thread that ended while it was being read.
            }
        }
        return (count, managed);
    }

    private delegate IntPtr ExceptionFilter(IntPtr info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr SetUnhandledExceptionFilter(IntPtr filter);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenThread(uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        int infoClass, long[] info, int length, out int written);
}
