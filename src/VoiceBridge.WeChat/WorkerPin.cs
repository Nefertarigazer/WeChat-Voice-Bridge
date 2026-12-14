using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VoiceBridge.WeChat;

/// <summary>
/// Holds every worker process after it is started, so that it does not outlive
/// the host.
///
/// The job object kills its processes when the last handle to it closes, and this
/// handle closes when the host process ends — however it ends. A worker left
/// behind would keep reading the WeChat database beside the next session's
/// worker, which holds a copy of the database open for the whole run, and it
/// would keep writing into worker.log, where its lines look like a fresh crash.
///
/// The generic job type is instantiated at this one site, so the app and the
/// tests share it: a handle opened by one is closed by the other even when the
/// tests host a second runtime instance in the same process.
/// </summary>
public static class WorkerPin
{
    private static readonly object gate = new();
    private static SafeFileHandle? job;

    /// <summary>Puts the process under the job object; returns why it failed, or "job".</summary>
    public static string Pin(Process process)
    {
        try
        {
            var handle = Handle();
            if (handle is null)
                return "none";
            return AssignProcessToJobObject(handle, process.SafeHandle) ? "job" : $"failed({Marshal.GetLastWin32Error()})";
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return $"none({error.GetType().Name})";
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            return $"failed({error.GetType().Name})";
        }
    }

    /// <summary>How a pinned worker ends with the host, for the spawn line.</summary>
    public static string Describe => "kill-on-host-exit";

    private static SafeFileHandle? Handle()
    {
        lock (gate)
        {
            if (job is { IsInvalid: false })
                return job;
            var created = CreateJobObjectW(IntPtr.Zero, null);
            if (created.IsInvalid)
                return null;
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: the workers end with this handle.
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } };
            if (!SetInformationJobObject(created, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            {
                created.Dispose();
                return null;
            }
            job?.Dispose();
            job = created;
            return job;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
