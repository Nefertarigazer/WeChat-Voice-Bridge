using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VoiceBridge.WeChat;

/// <summary>
/// The write side of a diagnostics file. The host keeps its own diagnostics
/// (<c>worker.log</c>, <c>app.log</c>); this type only appends one line at a
/// time and, when the file is a test's own copy and grew too large, keeps its
/// newest lines.
///
/// Two rules make a crash visible:
/// <list type="bullet">
/// <item>A line is appended straight away, so the last line a crash handler
/// writes reaches the disk before the process ends. Trimming never runs on the
/// caller's thread and never for the line that was just written: the traceback
/// that explains a crash is the newest lines of the file, so it must survive.</item>
/// <item>When the file is cut, the part that is about to be dropped is kept as
/// <c>worker.1.log</c> (then <c>.2</c>, <c>.3</c>). A crash right after a trim
/// can therefore still be read from the previous part.</item>
/// </list>
/// A write failure must never stop the bridge, so every failure is swallowed.
///
/// The app's own files are never cut: the user reports a worker that stopped
/// some time after it happened, and a file that keeps only its newest lines
/// would have forgotten the crash by then. They start empty on every start of
/// the app (<c>StartRun</c>), and a previous run's file is kept beside them.
/// </summary>
public sealed class DiagnosticLog
{
    internal const int KeptParts = 3;
    private const int SpareParts = 3;
    private readonly string path;
    private readonly object trim = new();
    private readonly long maxBytes;
    private int trimming;
    private int lost;
    private int trims;

    private DiagnosticLog? previous;

    public DiagnosticLog(string path, long maxBytes = long.MaxValue)
    {
        this.path = path;
        this.maxBytes = maxBytes;
    }

    /// <summary>
    /// The copy of this file that a cut dropped, or null before the first cut. A
    /// crash is read from the previous part when the cut happened right before it.
    /// </summary>
    public DiagnosticLog? Previous => Volatile.Read(ref previous);

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatVoiceBridge");

    public static string WorkerPath => Path.Combine(DataDirectory, "worker.log");
    public static string AppPath => Path.Combine(DataDirectory, "app.log");
    public static DiagnosticLog Worker { get; } = new(WorkerPath);
    public static DiagnosticLog App { get; } = new(AppPath);

    public string FilePath => path;

    /// <summary>
    /// A new start of the app: the previous run's worker log is kept as
    /// <c>worker.1.log</c> (part 1 moved on, never overwritten) and its last lines
    /// are written as the first line of this run, so a crash of the previous run
    /// is still readable without knowing which part to open.
    /// </summary>
    public void StartRun()
    {
        try
        {
            var carried = "本次启动；上一次运行的 worker.log 已保存为 worker.1.log";
            if (File.Exists(path))
            {
                var tail = Tail(path, 3);
                for (var part = SpareParts; part >= 2; part--)
                {
                    if (File.Exists(Part(part - 1)))
                        File.Move(Part(part - 1), Part(part), true);
                }
                File.Move(path, Part(1), true);
                if (tail.Length > 0)
                    carried = $"本次启动；上一次运行的最后一行：{tail}（完整记录已保存为 worker.1.log）";
            }
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {carried}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // An unwritable folder is reported by the caller, never here.
        }
    }

    private static string Tail(string file, int lines)
    {
        try
        {
            var kept = new System.Collections.Generic.Queue<string>();
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                kept.Enqueue(line);
                while (kept.Count > lines)
                    kept.Dequeue();
            }
            return string.Join(" / ", kept);
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>How long this file is, in bytes; zero when it does not exist.</summary>
    public long Length
    {
        get
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    /// <summary>How many lines were lost to a locked file since the process started.</summary>
    public int LostLines => Volatile.Read(ref lost);

    /// <summary>How often the file was cut to its newest bytes.</summary>
    public int Trims => Volatile.Read(ref trims);

    /// <summary>A line about this writer, for the host's next line. Never recursive.</summary>
    public string Status => $"lost={LostLines} trims={Trims}";

    /// <summary>
    /// Append one line. Returns once the line is written, so a crash handler can
    /// call it directly. Never throws: a missing diagnostics file must not stop
    /// the bridge, and a lost line is counted instead.
    /// </summary>
    public Task WriteAsync(string line)
    {
        Append(line);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Append one line, waiting only for that write. The lock is held for one
    /// append and a trim takes it between two appends, so a line is never written
    /// into a file that is being replaced.
    /// </summary>
    public void Append(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line.ReplaceLineEndings(" ")}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            lock (trim)
                File.AppendAllText(path, text, new UTF8Encoding(false));
        }
        catch (Exception)
        {
            Interlocked.Increment(ref lost);
            return;
        }
        ScheduleTrim();
    }

    /// <summary>
    /// Append one line and wait for it, for the last line before a process ends.
    /// Returns false when the line could not be written.
    /// </summary>
    public bool Write(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;
        var before = LostLines;
        Append(line);
        return LostLines == before;
    }

    /// <summary>
    /// Cut the file once it passed its limit. The check is a file size, which is far
    /// cheaper than reading the file, so a line never waits for a trim.
    /// </summary>
    private void ScheduleTrim()
    {
        try
        {
            if (new FileInfo(path).Length <= maxBytes)
                return;
        }
        catch (Exception)
        {
            return;
        }
        if (Interlocked.Exchange(ref trimming, 1) == 0)
            _ = Task.Run(Trim);
    }

    /// <summary>Fire-and-forget used where nobody can wait.</summary>
    public void TryWrite(string line) => _ = WriteAsync(line);

    /// <summary>
    /// Keep the newest half of the file, and keep what is cut away: a crash that
    /// happens right after a cut is then still readable in the previous part.
    /// The cut away part becomes part 1; the parts it held move one up and the
    /// oldest (part <c>KeptParts</c>) goes. Moving a part never overwrites the
    /// fresher part above it, which is the one a crash in this run is read from.
    /// </summary>
    private void Trim()
    {
        try
        {
            var keep = Math.Max(maxBytes / 2, 1);
            long cut;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var length = stream.Length;
                if (length <= maxBytes)
                    return;
                cut = length - keep;
            }
            // Only one trim runs at a time, and the parts are moved under the lock
            // that an append takes: what is read below and what is moved are the
            // same file, and a line appended meanwhile goes into part 1.
            byte[] kept;
            DiagnosticLog? dropped = null;
            lock (trim)
            {
                kept = ReadFrom(path, cut);
                // The cut starts in the middle of a line: drop that partial line.
                var start = Array.IndexOf(kept, (byte)'\n');
                if (start >= 0 && start + 1 < kept.Length)
                    kept = kept[(start + 1)..];
                try { File.Delete(Part(KeptParts)); } catch (Exception) { }
                for (var part = KeptParts - 1; part >= 1; part--)
                {
                    if (File.Exists(Part(part)))
                        File.Move(Part(part), Part(part + 1), true);
                }
                // What was cut away becomes part 1, so a crash just before the cut
                // is read from there. The newest lines and the ones appended while
                // the cut was made follow them without a gap.
                if (File.Exists(path))
                {
                    File.Move(path, Part(1), true);
                    // Each cut makes a new part 1 and moves the older parts up, so
                    // this always names the part the newest cut dropped; the lines
                    // of the first cut have moved to the parts above it.
                    dropped = new DiagnosticLog(Part(1), long.MaxValue);
                }
                File.WriteAllBytes(path, kept);
            }
            if (dropped is not null)
                Volatile.Write(ref previous, dropped);
            Interlocked.Increment(ref trims);
        }
        catch (Exception)
        {
            // The file stays large until the next line tries again; nothing is lost.
        }
        finally
        {
            Interlocked.Exchange(ref trimming, 0);
        }
    }

    /// <summary>worker.1.log for part 1: the part keeps the folder and gets the part number.</summary>
    internal static string Part(string path, int part) =>
        Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}.{part}{Path.GetExtension(path)}");

    private string Part(int part) => Part(path, part);

    /// <summary>Everything from <paramref name="offset"/> on; empty when the file ends before it.</summary>
    private static byte[] ReadFrom(string file, long offset)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= offset)
            return [];
        stream.Seek(offset, SeekOrigin.Begin);
        var bytes = new byte[stream.Length - offset];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
