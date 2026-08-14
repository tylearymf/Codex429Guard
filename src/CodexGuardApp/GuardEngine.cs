using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexGuard
{
    internal enum GuardLogLevel
    {
        Info,
        Warning,
        Error,
        Success
    }

    internal sealed class GuardLogEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public GuardLogLevel Level { get; set; }
        public string Message { get; set; }
    }

    internal sealed class GuardStatusEventArgs : EventArgs
    {
        public bool Running { get; set; }
        public int PendingCount { get; set; }
        public string ActiveSessionId { get; set; }
        public string LastEvent { get; set; }
        public DateTime? NextRetryLocal { get; set; }
        public string SessionsRoot { get; set; }
    }

    internal sealed class PendingRetry
    {
        public string SessionId { get; set; }
        public string EventKey { get; set; }
        public string FilePath { get; set; }
        public DateTime DueUtc { get; set; }
        public int AttemptNumber { get; set; }
        public int LocalFailures { get; set; }
        public CodexEventKind TriggerKind { get; set; }
    }

    internal sealed class ReadResult
    {
        public long Offset { get; set; }
        public List<string> Lines { get; set; }
    }

    /// <summary>
    /// 后台读取 Codex JSONL、调度固定间隔重试并通过 AppServerBridge 补发消息。
    /// 整个循环运行在线程池，不阻塞 WPF 界面线程。
    /// </summary>
    internal sealed class GuardEngine : IDisposable
    {
        private const int MaximumReadChunk = 64 * 1024 * 1024;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly Regex SessionIdPattern = new Regex(
            @"(?i)([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.jsonl$",
            RegexOptions.Compiled);

        private readonly object lifecycleLock = new object();
        private readonly string runtimeDirectory;
        private readonly string statePath;
        private readonly string logPath;
        private CancellationTokenSource cancellation;
        private Task loopTask;
        private GuardConfig config;
        private string codexHome;
        private string sessionsRoot;
        private Dictionary<string, long> offsets;
        private Dictionary<string, int> attempts;
        private Dictionary<string, PendingRetry> pending;
        private HashSet<string> seenEvents;
        private string activeSessionId;
        private string lastEvent;
        private volatile string uiLanguage;
        private bool stateDirty;
        private volatile bool running;

        public GuardEngine()
        {
            runtimeDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Codex429Guard");
            statePath = Path.Combine(runtimeDirectory, "gui-state.json");
            logPath = Path.Combine(runtimeDirectory, "guard.log");
            offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            attempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            pending = new Dictionary<string, PendingRetry>(StringComparer.OrdinalIgnoreCase);
            seenEvents = new HashSet<string>(StringComparer.Ordinal);
            uiLanguage = LanguageText.Chinese;
            lastEvent = T("等待事件", "Waiting");
            activeSessionId = string.Empty;
        }

        public event EventHandler<GuardLogEventArgs> LogReceived;
        public event EventHandler<GuardStatusEventArgs> StatusChanged;

        public bool IsRunning
        {
            get { return running; }
        }

        /// <summary>
        /// 使用一份不可变配置快照启动监控。调用前由界面完成输入验证和配置保存。
        /// </summary>
        public void Start(GuardConfig newConfig)
        {
            lock (lifecycleLock)
            {
                if (running)
                    return;
                config = newConfig.Clone();
                uiLanguage = LanguageText.Normalize(config.UiLanguage);
                codexHome = config.GetCodexHome();
                sessionsRoot = config.GetSessionsRoot();
                cancellation = new CancellationTokenSource();
                running = true;
                loopTask = Task.Run(() => RunLoopAsync(cancellation.Token));
            }
            RaiseStatus();
        }

        /// <summary>
        /// 请求循环安全停止并等待状态落盘，不会中断已经交给 Codex App 的执行轮次。
        /// </summary>
        public async Task StopAsync()
        {
            Task task;
            lock (lifecycleLock)
            {
                if (!running && loopTask == null)
                    return;
                if (cancellation != null)
                    cancellation.Cancel();
                task = loopTask;
            }

            if (task != null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        /// <summary>
        /// 探测 App 通道，供 GUI 的“测试 App 通道”按钮使用。
        /// </summary>
        public Task<List<AppProbe>> ProbeAsync()
        {
            return Task.Run(() => AppServerBridge.Probe());
        }

        public void SetUiLanguage(string language)
        {
            uiLanguage = LanguageText.Normalize(language);
            lock (lifecycleLock)
            {
                if (config != null)
                    config.UiLanguage = uiLanguage;
                if (string.Equals(lastEvent, "等待事件", StringComparison.Ordinal) ||
                    string.Equals(lastEvent, "Waiting", StringComparison.Ordinal))
                    lastEvent = T("等待事件", "Waiting");
            }
            RaiseStatus();
        }

        private async Task RunLoopAsync(CancellationToken token)
        {
            try
            {
                Directory.CreateDirectory(runtimeDirectory);
                ResetMemoryState();
                LoadState();
                InitializeExistingFiles();
                string types = (config.Detect429 ? "429" : string.Empty) +
                               (config.Detect429 && config.DetectCapacity ? " + " : string.Empty) +
                               (config.DetectCapacity ? "capacity" : string.Empty);
                if (string.IsNullOrEmpty(types))
                    types = T("无（两个识别项均未勾选）", "none (both options are disabled)");
                WriteLog(GuardLogLevel.Info,
                    T("监控已启动；识别 ", "Monitoring started; detecting ") + types +
                    T("；固定间隔 ", "; fixed interval ") + config.RetryIntervalSeconds +
                    T(" 秒；次数 ", " seconds; attempts ") +
                    (config.MaxAttempts == -1 ? T("无限", "unlimited") : config.MaxAttempts.ToString()) +
                    T("；Goal 自动恢复", "; Goal recovery ") +
                    (config.ResumeGoalOnTrigger
                        ? T("已开启（paused/blocked）", "enabled (paused/blocked)")
                        : T("已关闭", "disabled")) + T("。", "."));

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    ScanSessionFiles();
                    ProcessNextDueRetry(token);
                    if (stateDirty)
                    {
                        SaveState();
                        stateDirty = false;
                    }
                    RaiseStatus();
                    await Task.Delay(TimeSpan.FromSeconds(config.PollSeconds), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                WriteLog(GuardLogLevel.Info, T("监控已停止。", "Monitoring stopped."));
            }
            catch (Exception exception)
            {
                WriteLog(GuardLogLevel.Error, T("监控异常退出：", "Monitoring stopped unexpectedly: ") + exception.Message);
            }
            finally
            {
                try
                {
                    SaveState();
                }
                catch (Exception exception)
                {
                    WriteLog(GuardLogLevel.Warning,
                        T("停止时保存状态失败：", "Failed to save state while stopping: ") + exception.Message);
                }

                lock (lifecycleLock)
                {
                    running = false;
                    if (cancellation != null)
                    {
                        cancellation.Dispose();
                        cancellation = null;
                    }
                    loopTask = null;
                }
                activeSessionId = string.Empty;
                RaiseStatus();
            }
        }

        private void ResetMemoryState()
        {
            offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            attempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            pending = new Dictionary<string, PendingRetry>(StringComparer.OrdinalIgnoreCase);
            seenEvents = new HashSet<string>(StringComparer.Ordinal);
            activeSessionId = string.Empty;
            lastEvent = T("等待事件", "Waiting");
            stateDirty = false;
        }

        private void InitializeExistingFiles()
        {
            foreach (string filePath in EnumerateSessionFiles())
            {
                string id = GetSessionId(filePath);
                if (!ShouldMonitor(id) || offsets.ContainsKey(filePath))
                    continue;
                offsets[filePath] = config.IncludeExisting ? 0L : new FileInfo(filePath).Length;
                stateDirty = true;
            }
        }

        private void ScanSessionFiles()
        {
            foreach (string filePath in EnumerateSessionFiles())
            {
                string id = GetSessionId(filePath);
                if (!ShouldMonitor(id))
                    continue;

                long offset;
                if (!offsets.TryGetValue(filePath, out offset))
                {
                    // 启动后首次出现的文件属于新任务，必须从字节 0 读取才能看到它的首个完成事件。
                    offset = 0L;
                    offsets[filePath] = offset;
                }

                ReadResult read;
                try
                {
                    read = ReadNewCompleteLines(filePath, offset);
                }
                catch (Exception exception)
                {
                    WriteLog(GuardLogLevel.Warning,
                        T("读取任务文件失败，稍后重试：", "Failed to read a task file; retrying later: ") + exception.Message);
                    continue;
                }

                if (read.Offset != offset)
                {
                    offsets[filePath] = read.Offset;
                    stateDirty = true;
                }

                foreach (string line in read.Lines)
                {
                    CodexEvent item = CodexEventParser.Parse(line);
                    if (item == null)
                        continue;
                    HandleEvent(id, filePath, item);
                    stateDirty = true;
                }
            }
        }

        private void HandleEvent(string sessionId, string filePath, CodexEvent item)
        {
            switch (item.Kind)
            {
                case CodexEventKind.UserMessage:
                    RegisterUserMessage(sessionId, item.ClientId);
                    break;
                case CodexEventKind.Success:
                case CodexEventKind.OtherFailure:
                    ResetSession(sessionId, false);
                    break;
                case CodexEventKind.RateLimit429:
                    if (config.Detect429)
                        RegisterRetry(sessionId, filePath, item);
                    else
                        ResetSession(sessionId, false);
                    break;
                case CodexEventKind.ModelCapacity:
                    if (config.DetectCapacity)
                        RegisterRetry(sessionId, filePath, item);
                    else
                        ResetSession(sessionId, false);
                    break;
            }
        }

        private void RegisterRetry(string sessionId, string filePath, CodexEvent item)
        {
            string eventKey = sessionId + "|" + item.TurnId + "|" + item.Timestamp + "|" + item.Kind;
            if (seenEvents.Contains(eventKey))
                return;
            seenEvents.Add(eventKey);

            int attempt = attempts.ContainsKey(sessionId) ? attempts[sessionId] + 1 : 1;
            attempts[sessionId] = attempt;
            string label = item.Kind == CodexEventKind.ModelCapacity ? "capacity" : "429";
            lastEvent = label + " · " + ShortId(sessionId);

            if (config.MaxAttempts != -1 && attempt > config.MaxAttempts)
            {
                pending.Remove(sessionId);
                WriteLog(GuardLogLevel.Error,
                    T("任务 ", "Task ") + ShortId(sessionId) +
                    T(" 再次出现 ", " encountered ") + label +
                    T("，已达到最多 ", " again and reached the maximum of ") + config.MaxAttempts +
                    T(" 次，本轮停止自动回复。", " attempts; automatic replies are stopped for this run."));
                return;
            }

            pending[sessionId] = new PendingRetry
            {
                SessionId = sessionId,
                EventKey = eventKey,
                FilePath = filePath,
                DueUtc = DateTime.UtcNow.AddSeconds(config.RetryIntervalSeconds),
                AttemptNumber = attempt,
                LocalFailures = 0,
                TriggerKind = item.Kind
            };
            string total = config.MaxAttempts == -1 ? "∞" : config.MaxAttempts.ToString();
            WriteLog(GuardLogLevel.Warning,
                T("识别到任务 ", "Detected ") + label + T("：任务 ", " for task ") + ShortId(sessionId) +
                T("；第 ", "; automatic reply ") + attempt + "/" + total +
                T(" 次将在 ", " will run in ") + config.RetryIntervalSeconds + T(" 秒后执行。", " seconds."));
        }

        private void RegisterUserMessage(string sessionId, string clientId)
        {
            if (!string.IsNullOrEmpty(clientId) && clientId.StartsWith("guard-message-", StringComparison.OrdinalIgnoreCase))
                return;

            bool hadState = pending.ContainsKey(sessionId) || attempts.ContainsKey(sessionId);
            pending.Remove(sessionId);
            attempts.Remove(sessionId);
            if (hadState)
            {
                lastEvent = T("人工消息 · ", "Manual message · ") + ShortId(sessionId);
                WriteLog(GuardLogLevel.Info,
                    T("任务 ", "Task ") + ShortId(sessionId) +
                    T(" 收到人工消息，已取消待回复并重置次数，避免重复发送。",
                      " received a manual message; pending replies were cancelled and the counter was reset."));
            }
        }

        private void ResetSession(string sessionId, bool writeLog)
        {
            bool hadState = pending.ContainsKey(sessionId) || attempts.ContainsKey(sessionId);
            pending.Remove(sessionId);
            attempts.Remove(sessionId);
            if (writeLog && hadState)
                WriteLog(GuardLogLevel.Info,
                    T("任务 ", "Task ") + ShortId(sessionId) +
                    T(" 已恢复，重试次数已清零。", " recovered; the retry counter was reset."));
        }

        private void ProcessNextDueRetry(CancellationToken token)
        {
            PendingRetry item = pending.Values
                .Where(value => value.DueUtc <= DateTime.UtcNow)
                .OrderBy(value => value.DueUtc)
                .FirstOrDefault();
            if (item == null)
                return;

            activeSessionId = item.SessionId;
            RaiseStatus();
            try
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(item.FilePath))
                    throw new FileNotFoundException(T("目标任务文件不存在。", "The target task file does not exist."), item.FilePath);

                long confirmationOffset = new FileInfo(item.FilePath).Length;
                string clientId = "guard-message-" + Guid.NewGuid().ToString("N");
                GoalStateSnapshot goalBefore = null;
                bool resumeGoal = false;
                if (config.ResumeGoalOnTrigger)
                {
                    goalBefore = GoalStateStore.Read(codexHome, item.SessionId);
                    resumeGoal = goalBefore.ShouldResume;
                    LogGoalDecision(item.SessionId, goalBefore);
                }
                else
                {
                    WriteLog(GuardLogLevel.Info,
                        T("任务 ", "Task ") + ShortId(item.SessionId) +
                        T(" 的 Goal 自动恢复已关闭，本次仅补发回复。",
                          " has Goal recovery disabled; only the reply will be sent."));
                }

                DispatchResult dispatch = resumeGoal
                    ? AppServerBridge.ResumeGoalAndSend(item.SessionId, clientId, config.ReplyText)
                    : AppServerBridge.Send(item.SessionId, clientId, config.ReplyText);
                if (dispatch.Dispatched <= 0)
                    throw new InvalidOperationException(T(
                        "没有找到正在运行的 Codex App app-server 通道。",
                        "No running Codex App app-server channel was found."));

                bool confirmed = ConfirmMessage(item.FilePath, confirmationOffset, clientId, token);
                if (!confirmed)
                    throw new InvalidOperationException(T(
                        "App 通道已接收请求，但 5 秒内未在目标任务确认唯一消息 ID。",
                        "The App channel accepted the request, but the unique message ID was not confirmed in the target task within 5 seconds."));

                bool goalRestored = false;
                if (resumeGoal)
                {
                    GoalStateSnapshot goalAfter = GoalStateStore.Read(codexHome, item.SessionId);
                    goalRestored = goalAfter.Available && goalAfter.Exists &&
                                   string.Equals(goalAfter.Status, "active", StringComparison.OrdinalIgnoreCase);
                    if (goalRestored)
                    {
                        WriteLog(GuardLogLevel.Success,
                            T("任务 ", "Task ") + ShortId(item.SessionId) +
                            T(" 的 Goal 已从 ", " Goal was restored from ") + goalBefore.Status +
                            T(" 恢复为 active。", " to active."));
                    }
                    else
                    {
                        string current = !goalAfter.Available
                            ? goalAfter.Error
                            : (goalAfter.Exists
                                ? T("当前状态 ", "current status: ") + goalAfter.Status
                                : T("Goal 已不存在", "Goal no longer exists"));
                        WriteLog(GuardLogLevel.Warning,
                            T("任务 ", "Task ") + ShortId(item.SessionId) +
                            T(" 已补发，但未能确认 Goal 恢复为 active：",
                              " received the reply, but Goal recovery to active could not be confirmed: ") +
                            current + T("。", "."));
                    }
                }

                pending.Remove(item.SessionId);
                lastEvent = (goalRestored
                    ? T("目标已恢复并回复 · ", "Goal restored and replied · ")
                    : T("已回复 · ", "Replied · ")) + ShortId(item.SessionId);
                WriteLog(GuardLogLevel.Success,
                    T("已在 Codex App 原任务 ", "Replied in the original Codex App task ") +
                    ShortId(item.SessionId) + T(" 中回复「", ": \"") + OneLine(config.ReplyText) + T("」。", "\"."));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                item.LocalFailures++;
                if (item.LocalFailures >= 3)
                {
                    pending.Remove(item.SessionId);
                    WriteLog(GuardLogLevel.Error,
                        T("任务 ", "Task ") + ShortId(item.SessionId) +
                        T(" 的本地 App 补发连续失败 3 次，已停止本次尝试：",
                          " failed three consecutive local App sends; this attempt was stopped: ") + exception.Message);
                }
                else
                {
                    item.DueUtc = DateTime.UtcNow.AddSeconds(Math.Max(5, config.RetryIntervalSeconds));
                    WriteLog(GuardLogLevel.Warning,
                        T("任务 ", "Task ") + ShortId(item.SessionId) +
                        T(" 的 App 补发失败，将按设定间隔重试（",
                          " App send failed and will retry after the configured interval (") +
                        item.LocalFailures + T("/3）：", "/3): ") + exception.Message);
                }
            }
            finally
            {
                activeSessionId = string.Empty;
                stateDirty = true;
                RaiseStatus();
            }
        }

        private void LogGoalDecision(string sessionId, GoalStateSnapshot goal)
        {
            string shortId = ShortId(sessionId);
            if (!goal.Available)
            {
                WriteLog(GuardLogLevel.Warning,
                    T("任务 ", "Task ") + shortId +
                    T(" 的 Goal 状态无法读取，将仅补发回复：",
                      " Goal status could not be read; only the reply will be sent: ") + goal.Error);
                return;
            }
            if (!goal.Exists)
            {
                WriteLog(GuardLogLevel.Info,
                    T("任务 ", "Task ") + shortId +
                    T(" 未设置 Goal，将直接补发回复。", " has no Goal; the reply will be sent directly."));
                return;
            }
            if (goal.ShouldResume)
            {
                WriteLog(GuardLogLevel.Info,
                    T("任务 ", "Task ") + shortId + T(" 的 Goal 状态为 ", " Goal status is ") + goal.Status +
                    T("，将先恢复为 active 再补发回复。", "; it will be restored to active before sending the reply."));
                return;
            }
            if (string.Equals(goal.Status, "active", StringComparison.OrdinalIgnoreCase))
            {
                WriteLog(GuardLogLevel.Info,
                    T("任务 ", "Task ") + shortId +
                    T(" 的 Goal 已为 active，无需恢复。", " Goal is already active; no recovery is needed."));
                return;
            }

            WriteLog(GuardLogLevel.Warning,
                T("任务 ", "Task ") + shortId + T(" 的 Goal 状态为 ", " Goal status is ") + goal.Status +
                T("，为避免绕过完成/预算/用量限制，不自动改为 active；仍会补发回复。",
                  "; it will not be changed to active to avoid bypassing completion, budget, or usage limits. The reply will still be sent."));
        }

        private static bool ConfirmMessage(string filePath, long startingOffset, string clientId, CancellationToken token)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            long offset = startingOffset;
            while (DateTime.UtcNow < deadline)
            {
                token.ThrowIfCancellationRequested();
                Thread.Sleep(100);
                ReadResult result = ReadNewCompleteLines(filePath, offset);
                offset = result.Offset;
                foreach (string line in result.Lines)
                {
                    CodexEvent item = CodexEventParser.Parse(line);
                    if (item != null && item.Kind == CodexEventKind.UserMessage &&
                        string.Equals(item.ClientId, clientId, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private IEnumerable<string> EnumerateSessionFiles()
        {
            try
            {
                return Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories).ToArray();
            }
            catch (Exception exception)
            {
                WriteLog(GuardLogLevel.Warning,
                    T("枚举会话目录失败：", "Failed to enumerate the sessions directory: ") + exception.Message);
                return new string[0];
            }
        }

        private bool ShouldMonitor(string id)
        {
            return !string.IsNullOrEmpty(id) &&
                   (string.IsNullOrWhiteSpace(config.SessionId) ||
                    string.Equals(id, config.SessionId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static string GetSessionId(string path)
        {
            Match match = SessionIdPattern.Match(Path.GetFileName(path));
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : string.Empty;
        }

        private static ReadResult ReadNewCompleteLines(string path, long offset)
        {
            using (FileStream stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                if (offset > stream.Length)
                    offset = 0;
                long available = stream.Length - offset;
                if (available <= 0)
                    return new ReadResult { Offset = offset, Lines = new List<string>() };

                int bytesToRead = (int)Math.Min(available, MaximumReadChunk);
                byte[] buffer = new byte[bytesToRead];
                stream.Position = offset;
                int totalRead = 0;
                while (totalRead < bytesToRead)
                {
                    int read = stream.Read(buffer, totalRead, bytesToRead - totalRead);
                    if (read <= 0)
                        break;
                    totalRead += read;
                }

                int lastLineFeed = -1;
                for (int index = totalRead - 1; index >= 0; index--)
                {
                    if (buffer[index] == 10)
                    {
                        lastLineFeed = index;
                        break;
                    }
                }
                if (lastLineFeed < 0)
                    return new ReadResult { Offset = offset, Lines = new List<string>() };

                string text = Utf8NoBom.GetString(buffer, 0, lastLineFeed + 1);
                List<string> lines = text
                    .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(value => value.TrimEnd('\r'))
                    .Where(value => value.Length > 0)
                    .ToList();
                return new ReadResult { Offset = offset + lastLineFeed + 1, Lines = lines };
            }
        }

        private void LoadState()
        {
            if (!File.Exists(statePath))
                return;
            try
            {
                GuardStateFile saved = CreateSerializer().Deserialize<GuardStateFile>(File.ReadAllText(statePath, Encoding.UTF8));
                if (saved == null ||
                    !string.Equals(saved.SessionsRoot, sessionsRoot, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(saved.SessionId ?? string.Empty, config.SessionId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    WriteLog(GuardLogLevel.Info, T(
                        "监控范围已变化，从当前文件尾部建立新状态。",
                        "The monitoring scope changed; new state was created from the current file ends."));
                    return;
                }

                foreach (FileOffsetState item in saved.Files ?? new List<FileOffsetState>())
                    offsets[item.Path] = item.Offset;
                foreach (AttemptState item in saved.Attempts ?? new List<AttemptState>())
                    attempts[item.SessionId] = item.Count;
                foreach (PendingState item in saved.Pending ?? new List<PendingState>())
                {
                    DateTime due;
                    if (!DateTime.TryParse(item.DueUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out due))
                        continue;
                    pending[item.SessionId] = new PendingRetry
                    {
                        SessionId = item.SessionId,
                        EventKey = item.EventKey,
                        FilePath = item.FilePath,
                        DueUtc = due.ToUniversalTime(),
                        AttemptNumber = item.AttemptNumber,
                        LocalFailures = item.LocalFailures,
                        TriggerKind = (CodexEventKind)item.TriggerKind
                    };
                }
                foreach (string key in saved.SeenEvents ?? new List<string>())
                    seenEvents.Add(key);
                WriteLog(GuardLogLevel.Info,
                    T("已恢复上次检测位置，待回复 ", "Restored the previous scan position with ") +
                    pending.Count + T(" 个。", " pending reply/replies."));
            }
            catch (Exception exception)
            {
                ResetMemoryState();
                WriteLog(GuardLogLevel.Warning,
                    T("旧状态无法读取，将从当前文件尾部开始：",
                      "Previous state could not be read; starting from the current file ends: ") + exception.Message);
            }
        }

        private void SaveState()
        {
            Directory.CreateDirectory(runtimeDirectory);
            List<string> compactSeen = seenEvents.Skip(Math.Max(0, seenEvents.Count - 2000)).ToList();
            GuardStateFile value = new GuardStateFile
            {
                Version = 2,
                SessionsRoot = sessionsRoot,
                SessionId = config == null ? string.Empty : config.SessionId,
                Files = offsets.Select(item => new FileOffsetState { Path = item.Key, Offset = item.Value }).ToList(),
                Attempts = attempts.Select(item => new AttemptState { SessionId = item.Key, Count = item.Value }).ToList(),
                Pending = pending.Values.Select(item => new PendingState
                {
                    SessionId = item.SessionId,
                    EventKey = item.EventKey,
                    FilePath = item.FilePath,
                    DueUtc = item.DueUtc.ToString("o"),
                    AttemptNumber = item.AttemptNumber,
                    LocalFailures = item.LocalFailures,
                    TriggerKind = (int)item.TriggerKind
                }).ToList(),
                SeenEvents = compactSeen,
                SavedUtc = DateTime.UtcNow.ToString("o")
            };
            AtomicWrite(statePath, CreateSerializer().Serialize(value));
        }

        private void WriteLog(GuardLogLevel level, string message)
        {
            DateTime now = DateTime.Now;
            try
            {
                Directory.CreateDirectory(runtimeDirectory);
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 5 * 1024 * 1024)
                {
                    string previous = Path.Combine(runtimeDirectory, "guard.previous.log");
                    if (File.Exists(previous))
                        File.Delete(previous);
                    File.Move(logPath, previous);
                }
                string line = now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz") + " [" + level.ToString().ToUpperInvariant() + "] " + message;
                File.AppendAllText(logPath, line + Environment.NewLine, Utf8NoBom);
            }
            catch (Exception)
            {
                // 日志写入失败不能中断会话监控。
            }

            EventHandler<GuardLogEventArgs> handler = LogReceived;
            if (handler != null)
                handler(this, new GuardLogEventArgs { Timestamp = now, Level = level, Message = message });
        }

        private string T(string chinese, string english)
        {
            return LanguageText.Pick(uiLanguage, chinese, english);
        }

        private void RaiseStatus()
        {
            EventHandler<GuardStatusEventArgs> handler = StatusChanged;
            if (handler == null)
                return;
            DateTime? next = pending.Count == 0
                ? (DateTime?)null
                : pending.Values.Min(item => item.DueUtc).ToLocalTime();
            handler(this, new GuardStatusEventArgs
            {
                Running = running,
                PendingCount = pending.Count,
                ActiveSessionId = activeSessionId,
                LastEvent = lastEvent,
                NextRetryLocal = next,
                SessionsRoot = sessionsRoot ?? string.Empty
            });
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 };
        }

        private static void AtomicWrite(string path, string text)
        {
            string temporary = path + ".tmp-" + System.Diagnostics.Process.GetCurrentProcess().Id;
            File.WriteAllText(temporary, text, Utf8NoBom);
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }

        private static string ShortId(string sessionId)
        {
            return string.IsNullOrEmpty(sessionId) || sessionId.Length <= 12
                ? sessionId
                : sessionId.Substring(0, 8) + "…" + sessionId.Substring(sessionId.Length - 4);
        }

        private static string OneLine(string text)
        {
            string value = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length > 48 ? value.Substring(0, 48) + "…" : value;
        }

        public void Dispose()
        {
            if (cancellation != null)
                cancellation.Cancel();
        }
    }

    internal sealed class GuardStateFile
    {
        public int Version { get; set; }
        public string SessionsRoot { get; set; }
        public string SessionId { get; set; }
        public List<FileOffsetState> Files { get; set; }
        public List<AttemptState> Attempts { get; set; }
        public List<PendingState> Pending { get; set; }
        public List<string> SeenEvents { get; set; }
        public string SavedUtc { get; set; }
    }

    internal sealed class FileOffsetState
    {
        public string Path { get; set; }
        public long Offset { get; set; }
    }

    internal sealed class AttemptState
    {
        public string SessionId { get; set; }
        public int Count { get; set; }
    }

    internal sealed class PendingState
    {
        public string SessionId { get; set; }
        public string EventKey { get; set; }
        public string FilePath { get; set; }
        public string DueUtc { get; set; }
        public int AttemptNumber { get; set; }
        public int LocalFailures { get; set; }
        public int TriggerKind { get; set; }
    }
}
