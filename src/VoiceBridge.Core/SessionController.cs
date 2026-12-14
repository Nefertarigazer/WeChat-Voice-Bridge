using System.Diagnostics;
using System.Threading.Channels;

namespace VoiceBridge.Core;

public sealed class SessionController : IAsyncDisposable
{
    private const int MaxTextLength = SpeechText.MaximumLength;
    private readonly object gate = new();
    private Session? current;
    private long generation;
    private bool disposed;
    private BridgeStatus status = new(BridgeState.Idle, 0, "等待开始", null);

    public BridgeStatus Status { get { lock (gate) return status; } }
    public SessionStamp? ActiveStamp { get { lock (gate) return current?.Stamp; } }

    /// <summary>
    /// Receives one line for the diagnostics file when a session ends on an
    /// unexpected exception. The line carries the exception type and the frame
    /// that raised it, never a message body.
    /// </summary>
    public Action<string>? Diagnose { get; set; }

    // Notifications run under the state gate. Subscribers should post, never wait on a dispatcher.
    public event Action<BridgeStatus>? Changed;
    public event Action<ProcessingEvent>? Processed;
    /// <summary>The user replied in a watched chat, from any device. Never spoken.</summary>
    public event Action<ReplySignal>? Replied;
    /// <summary>An incoming message was accepted, including one merged into an earlier unread message.</summary>
    public event Action<ChatMessage>? Received;
    /// <summary>A message or reminder is done: played, skipped or failed (after its last part).</summary>
    public event Action<ChatMessage>? Finished;

    /// <summary>
    /// Messages it accepts are read as one with an earlier message of the same chat that is
    /// still waiting in the queue (privacy mode: 「微信来了 3 条消息」). Read under the state gate.
    /// </summary>
    public Func<ChatMessage, bool>? Merge { get; set; }

    /// <summary>Queue a reminder behind the messages already waiting. False when it cannot be queued.</summary>
    public bool Announce(ChatMessage reminder)
    {
        lock (gate)
        {
            if (current is not { } session || !IsRunning(session) || reminder.Kind != MessageKind.Reminder ||
                reminder.AccountId != session.Targets[0].AccountId ||
                !session.Conversations.Contains(reminder.ConversationId) ||
                string.IsNullOrWhiteSpace(reminder.Key) || string.IsNullOrWhiteSpace(reminder.Text) ||
                reminder.Text.Length > MaxTextLength)
                return false;
            if (!session.Queue.Writer.TryWrite(reminder))
            {
                Processed?.Invoke(new("队列已满，跳过提醒"));
                return false;
            }
            Set(status.State, status.Pending + 1, status.Activity, null);
            return true;
        }
    }

    public bool Start(Target target, bool consent, int capacity, bool preview,
        Func<IMessageSource> sourceFactory, ISpeech speech, IPlayer player,
        Func<ChatMessage, CancellationToken, Task<string>>? prepareSpeech = null,
        Func<ChatMessage, bool>? admitFilter = null) =>
        Start(new[] { target }, consent, capacity, preview, sourceFactory, speech, player, prepareSpeech, admitFilter);

    public bool Start(IReadOnlyList<Target> targets, bool consent, int capacity, bool preview,
        Func<IMessageSource> sourceFactory, ISpeech speech, IPlayer player,
        Func<ChatMessage, CancellationToken, Task<string>>? prepareSpeech = null,
        Func<ChatMessage, bool>? admitFilter = null)
    {
        lock (gate)
        {
            if (disposed || status.State != BridgeState.Idle)
                return false;
            var selected = targets.ToArray();
            if (!consent || selected.Length is < 1 or > 8 || capacity is < 1 or > 100 ||
                selected.Any(target => string.IsNullOrWhiteSpace(target.AccountId) ||
                    string.IsNullOrWhiteSpace(target.ConversationId) || target.AccountId.Contains('\0') ||
                    target.ConversationId.Contains('\0') || target.ConversationId.EndsWith("@chatroom", StringComparison.Ordinal)) ||
                selected.Select(target => target.AccountId).Distinct(StringComparer.Ordinal).Count() != 1 ||
                selected.Select(target => target.ConversationId).Distinct(StringComparer.Ordinal).Count() != selected.Length)
                throw new BridgeException("请选择同一账号下的 1–8 个不同的一对一联系人，并确认授权与队列容量。");

            var session = new Session(new(Guid.NewGuid(), ++generation), selected, capacity, preview, speech, player,
                prepareSpeech, admitFilter);
            current = session;
            Set(BridgeState.Starting, 0, "正在建立消息基线", null);
            session.Completion = Task.Run(() => SuperviseAsync(session, sourceFactory));
            return true;
        }
    }

    public Task EndAsync()
    {
        lock (gate)
        {
            if (current is not { } session)
                return Task.CompletedTask;
            BeginStop(session);
            return session.Completion;
        }
    }

    public bool Reset()
    {
        lock (gate)
        {
            if (status.State != BridgeState.Error || current != null)
                return false;
            Set(BridgeState.Idle, 0, "等待开始", null);
            return true;
        }
    }

    public void SetPreview(bool preview)
    {
        lock (gate)
            if (current is { } session) session.Preview = preview;
    }

    public void SkipCurrent()
    {
        lock (gate)
        {
            if (status.State != BridgeState.Running || current is not { Utterance: { } utterance } ||
                utterance.IsCancellationRequested)
                return;
            current.Skipped.Add(current.CurrentKey ?? "");
            if (current.Prefetched is { } pending && pending.Key == current.CurrentKey) _ = pending.Stop.CancelAsync();
            current.UtteranceCancellation = utterance.CancelAsync();
        }
    }

    public void ClearQueue()
    {
        lock (gate)
        {
            if (status.State != BridgeState.Running || current is not { } session)
                return;
            ++session.QueueEpoch;
            session.Chunks.Clear();
            session.Merging.Clear();
            if (session.Prefetched is { } pending) _ = pending.Stop.CancelAsync();
            while (session.Queue.Reader.TryRead(out _)) { }
            Set(status.State, 0, status.Activity, status.Error);
            Processed?.Invoke(new("已清空待播队列"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        await EndAsync();
    }

    private async Task SuperviseAsync(Session session, Func<IMessageSource> sourceFactory)
    {
        IMessageSource? source = null;
        Task producer = Task.CompletedTask;
        Task consumer = Task.CompletedTask;
        string? error = null;
        try
        {
            session.Token.ThrowIfCancellationRequested();
            source = sourceFactory();
            await source.PrepareAsync(session.Stamp, session.Targets[0], session.Token);
            lock (gate)
            {
                session.Token.ThrowIfCancellationRequested();
                if (status.State != BridgeState.Starting || session.Stamp.Generation != generation)
                    return;
                consumer = Task.Run(() => ConsumeAsync(session));
                Set(BridgeState.Running, 0, "等待新消息", null);
            }
            producer = source.RunAsync(message => Admit(session, message), session.Token);
            var first = await Task.WhenAny(producer, consumer);
            await first;
            if (!session.Token.IsCancellationRequested)
                error = "消息读取或语音处理提前退出。";
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
        catch (BridgeException exception) { if (!session.Token.IsCancellationRequested) error = exception.Message; }
        catch (Exception exception)
        {
            if (!session.Token.IsCancellationRequested)
            {
                error = "会话遇到异常，已停止。";
                Diagnose?.Invoke(Describe(exception));
            }
        }
        finally
        {
            lock (gate) BeginStop(session);
            // A failure raised by the run itself was already turned into the
            // sentence the window shows. Awaiting it here again must not take the
            // end of the session with it: an expected exception would pass the
            // filter below and leave the session in Stopping for good.
            try { await producer; }
            catch (Exception exception) when (!IsExpected(exception)) { Diagnose?.Invoke(Describe(exception, "producer")); }
            catch (Exception) { }
            if (source != null)
            {
                try { await source.DisposeAsync(); }
                catch (Exception exception) when (!IsExpected(exception))
                {
                    error ??= "消息 Worker 或临时文件清理失败。";
                    Diagnose?.Invoke(Describe(exception, "cleanup"));
                }
            }
            try { await consumer; }
            catch (Exception exception) when (!IsExpected(exception))
            {
                Diagnose?.Invoke(Describe(exception, "consumer"));
            }
            try { await Task.WhenAll(session.Cancellation, session.AudioStop); }
            catch (Exception exception) when (!IsExpected(exception))
            {
                error ??= "会话取消回调失败。";
                Diagnose?.Invoke(Describe(exception, "cancel"));
            }
            lock (gate)
            {
                session.Stop.Dispose();
                current = null;
                Set(error == null ? BridgeState.Idle : BridgeState.Error, 0,
                    error == null ? "等待开始" : "会话已停止", error);
            }
        }
    }

    /// <summary>
    /// A failure the session reports in the window already (the worker's own
    /// error packet, a stop the user asked for) is not an unexpected exception:
    /// the diagnostics file has the worker's side of it and nothing is blamed on
    /// the host.
    /// </summary>
    private static bool IsExpected(Exception exception) =>
        exception is OperationCanceledException or BridgeException;

    private void BeginStop(Session session)
    {
        if (current != session || status.State == BridgeState.Stopping)
            return;
        ++generation;
        Set(BridgeState.Stopping, 0, "正在停止播放并释放 Worker", null);
        session.Queue.Writer.TryComplete();
        session.Cancellation = session.Stop.CancelAsync();
        session.AudioStop = Task.Run(session.Player.Stop);
        while (session.Queue.Reader.TryRead(out _)) { }
        session.Merging.Clear();
    }

    private Admission Admit(Session session, ChatMessage message)
    {
        var receivedAt = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (!IsRunning(session))
                return Admission.Closed;
            if (message.AccountId != session.Targets[0].AccountId)
                throw new BridgeException("检测到账号变化，监听已停止。", true);
            if (message.Direction == Direction.Outgoing)
            {
                if (session.Conversations.Contains(message.ConversationId))
                    Replied?.Invoke(new(message.ConversationId, message.Sequence));
                return Admission.Ignored;
            }
            if (!session.Conversations.Contains(message.ConversationId) ||
                session.AdmitFilter is { } admit && !admit(message) ||
                message.Direction != Direction.Incoming || !message.IsText || string.IsNullOrWhiteSpace(message.Text))
                return Admission.Ignored;
            if (string.IsNullOrWhiteSpace(message.Key))
                throw new BridgeException("消息缺少可验证的标识，监听已停止。", true);
            if (!session.Seen.Add(message.AccountId + "\0" + message.ConversationId + "\0" + message.Key))
                return Admission.Duplicate;
            if (session.Seen.Count > 100_000)
                throw new BridgeException("本次会话消息数已达上限，请重新开始。", true);
            var merging = message.Text.Length <= MaxTextLength && Merge is { } merge && merge(message);
            if (merging && session.Merging.TryGetValue(message.ConversationId, out var group))
                group.Count++;
            else
            {
                if (message.Text.Length > MaxTextLength || !session.Queue.Writer.TryWrite(message))
                {
                    Processed?.Invoke(new(message.Text.Length > MaxTextLength ? "跳过超长消息" : "队列已满，跳过新消息"));
                    return Admission.Dropped;
                }
                if (merging) session.Merging[message.ConversationId] = new(message);
                Set(status.State, status.Pending + 1, status.Activity, null);
            }
            Received?.Invoke(message);
            var preview = session.Preview ? string.Concat(message.Text.EnumerateRunes().Take(60)) : null;
            Processed?.Invoke(new("已接收", preview, message.FixtureDetectionMs, message.QueryMs,
                message.ConversationId));
            if (message.FileEventAt is { } eventAt)
                Processed?.Invoke(new("文件通知 → 接收", Milliseconds: Stopwatch.GetElapsedTime(eventAt, receivedAt).TotalMilliseconds));
            if (message.QueryRequestedAt is { } queryAt)
                Processed?.Invoke(new("查询请求 → 接收", Milliseconds: Stopwatch.GetElapsedTime(queryAt, receivedAt).TotalMilliseconds));
            return Admission.Accepted;
        }
    }

    private sealed record Chunk(ChatMessage Message, string Text, ISpeech Speech);
    private static string MessageIdentity(ChatMessage message) => message.AccountId + "\0" + message.ConversationId + "\0" + message.Key;
    private sealed class MergeGroup(ChatMessage first)
    {
        public ChatMessage First { get; } = first;
        public int Count { get; set; } = 1;
    }
    private sealed class Work(ChatMessage message, long epoch, CancellationToken token)
    {
        public string Key => MessageIdentity(message);
        public ChatMessage Message => message;
        public long Epoch => epoch;
        /// <summary>A later part of a long text: the cue already played before the first part.</summary>
        public bool Continuation { get; init; }
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        public Task<AudioData> Audio { get; set; } = null!;
        public long SentAt { get; set; }
    }

    private async Task<Work?> NextAsync(Session session)
    {
        while (!session.Token.IsCancellationRequested)
        {
            Work? work = null;
            Chunk? chunk = null;
            lock (gate)
            {
                if (!IsRunning(session)) return null;
                while (session.Chunks.TryDequeue(out var candidate))
                    if (!session.Skipped.Contains(MessageIdentity(candidate.Message))) { chunk = candidate; break; }
                if (chunk != null) work = new(chunk.Message, session.QueueEpoch, session.Token) { Continuation = true };
                else if (session.Queue.Reader.TryRead(out var message))
                {
                    // Taking the message closes its group: later ones start a new announcement.
                    if (session.Merging.TryGetValue(message.ConversationId, out var group) &&
                        ReferenceEquals(group.First, message))
                    {
                        session.Merging.Remove(message.ConversationId);
                        if (group.Count > 1) message = message with { Merged = group.Count };
                    }
                    work = new(message, session.QueueEpoch, session.Token);
                    Set(status.State, Math.Max(0, status.Pending - 1), status.Activity, null);
                }
                if (work != null) session.Prefetched = work;
            }
            if (work != null)
            {
                work.Audio = BuildAudioAsync(session, work, chunk);
                return work;
            }
            if (!await session.Queue.Reader.WaitToReadAsync(session.Token)) return null;
        }
        return null;
    }

    private async Task<AudioData> BuildAudioAsync(Session session, Work work, Chunk? chunk)
    {
        var token = work.Stop.Token;
        var speech = chunk?.Speech ?? session.Speech;
        var text = chunk?.Text;
        if (text == null)
        {
            // A reminder is composed by the app and already final; only chat text is re-rendered.
            text = session.PrepareSpeech is null || work.Message.Kind == MessageKind.Reminder
                ? work.Message.Text : await session.PrepareSpeech(work.Message, token);
            token.ThrowIfCancellationRequested();
            if (speech is IMessageSpeechResolver resolver)
            {
                var resolved = resolver.Resolve(work.Message, text);
                speech = resolved.Speech; text = resolved.Text;
            }
            if (string.IsNullOrWhiteSpace(text)) throw new BridgeException("消息没有可朗读文字。");
            if (text.Length > MaxTextLength) throw new BridgeException("跳过超长消息（超过两万字）");
            var parts = SpeechText.Split(text).ToArray();
            lock (gate)
            {
                if (!IsRunning(session) || work.Epoch != session.QueueEpoch || session.Skipped.Contains(work.Key))
                    throw new OperationCanceledException(token);
                foreach (var part in parts.Skip(1)) session.Chunks.Enqueue(new(work.Message, part, speech));
            }
            text = parts[0];
            if (parts.Length > 1) Record(session, new($"长文分为 {parts.Length} 段朗读"));
        }
        token.ThrowIfCancellationRequested();
        if (IsStaleReminder(session, work.Message))
            return new([]);
        work.SentAt = Stopwatch.GetTimestamp();
        void FirstAudio() => Record(session, new("收到首个有效音频帧", Milliseconds: Stopwatch.GetElapsedTime(work.SentAt).TotalMilliseconds));
        return speech is IMessageSpeech routed
            ? await routed.SynthesizeAsync(work.Message, text, FirstAudio, token)
            : await speech.SynthesizeAsync(text, FirstAudio, token);
    }

    private static bool IsStaleReminder(Session session, ChatMessage message) =>
        message.Kind == MessageKind.Reminder && session.AdmitFilter is { } filter && !filter(message);

    private async Task ConsumeAsync(Session session)
    {
        Task<Work?>? next = null;
        try
        {
            while (true)
            {
                var work = await (next ?? NextAsync(session));
                next = null;
                if (work == null) return;
                var utterance = work.Stop;
                lock (gate)
                {
                    session.Utterance = utterance;
                    session.CurrentKey = work.Key;
                    if (ReferenceEquals(session.Prefetched, work)) session.Prefetched = null;
                    if (work.Epoch != session.QueueEpoch || session.Skipped.Contains(work.Key)) _ = utterance.CancelAsync();
                    if (IsRunning(session)) Set(status.State, status.Pending, "正在合成", null);
                }
                try
                {
                    var audio = await work.Audio;
                    utterance.Token.ThrowIfCancellationRequested();
                    if (IsStaleReminder(session, work.Message))
                        continue;
                    // One look-ahead request overlaps playback. Audio remains bounded and playback is sequential.
                    next = NextAsync(session);
                    if (!work.Continuation && work.Message.Cue is { } cue)
                        await session.Player.PlayAsync(cue, action =>
                        {
                            lock (gate)
                            {
                                if (!IsRunning(session) || utterance.IsCancellationRequested ||
                                    IsStaleReminder(session, work.Message)) return false;
                                action();
                                return true;
                            }
                        }, utterance.Token);
                    utterance.Token.ThrowIfCancellationRequested();
                    if (IsStaleReminder(session, work.Message))
                        continue;
                    long started = 0;
                    await session.Player.PlayAsync(audio, action =>
                    {
                        lock (gate)
                        {
                            if (!IsRunning(session) || utterance.IsCancellationRequested ||
                                IsStaleReminder(session, work.Message)) return false;
                            action(); started = Stopwatch.GetTimestamp();
                            Set(status.State, status.Pending, "正在播放", null);
                            Processed?.Invoke(new("已向音频设备提交播放", Milliseconds: Stopwatch.GetElapsedTime(work.SentAt, started).TotalMilliseconds));
                            return true;
                        }
                    }, utterance.Token);
                    if (started != 0 && !utterance.IsCancellationRequested)
                        Record(session, new("播放完成", Milliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds));
                }
                catch (OperationCanceledException) when (utterance.IsCancellationRequested || work.Epoch != session.QueueEpoch) { }
                catch (BridgeException exception) when (!exception.Fatal) { Record(session, new(exception.Message)); }
                finally
                {
                    Task skipped;
                    lock (gate)
                    {
                        session.Utterance = null; session.CurrentKey = null;
                        skipped = session.UtteranceCancellation; session.UtteranceCancellation = Task.CompletedTask;
                        if (IsRunning(session))
                        {
                            Set(status.State, status.Pending, "等待新消息", null);
                            if (!session.Chunks.Any(part => MessageIdentity(part.Message) == work.Key))
                                Finished?.Invoke(work.Message);
                        }
                    }
                    try { await skipped; } finally { utterance.Dispose(); }
                }
            }
        }
        finally
        {
            lock (gate) BeginStop(session);
            if (next != null)
            {
                var pending = await next;
                if (pending != null)
                {
                    await pending.Stop.CancelAsync();
                    try { await pending.Audio; } catch (Exception) { }
                    pending.Stop.Dispose();
                }
            }
        }
    }

    private bool IsRunning(Session session) =>
        status.State == BridgeState.Running && current == session && generation == session.Stamp.Generation;

    /// <summary>
    /// One diagnostics line for an exception that ended or interrupted a session:
    /// where it was caught, its type, and the deepest frame in our own code. The
    /// exception message is left out because it can quote chat text.
    /// </summary>
    internal static string Describe(Exception exception, string stage = "session")
    {
        var origin = "";
        try
        {
            var frames = new System.Diagnostics.StackTrace(exception, fNeedFileInfo: false).GetFrames();
            var frame = frames?.FirstOrDefault(item => item.GetMethod()?.DeclaringType?.Assembly == typeof(SessionController).Assembly);
            if (frame?.GetMethod() is { } method)
                origin = $" at {method.DeclaringType?.Name}.{method.Name}";
        }
        catch (Exception)
        {
            // A stack trace is a convenience, never a reason to lose the line.
        }
        return $"session-exception stage={stage} type={exception.GetType().FullName}{origin}";
    }

    private void Record(Session session, ProcessingEvent result)
    {
        lock (gate)
            if (IsRunning(session))
                Processed?.Invoke(result);
    }

    private void Set(BridgeState state, int pending, string activity, string? error)
    {
        status = new(state, pending, activity, error);
        Changed?.Invoke(status);
    }

    private sealed class Session(SessionStamp stamp, Target[] targets, int capacity, bool preview,
        ISpeech speech, IPlayer player, Func<ChatMessage, CancellationToken, Task<string>>? prepareSpeech,
        Func<ChatMessage, bool>? admitFilter)
    {
        public SessionStamp Stamp { get; } = stamp;
        public Target[] Targets { get; } = targets;
        /// <summary>Re-checked per message so a peer removed while running is ignored without rebuilding the baseline.</summary>
        public Func<ChatMessage, bool>? AdmitFilter { get; } = admitFilter;
        public HashSet<string> Conversations { get; } = targets.Select(target => target.ConversationId).ToHashSet(StringComparer.Ordinal);
        public bool Preview { get; set; } = preview;
        public ISpeech Speech { get; } = speech;
        public Func<ChatMessage, CancellationToken, Task<string>>? PrepareSpeech { get; } = prepareSpeech;
        public IPlayer Player { get; } = player;
        public CancellationTokenSource Stop { get; } = new();
        public CancellationToken Token => Stop.Token;
        public Task Completion { get; set; } = Task.CompletedTask;
        public Task Cancellation { get; set; } = Task.CompletedTask;
        public Task AudioStop { get; set; } = Task.CompletedTask;
        public Channel<ChatMessage> Queue { get; } = Channel.CreateBounded<ChatMessage>(new BoundedChannelOptions(capacity)
        {
            SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });
        public Queue<Chunk> Chunks { get; } = new();
        /// <summary>Per chat, the queued privacy announcement later messages are merged into.</summary>
        public Dictionary<string, MergeGroup> Merging { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Skipped { get; } = new(StringComparer.Ordinal);
        public long QueueEpoch { get; set; }
        public Work? Prefetched { get; set; }
        public string? CurrentKey { get; set; }
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
        public CancellationTokenSource? Utterance { get; set; }
        public Task UtteranceCancellation { get; set; } = Task.CompletedTask;
    }
}
