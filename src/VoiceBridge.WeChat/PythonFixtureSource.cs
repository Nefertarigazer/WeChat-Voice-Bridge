using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using VoiceBridge.Core;

namespace VoiceBridge.WeChat;

public enum WatchMode { EventDriven, PollingOnly, Benchmark }

public sealed record WatchOptions(WatchMode Mode, int PollMs, int CoalesceMs, int[] RetryMs)
{
    public static WatchOptions Default { get; } = new(WatchMode.EventDriven, 1000, 30, [50, 100, 200]);
}

public sealed class PythonFixtureSource(WatchOptions options, string python, string script, WeChatSession? wechat = null,
    IReadOnlyList<ReadingRule>? rules = null, Func<IReadOnlyList<ReadingRule>>? currentReadings = null,
    IReadOnlyList<string>? conversations = null) : IMessageSource
{
    public static Target DemoTarget { get; } = new("demo-local", "demo-peer");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly System.Text.RegularExpressions.Regex WeChatMessageFile =
        new(@"\Amessage_[0-9]{1,3}\.db(?:-wal)?\z");
    private readonly Channel<byte> wake = Channel.CreateBounded<byte>(1);
    private sealed record SpeechRequest(SpeechParts Speech, IReadOnlyList<ReadingRule> Rules,
        CancellationToken Cancellation, TaskCompletionSource<string> Result);
    private readonly Channel<SpeechRequest> speechRequests = Channel.CreateUnbounded<SpeechRequest>(
        new() { SingleReader = true });
    // Only the worker loop accesses this value after initialization.
    private IReadOnlyList<ReadingRule>? appliedReadings;
    private int demos;
    private int overflow;
    private long fileEvent;
    private SessionCache? cache;
    private Process? process;
    private bool attached;
    private FileSystemWatcher? watcher;
    private Task? stderrDrain;
    private WorkerDiagnostics? diagnostics;
    private SessionStamp stamp;
    private string[] peers = [];
    private bool stopped;
    private long nextProcessCheck;
    private int consecutiveBusy;
    private int busyCount;
    private int exchangeTimeout;
    private int protocolRejects;

    /// <summary>
    /// Querying WeChat's process on every poll (about once a second) keeps an open
    /// handle on it for the whole session. WeChat checks its own process during
    /// voice/video call setup, so only re-validate at most every 10 seconds.
    /// </summary>
    private void CheckWeChatOccasionally()
    {
        CheckWeChatOccasionally(null);
    }

    private void CheckWeChatOccasionally(string? context)
    {
        if (wechat is null) return;
        var now = Stopwatch.GetTimestamp();
        if (now < Volatile.Read(ref nextProcessCheck)) return;
        Volatile.Write(ref nextProcessCheck, now + Stopwatch.Frequency * 10);
        try
        {
            wechat.CheckRunning();
        }
        catch (BridgeException error)
        {
            ObserveDeath(context ?? "wechat-process");
            diagnostics?.Warn($"wechat-process check-failed {error.GetType().Name}");
            throw;
        }
    }

    /// <summary>
    /// The worker's process is gone while the session was still running. Only the
    /// exit code says whether it crashed (a Windows access violation ends a process
    /// with 0xC0000005) or was killed; without this line the window only showed
    /// "消息 Worker 已退出" and the code was lost with the process.
    /// </summary>
    private void ObserveDeath(string context, string? exit = null)
    {
        // Ended means the run is closed already; the process having exited is the
        // very thing this line reports, so it must not keep the line out.
        if (diagnostics is { Ended: false } alive)
            alive.ObserveDeath(context, exit);
    }

    public event Action<string>? Warning;
    public event Action<IReadOnlyList<ContactEntry>>? ContactsReady;
    internal int? WorkerId => process?.Id;
    internal string? FixtureDirectory => cache?.PathName;
    internal bool Watching => watcher != null;

    public static string ResolvePython() =>
        Environment.GetEnvironmentVariable("WVB_PYTHON") ??
        Path.Combine(AppContext.BaseDirectory, "runtime", "python", "python.exe");

    public void RequestDemo()
    {
        if (Interlocked.Increment(ref demos) > 30)
        {
            Interlocked.Decrement(ref demos);
            return;
        }
        wake.Writer.TryWrite(0);
    }

    public async Task PrepareAsync(SessionStamp stamp, Target target, CancellationToken token)
    {
        this.stamp = stamp;
        peers = conversations?.ToArray() ?? [target.ConversationId];
        if (peers.Length is < 1 or > 16 || peers[0] != target.ConversationId ||
            peers.Distinct(StringComparer.Ordinal).Count() != peers.Length ||
            peers.Any(peer => string.IsNullOrWhiteSpace(peer) || peer.Length > 256 ||
                peer.EndsWith("@chatroom", StringComparison.Ordinal) || peer == "filehelper"))
            throw new BridgeException("请选择 1 至 16 个不同的一对一联系人。");
        if (wechat == null && (target.AccountId != DemoTarget.AccountId ||
            peers.Any(peer => !peer.StartsWith("demo-", StringComparison.Ordinal))))
            throw new BridgeException("模拟会话身份无效。");
        if (wechat != null && target.AccountId != wechat.Account)
            throw new BridgeException("Worker 无法确认所选微信账号。");
        if (options.PollMs is < 100 or > 10_000 || options.CoalesceMs is < 10 or > 200 ||
            options.RetryMs.Length > 5 || options.RetryMs.Any(ms => ms is < 10 or > 1000))
            throw new BridgeException("监听参数超出支持范围。");
        if (!Path.IsPathFullyQualified(python) || !File.Exists(python) || !File.Exists(script))
            throw new BridgeException("缺少 Python 3.12 Worker。请运行发布版或按配置说明创建虚拟环境。");

        cache = new(stamp.Id, wechat?.Root);
        // The Worker prints its own diagnostics to stderr; the tag lets worker.log
        // join them to this process.
        diagnostics = WorkerDiagnostics.ForListening(script);
        var info = new ProcessStartInfo(python)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-I", "-B", "-u", script, "--fixture", cache.PathName })
            info.ArgumentList.Add(arg);
        info.Environment.Remove("FISH_API_KEY");
        // A traceback is the one place where the Worker's own words reach the log:
        // with PYTHONIOENCODING unset the child writes its stderr in the console's
        // code page, and the question marks that replaces every Chinese character
        // would leave a file whose paths cannot be read.
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["WVB_WORKER_TAG"] = diagnostics.Tag;
        process = Process.Start(info) ?? throw new BridgeException("无法启动 Python Worker。");
        diagnostics.Attach(process, WorkerPin.Pin(process));
        attached = true;
        stderrDrain = WorkerLog.DrainAsync(process.StandardError, diagnostics.Tag, diagnostics.Kind);

        var mode = wechat == null ? "fixture" : "wechat";
        // A request is answered by this thread only, so a crash report names the
        // Worker whenever the fault happens here.
        CrashOnFault.NameThread((uint)Environment.CurrentManagedThreadId, diagnostics.Tag);
        appliedReadings = currentReadings?.Invoke() ?? rules;
        using var deadline = Deadline(token, TimeSpan.FromSeconds(wechat == null ? 8 : 45));
        try
        {
            await SendAsync(new { type = "start", session = stamp.Id, generation = stamp.Generation,
                account = target.AccountId, conversation = target.ConversationId, mode,
                conversations = peers,
                root = wechat?.Root, pids = wechat?.Pids,
                version = wechat?.Version,
                includeSpeech = currentReadings != null,
                rules = WireReadings(appliedReadings) }, deadline.Token);
            var capabilities = await ReceiveAsync(deadline.Token, "capabilities");
            var shards = capabilities.GetProperty("shards").EnumerateArray().Select(item => item.GetString()).ToArray();
            if (capabilities.GetProperty("mode").GetString() != mode ||
                (wechat == null ? !shards.SequenceEqual(SessionCache.Shards) :
                    shards.Length is < 1 or > 20 || shards.Any(name => name == null ||
                        name.EndsWith("-wal", StringComparison.Ordinal) || !WeChatMessageFile.IsMatch(name))))
                throw Protocol();
            var ready = await ReceiveAsync(deadline.Token, "ready");
            if (ready.GetProperty("account").GetString() != target.AccountId ||
                ready.GetProperty("conversation").GetString() != target.ConversationId)
                throw new BridgeException("Worker 无法确认目标账号或会话。");
            if (ready.TryGetProperty("conversations", out var confirmed))
            {
                if (confirmed.ValueKind != JsonValueKind.Array ||
                    !confirmed.EnumerateArray().Select(item => item.GetString()).SequenceEqual(peers))
                    throw new BridgeException("Worker 无法确认全部获准联系人。");
            }
            else if (peers.Length != 1)
                throw new BridgeException("消息 Worker 不支持多人监听，请重新安装完整版本。");
            if (ready.TryGetProperty("contacts", out var portraits) && portraits.ValueKind == JsonValueKind.Array)
            {
                var contacts = new List<ContactEntry>();
                foreach (var entry in portraits.EnumerateArray().Take(8))
                {
                    var id = entry.GetProperty("id").GetString();
                    if (id is null || !peers.Contains(id, StringComparer.Ordinal)) continue;
                    var name = entry.GetProperty("name").GetString() ?? id;
                    var alias = entry.GetProperty("wechat").GetString() ?? id;
                    var avatar = entry.TryGetProperty("avatarUrl", out var url) ? WeChatDirectory.SafeAvatar(url.GetString()) : null;
                    if (name.Length <= 512 && alias.Length <= 256) contacts.Add(new(id, name, alias, avatar));
                }
                if (contacts.Count > 0) ContactsReady?.Invoke(contacts);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            diagnostics?.Warn("startup-timeout");
            // The exit code is written while the worker handle is still open.
            ObserveDeath("startup-timeout");
            throw new BridgeException("Python Worker 初始化超时。");
        }
        catch (Exception error) when (error is not BridgeException)
        {
            // A malformed start reply (a missing field, a wrong type) must not leave
            // the session with only the generic message.
            diagnostics?.Warn($"startup-failed {error.GetType().Name}");
            ObserveDeath("startup-failed");
            throw;
        }
        catch (BridgeException)
        {
            ObserveDeath("startup-rejected");
            throw;
        }
        if (options.Mode != WatchMode.PollingOnly)
        {
            watcher = new(wechat?.DirectoryPath ?? cache.PathName)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            if (wechat != null)
            {
                watcher.Filters.Add("message_*.db");
                watcher.Filters.Add("message_*.db-wal");
            }
            else foreach (var shard in SessionCache.Shards)
            {
                watcher.Filters.Add(shard);
                watcher.Filters.Add(shard + "-wal");
            }
            watcher.Changed += (_, args) => SignalFile(args.Name);
            watcher.Created += (_, args) => SignalFile(args.Name);
            watcher.Deleted += (_, args) => SignalFile(args.Name);
            watcher.Renamed += (_, args) => { SignalFile(args.OldName); SignalFile(args.Name); };
            watcher.Error += (_, _) => SignalOverflow();
            watcher.EnableRaisingEvents = true;
        }
    }

    public async Task RunAsync(Func<ChatMessage, Admission> admit, CancellationToken token)
    {
        var nextPoll = Stopwatch.GetTimestamp(); // Covers the baseline-to-RUNNING transition.
        consecutiveBusy = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                nextPoll = await RunOnceAsync(admit, token, nextPoll);
            }
            catch (BridgeException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // A failure nobody has explained yet. The filter must not depend on
                // the state of the Worker: one that turns false while the exception
                // is in flight lets it pass unread, and the reason is lost.
                // Only a Worker that stopped talking is a death: ReceiveAsync
                // reports that before it throws, so a death already seen here is
                // not written twice, and an error packet the Worker sent while
                // still running is not one.
                if (diagnostics is { } seen && !seen.DeathObserved && process is { HasExited: true })
                {
                    ObserveDeath("poll", ExitCode());
                }
                // These lines are in the queue behind the Worker's own last words
                // (a traceback, or the last reply); read them now, or the closing
                // run leaves them out.
                if (diagnostics is { DeathObserved: true })
                    WorkerLog.Flush(TimeSpan.FromSeconds(1));
                if (error is not BridgeException) diagnostics?.Warn($"host-fault {error.GetType().Name}: {error.Message}");
                throw;
            }
        }
    }

    private async Task<long> RunOnceAsync(Func<ChatMessage, Admission> admit, CancellationToken token, long nextPoll)
    {
        while (wake.Reader.TryRead(out _)) { }
        if (!attached)
        {
            // The Worker ended before it answered the start (a stop while it
            // was starting, or a crash on the first request): its exit code is
            // read now, while the end of that run has not been written yet.
            ObserveDeath("poll");
            throw new BridgeException("消息 Worker 已退出。");
        }
        if (process!.HasExited)
        {
            var exit = ExitCode();
            ObserveDeath("poll", exit);
            diagnostics?.Warn($"exited-unexpectedly {exit}");
            throw new BridgeException("消息 Worker 已退出。");
        }
        CheckWeChatOccasionally("poll");
        await RenderQueuedSpeechAsync(token);
        var pendingDemos = Interlocked.Exchange(ref demos, 0);
        for (var i = 0; i < pendingDemos; i++)
            await ExchangeAsync("demo", token, "injected");
        var notice = Interlocked.Exchange(ref fileEvent, 0);
        var recoveredOverflow = Interlocked.Exchange(ref overflow, 0) != 0;
        if (recoveredOverflow)
            Warning?.Invoke("文件通知异常，使用增量查询与轮询兜底。");

        if (notice == 0 && !recoveredOverflow && Stopwatch.GetTimestamp() < nextPoll)
        {
            using var delay = Deadline(token, Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), nextPoll));
            try { await wake.Reader.WaitToReadAsync(delay.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            return nextPoll;
        }
        if (notice != 0)
        {
            await Task.Delay(options.CoalesceMs, token);
            Interlocked.Exchange(ref fileEvent, 0);
        }
        var retry = 0;
        int count;
        do
        {
            await RenderQueuedSpeechAsync(token);
            count = await QueryAsync(admit, notice, token);
            if (count == -1)
            {
                busyCount++;
                if (busyCount == 1 || busyCount % 3 == 0)
                    diagnostics?.Warn($"database-busy count={busyCount}");
            }
            consecutiveBusy = count < 0 ? consecutiveBusy + 1 : 0;
            if (consecutiveBusy >= 8)
            {
                diagnostics?.Warn("database-busy-8");
                throw new BridgeException("数据库持续繁忙，监听已停止。");
            }
            if (count > 0 || notice == 0 || retry == options.RetryMs.Length)
                break;
            await Task.Delay(options.RetryMs[retry++], token);
        } while (true);

        // A full page can leave unread rows. Yield between pages while preserving single flight.
        return count >= 32
            ? Stopwatch.GetTimestamp()
            : Stopwatch.GetTimestamp() + Stopwatch.Frequency * options.PollMs / 1000;
    }

    public async Task<string> RenderSpeechAsync(ChatMessage message, CancellationToken token)
    {
        if (currentReadings is null || message.Speech is not { } speech)
            return message.Text;
        var snapshot = currentReadings();
        if (ReferenceEquals(speech.PreviewRules, snapshot))
            return message.Text;

        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!speechRequests.Writer.TryWrite(new(speech, snapshot, token, result)))
            throw new BridgeException("消息 Worker 已停止。");
        wake.Writer.TryWrite(0);
        return await result.Task.WaitAsync(token);
    }

    private async Task RenderQueuedSpeechAsync(CancellationToken token)
    {
        while (speechRequests.Reader.TryRead(out var request))
        {
            if (request.Cancellation.IsCancellationRequested)
                continue;
            using var deadline = Deadline(token, TimeSpan.FromSeconds(3));
            try
            {
                // This loop owns both ends of IPC. Even if playback is skipped,
                // drain the response before starting the next database query.
                if (!ReferenceEquals(appliedReadings, request.Rules))
                {
                    await SendAsync(new { type = "readings", session = stamp.Id, generation = stamp.Generation,
                        rules = WireReadings(request.Rules) }, deadline.Token);
                    await ReceiveAsync(deadline.Token, "readings");
                    appliedReadings = request.Rules;
                }
                if (request.Cancellation.IsCancellationRequested)
                    continue;
                await SendAsync(new { type = "speak", session = stamp.Id, generation = stamp.Generation,
                    parts = request.Speech.Parts, announcement = request.Speech.Announcement }, deadline.Token);
                var packet = await ReceiveAsync(deadline.Token, "spoken");
                request.Result.TrySetResult(Required(packet, "text"));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                diagnostics?.Warn("speech-timeout");
                throw new BridgeException("词库朗读转换超时，监听已停止。");
            }
        }
    }

    private static object? WireReadings(IEnumerable<ReadingRule>? snapshot) =>
        snapshot?.Select(rule => new { match = rule.Match, say = rule.Say,
            anywhere = rule.Anywhere, scope = rule.Scope }).ToArray();

    public static bool CanSendReadings(IEnumerable<ReadingRule> snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(WireReadings(snapshot)).Length <= 60_000;

    private async Task<int> QueryAsync(Func<ChatMessage, Admission> admit, long notice, CancellationToken token)
    {
        var requested = Stopwatch.GetTimestamp();
        var packet = await ExchangeAsync("query", token, "message", "heartbeat", "warning");
        var kind = packet.GetProperty("type").GetString();
        if (kind == "heartbeat")
        {
            AdmitReplies(packet, admit);
            return 0;
        }
        if (kind == "warning")
        {
            Warning?.Invoke("数据库暂时繁忙，等待重试。");
            return -1;
        }
        var keys = new List<string>();
        var queryMs = packet.GetProperty("queryMs").GetDouble();
        foreach (var row in packet.GetProperty("messages").EnumerateArray())
        {
            var direction = row.GetProperty("direction").GetString() switch
            {
                "incoming" => Direction.Incoming, "outgoing" => Direction.Outgoing,
                "system" => Direction.System, _ => Direction.Unknown
            };
            var detection = row.GetProperty("fixtureDetectionMs");
            SpeechParts? speech = null;
            if (currentReadings != null && row.TryGetProperty("speech", out var raw))
                speech = new(raw.GetProperty("parts").EnumerateArray().Select(item => item.GetString() ?? "").ToArray(),
                    raw.GetProperty("announcement").GetBoolean(), appliedReadings);
            var message = new ChatMessage(Required(row, "key"), Required(row, "account"), Required(row, "conversation"),
                direction, row.GetProperty("isText").GetBoolean(), Required(row, "text"),
                row.GetProperty("sequence").GetInt64(), detection.ValueKind == JsonValueKind.Number ? detection.GetDouble() : null,
                queryMs, notice != 0 ? notice : null, requested, speech);
            if (admit(message) == Admission.Closed)
                return 0;
            keys.Add(message.Key);
        }
        AdmitReplies(packet, admit);
        using var deadline = Deadline(token, TimeSpan.FromSeconds(3));
        try
        {
            await SendAsync(new { type = "ack", session = stamp.Id, generation = stamp.Generation, keys }, deadline.Token);
            await ReceiveAsync(deadline.Token, "ack");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            diagnostics?.Warn($"ack-timeout");
            throw new BridgeException("消息确认超时，监听已停止。");
        }
        return keys.Count;
    }

    private void SignalFile(string? name)
    {
        if (wechat == null ? !SessionCache.Shards.Any(shard => name == shard || name == shard + "-wal") :
            name == null || !WeChatMessageFile.IsMatch(name))
            return;
        Interlocked.CompareExchange(ref fileEvent, Stopwatch.GetTimestamp(), 0);
        wake.Writer.TryWrite(0);
    }

    internal void SignalOverflow()
    {
        Interlocked.Exchange(ref overflow, 1);
        wake.Writer.TryWrite(0);
    }

    private async Task<JsonElement> ExchangeAsync(string type, CancellationToken token, params string[] responseTypes)
    {
        var budget = type == "query" && peers.Length > 1 ? 8 : 3;
        using var deadline = Deadline(token, TimeSpan.FromSeconds(budget));
        try
        {
            await SendAsync(new { type, session = stamp.Id, generation = stamp.Generation }, deadline.Token);
            return await ReceiveAsync(deadline.Token, responseTypes);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // A timer on the Worker's side writes every thread's stack after 45
            // seconds; this line says how long the query had been waiting. The
            // answer comes from a Worker that shut its pipes instead of one that
            // never wrote, and only the end of its process tells the two apart.
            var exit = ExitCode();
            ObserveDeath("query-timeout", exit);
            exchangeTimeout++;
            diagnostics?.Warn($"timeout command={type} budget={budget}s count={exchangeTimeout} {exit}");
            throw new BridgeException("消息 Worker 无响应，监听已停止。");
        }
    }

    /// <summary>
    /// The worker's own exit code. The handle answers with the code the system
    /// recorded even after the pipe closed, which is what tells a fault below
    /// Python (0xC0000005 and the like) from a stop; the Process object can hand
    /// back 1 for such a process instead. See <see cref="WorkerDiagnostics.Native"/>.
    /// </summary>
    private string ExitCode()
    {
        if (process is not { } child)
            return "exit=never-started";
        if (WorkerDiagnostics.Native(child) is { } code)
            return code;
        // A primary call can wait for the process to be torn down: never on the
        // thread that answers the user.
        using var cts = new CancellationTokenSource();
        var native = Task.Run(() => Plain(child), cts.Token);
        if (!native.Wait(TimeSpan.FromSeconds(2)))
            return "exit=unknown(still-running)";
        return native.Result is { } value ? $"exit={value}" : "exit=unknown(never-started)";
    }

    private static int? Plain(Process child)
    {
        try
        {
            return child.HasExited ? child.ExitCode : null;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
    private async Task SendAsync<T>(T payload, CancellationToken token)
    {
        var frame = JsonSerializer.Serialize(payload);
        if (Utf8.GetByteCount(frame) > 65_534)
            throw new BridgeException("词库或消息超过 Worker 通信大小上限。");
        await process!.StandardInput.WriteLineAsync(frame.AsMemory(), token);
        await process.StandardInput.FlushAsync(token);
    }

    private async Task<JsonElement> ReceiveAsync(CancellationToken token, params string[] expected)
    {
        try
        {
            while (true)
            {
                var line = await process!.StandardOutput.ReadLineAsync(token);
                if (line == null)
                {
                    // Read before the diagnostics are told: it is this moment, not
                    // the end of the cleanup, that says whether the Worker crashed.
                    var exit = ExitCode();
                    ObserveDeath(!attached ? $"start:{string.Join('|', expected)}" : $"stdout-closed:{string.Join('|', expected)}", exit);
                    throw new BridgeException("消息 Worker 已退出。");
                }
                if (line.Length > 512_000)
                    throw Protocol($"oversized line={line.Length} expected={string.Join('|', expected)}");
                var packet = JsonSerializer.Deserialize<JsonElement>(line);
                if (packet.GetProperty("session").GetGuid() != stamp.Id ||
                    packet.GetProperty("generation").GetInt64() != stamp.Generation)
                    continue;
                var kind = Required(packet, "type");
                if (kind == "error")
                {
                    // The Worker already printed its traceback; the code says which
                    // branch of main.py raised it.
                    diagnostics?.Warn($"error-packet code={Required(packet, "code")} expected={string.Join('|', expected)}");
                    throw new BridgeException(Required(packet, "code") switch
                    {
                        "identity" => "Worker 无法确认目标账号或会话。",
                        "runtime" => "消息 Worker 需要 Python 3.12 x64。",
                        "disk" => "磁盘空间不足，无法复制微信数据库。请清理磁盘后重试。",
                        "unsupported_version" => "不支持此版本。请确认微信 Windows 版在支持范围内（4.1.11 至 4.2.1.53）。",
                        _ => "消息数据库查询失败。"
                    });
                }
                if (!expected.Contains(kind))
                    throw Protocol($"unexpected kind={kind} expected={string.Join('|', expected)}");
                return packet;
            }
        }
        catch (Exception error) when (error is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or DecoderFallbackException)
        {
            throw Protocol($"malformed {error.GetType().Name} expected={string.Join('|', expected)}");
        }
    }

    /// <summary>
    /// The user's newest message per chat, from any device. It carries no body and is
    /// never acknowledged: the Worker already moved its own cursor past it.
    /// </summary>
    private static void AdmitReplies(JsonElement packet, Func<ChatMessage, Admission> admit)
    {
        if (!packet.TryGetProperty("replies", out var replies))
            return;
        if (replies.ValueKind != JsonValueKind.Array)
            throw Protocol();
        foreach (var reply in replies.EnumerateArray())
        {
            var conversation = Required(reply, "conversation");
            var sequence = reply.GetProperty("sequence").GetInt64();
            if (admit(new($"reply:{conversation}:{sequence}", Required(reply, "account"), conversation,
                    Direction.Outgoing, false, "", sequence)) == Admission.Closed)
                return;
        }
    }

    private static string Required(JsonElement data, string property) => data.GetProperty(property).GetString() ?? throw Protocol();
    private static BridgeException Protocol() => new("Python Worker 输出了无效的协议数据。");
    private BridgeException Protocol(string detail)
    {
        protocolRejects++;
        diagnostics?.Warn($"protocol-rejected {detail} count={protocolRejects}");
        return new("Python Worker 输出了无效的协议数据。");
    }

    private static CancellationTokenSource Deadline(CancellationToken token, TimeSpan delay)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(delay < TimeSpan.Zero ? TimeSpan.Zero : delay);
        return source;
    }

    public async ValueTask DisposeAsync()
    {
        if (stopped)
            return;
        stopped = true;
        wake.Writer.TryComplete();
        speechRequests.Writer.TryComplete();
        watcher?.Dispose();
        watcher = null;
        try
        {
            var forced = "none";
            if (process is { } child && !child.HasExited)
            {
                try
                {
                    using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(650));
                    if (attached)
                    {
                        await SendAsync(new { type = "stop", session = stamp.Id, generation = stamp.Generation }, grace.Token);
                        child.StandardInput.Close();
                        // Read until exit to let a final response drain, including a canceled query.
                        while (await child.StandardOutput.ReadLineAsync(grace.Token) != null) { }
                        await child.WaitForExitAsync(grace.Token);
                    }
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException)
                {
                    forced = error is OperationCanceledException ? "grace-timeout" : error.GetType().Name;
                }
                finally
                {
                    // The Worker may have ended on its own between the check and here.
                    try
                    {
                        if (!child.HasExited)
                        {
                            forced = forced == "none" ? "stop-only" : forced;
                            child.Kill(entireProcessTree: true);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        forced = forced == "none" ? "kill-race" : forced;
                    }
                }
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            else if (diagnostics is { IsOver: false } gone)
            {
                gone.ObserveDeath("dispose");
                forced = "already-exited";
            }
            // Ending the worker (its exit line) comes before the stderr drain is
            // waited for, so the traceback that explains a death is on disk.
            if (diagnostics is { } ended)
                await ended.EndAsync(forced, forced != "none");
        }
        finally
        {
            if (stderrDrain != null)
            {
                try { await stderrDrain.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException)
                {
                    WorkerLog.Write($"drain timeout {error.GetType().Name}");
                }
            }
            diagnostics?.Dispose();
            process?.Dispose();
            cache?.Dispose();
        }
    }
}
