using System.Threading;
using VoiceBridge.WeChat;

namespace VoiceBridge.App;

/// <summary>
/// A tiny diagnostics file for the host's own events (the credential sweep, a
/// failed start, the last frame of a crash). Only counts, event names and types
/// are written — never credential names, message text or a display name — and a
/// failed write must never stop the bridge.
///
/// Each line is appended straight away: the last line a crash handler writes
/// must reach the disk before the process ends, which a queued write would not
/// guarantee. The writer itself explains the rest (see <see cref="DiagnosticLog"/>).
/// </summary>
internal static class AppLog
{
    private static readonly DiagnosticLog Log = DiagnosticLog.App;
    private static int reportLost;

    public static string FilePath => DiagnosticLog.AppPath;

    /// <summary>The line as it was written, or null when it could not be.</summary>
    public static string? Write(string line)
    {
        var text = line.ReplaceLineEndings(" ");
        if (!Log.Write(text))
            return null;
        // A line lost to a locked file is worth one line of its own, so a report
        // knows a gap exists; one such line per run at most.
        if (Log.LostLines > 0 && Interlocked.Exchange(ref reportLost, 1) == 0)
            Log.Write($"诊断日志先前有 {Log.LostLines} 行未能写入（文件被占用）。");
        return text;
    }
}
