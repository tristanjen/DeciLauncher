// 下载协调器：全应用单一下载任务、有序 IPC 事件 outbox、状态快照、版本列表请求、取消与关闭。
using System.Text.Json;

namespace DeciLauncher.Downloading;

/// <summary>终态记录（最终事件与 get-state.lastTerminal 共用）。</summary>
internal sealed record GameDownloadTerminal(
    string Kind,
    long RequestId,
    string? JobId,
    string VersionId,
    string Path,
    string? Code = null,
    string? Message = null)
{
    public static GameDownloadTerminal Completed(GameDownloadJob job) =>
        new("completed", job.RequestId, job.JobId, job.VersionId, job.Path);

    public static GameDownloadTerminal Cancelled(GameDownloadJob job) =>
        new("cancelled", job.RequestId, job.JobId, job.VersionId, job.Path);

    public static GameDownloadTerminal Failed(GameDownloadJob job, string code, string message) =>
        new("failed", job.RequestId, job.JobId, job.VersionId, job.Path, code, message);

    public static GameDownloadTerminal Rejected(long requestId, string versionId, string path, string code, string message) =>
        new("failed", requestId, null, versionId, path, code, message);
}

/// <summary>
/// 所有 IPC 消息都在状态锁内入队、并在锁外由一个 drainer 串行发送：
/// 避免在持有锁时调用 Photino window.Invoke 导致 UI 线程阻塞/死锁，同时保证事件顺序与状态一致。
/// </summary>
internal sealed class GameDownloadCoordinator
{
    private readonly object _lock = new();
    private readonly object _outboxLock = new();
    private readonly Queue<string> _outbox = new();
    private bool _draining;
    private bool _muted;

    private readonly Func<HttpMessageHandler> _handlerFactory;
    private readonly Action<string> _send;
    private readonly DownloadTimeoutOptions _timeouts;
    private readonly DownloadEnvironment _environment;
    private readonly Func<string, string, bool>? _verifyInstalled;
    private readonly Func<string> _jobIdFactory;
    private readonly GameDownloadInstaller _installer;

    private GameDownloadJob? _activeJob;
    private GameDownloadTerminal? _lastTerminal;
    private DownloadProgressValues? _lastProgressSent;
    private Task? _lastRunTask;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _listGate = new();
    private readonly HashSet<Task> _listTasks = new();
    private bool _shutdownRequested;

    public GameDownloadCoordinator(
        Func<HttpMessageHandler> handlerFactory,
        Action<string> send,
        DownloadTimeoutOptions? timeouts = null,
        DownloadEnvironment? environment = null,
        Func<string, string, bool>? verifyInstalled = null,
        Func<string>? jobIdFactory = null)
    {
        _handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _timeouts = timeouts ?? DownloadTimeoutOptions.Default;
        _environment = environment ?? DownloadEnvironment.Current;
        _verifyInstalled = verifyInstalled;
        _jobIdFactory = jobIdFactory ?? (() => Guid.NewGuid().ToString("N"));
        _installer = new GameDownloadInstaller(_handlerFactory, _timeouts, _environment, _verifyInstalled);
    }

    public DownloadTimeoutOptions Timeouts => _timeouts;

    public bool HasActiveJob
    {
        get { lock (_lock) return _activeJob is not null; }
    }

    public string? ActiveJobId
    {
        get { lock (_lock) return _activeJob?.JobId; }
    }

    // ------------------------------------------------------------------ 发送队列

    private void EnqueueLocked(string json)
    {
        lock (_outboxLock)
        {
            if (_muted) return;
            _outbox.Enqueue(json);
        }
    }

    private void Post(string json)
    {
        lock (_outboxLock)
        {
            if (_muted) return;
            _outbox.Enqueue(json);
        }
        DrainOutbox();
    }

    /// <summary>只允许一个线程进入发送段；入队永远不等待发送。锁外调用 _send。</summary>
    private void DrainOutbox()
    {
        lock (_outboxLock)
        {
            if (_draining) return;
            _draining = true;
        }

        while (true)
        {
            string json;
            lock (_outboxLock)
            {
                if (_muted) { _outbox.Clear(); _draining = false; return; }
                if (_outbox.Count == 0) { _draining = false; return; }
                json = _outbox.Dequeue();
            }
            try { _send(json); }
            catch (Exception ex) { Log.Warn($"[Downloads] 发送消息失败（窗口可能已关闭）: {ex.Message}"); }
        }
    }

    // ------------------------------------------------------------------ start

    /// <summary>处理 start-game-download。预检失败也写入 lastTerminal（jobId=null），但绝不影响现有活动任务。</summary>
    public void Start(long requestId, string? versionId, string? path, string? sourceText)
    {
        var version = versionId ?? string.Empty;
        var rawPath = path ?? string.Empty;

        if (!DownloadSourceKinds.TryParse(sourceText, out var source))
        {
            RejectStart(requestId, version, rawPath, DownloadErrorCodes.InvalidRequest,
                L("下载源无效。", "Invalid download source."));
            return;
        }

        string resolvedPath;
        try { resolvedPath = DownloadPaths.ResolveGameDirectory(rawPath); }
        catch (DownloadException ex)
        {
            RejectStart(requestId, version, rawPath, ex.Code, ex.LocalizedMessage);
            return;
        }

        if (!DownloadPaths.IsValidVersionId(version))
        {
            RejectStart(requestId, version, resolvedPath, DownloadErrorCodes.InvalidVersion,
                L("版本 ID 无效。", "Invalid version id."));
            return;
        }

        GameDownloadJob? job = null;
        lock (_lock)
        {
            if (_activeJob is not null)
            {
                RejectStartLocked(requestId, version, resolvedPath, DownloadErrorCodes.Busy,
                    L("已有下载任务正在进行，请稍候。", "Another download is already in progress."));
            }
            else
            {
                var versionDirectory = Path.Combine(resolvedPath, "versions", version);
                if (Directory.Exists(versionDirectory) || File.Exists(versionDirectory))
                {
                    RejectStartLocked(requestId, version, resolvedPath, DownloadErrorCodes.AlreadyInstalled,
                        L("该版本已安装，不会覆盖。", "This version is already installed and will not be overwritten."));
                }
                else
                {
                    // 清掉本根目录遗留的暂存任务目录（仅在确认没有活动任务时）。
                    GameDownloadStaging.CleanupLeftovers(resolvedPath);
                    job = new GameDownloadJob(requestId, _jobIdFactory(), version, resolvedPath, source);
                    job.PhaseChanged = () => EmitProgress(job);
                    _activeJob = job;
                    _lastTerminal = null;
                    _lastProgressSent = null;
                    EnqueueLocked(JsonSerializer.Serialize(new
                    {
                        type = "game-download-started",
                        requestId,
                        jobId = job.JobId,
                        versionId = version,
                        path = resolvedPath,
                        source = DownloadSourceKinds.ToWire(source),
                    }));
                    var initial = job.Progress.Snapshot();
                    _lastProgressSent = initial;
                    EnqueueLocked(BuildProgressJson(job, initial));
                    // RunTask 先指向一个尚未完成的完成信号，再启动任务代码：否则极快完成的任务可能在
                    // Start 赋值 job.RunTask 之前就被 CompleteTerminal 读到默认的已完成 Task。
                    var runDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    job.RunTask = runDone.Task;
                    job.PumpTask = Task.Run(() => PumpProgressAsync(job));
                    _ = Task.Run(async () =>
                    {
                        try { await RunJobAsync(job).ConfigureAwait(false); }
                        finally { runDone.TrySetResult(true); }
                    });
                }
            }
        }

        DrainOutbox();
    }

    private void RejectStart(long requestId, string versionId, string path, string code, string message)
    {
        lock (_lock) RejectStartLocked(requestId, versionId, path, code, message);
        DrainOutbox();
    }

    private void RejectStartLocked(long requestId, string versionId, string path, string code, string message)
    {
        var terminal = GameDownloadTerminal.Rejected(requestId, versionId, path, code, message);
        _lastTerminal = terminal;
        EnqueueLocked(BuildTerminalEvent(terminal));
    }

    // ------------------------------------------------------------------ cancel / shutdown

    /// <summary>按 jobId 幂等取消；旧任务的 jobId 不会影响新任务；已进入最终提交的取消无效。</summary>
    public void Cancel(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId)) return;
        GameDownloadJob? job;
        lock (_lock) job = _activeJob;
        if (job is null || !string.Equals(job.JobId, jobId, StringComparison.Ordinal)) return;
        try { job.Gate.TryCancel(); }
        catch (Exception ex) { Log.Warn($"[Downloads] 取消任务 {jobId} 失败: {ex.Message}"); }
    }

    /// <summary>关闭窗口时调用：静音事件、请求取消并有界等待清理；返回是否在超时前结束。</summary>
    public bool Shutdown(TimeSpan? timeout = null)
    {
        var wait = timeout ?? _timeouts.ShutdownWait;
        var deadline = Environment.TickCount64 + Math.Max(0, (long)wait.TotalMilliseconds);
        Volatile.Write(ref _shutdownRequested, true);
        try { _shutdownCts.Cancel(); }
        catch (Exception ex) { Log.Warn($"[Downloads] 关闭时取消版本列表请求失败: {ex.Message}"); }

        GameDownloadJob? job;
        lock (_lock) job = _activeJob;
        // 与其它路径保持同一加锁顺序（_lock -> _outboxLock），避免与 PostStateSnapshot 死锁。
        lock (_outboxLock) { _muted = true; _outbox.Clear(); }

        var jobDone = true;
        if (job is not null)
        {
            try { job.Gate.TryCancel(); }
            catch (Exception ex) { Log.Warn($"[Downloads] 关闭时取消任务失败: {ex.Message}"); }

            var remaining = deadline - Environment.TickCount64;
            try
            {
                jobDone = remaining <= 0
                    ? job.RunTask.IsCompleted
                    : job.RunTask.Wait((int)Math.Min(remaining, int.MaxValue));
            }
            catch (AggregateException) { jobDone = true; }
            catch (Exception ex)
            {
                Log.Warn($"[Downloads] 等待下载任务结束失败: {ex.Message}");
                jobDone = false;
            }
        }

        // 版本列表请求也受关闭取消（同一有界预算），不让关闭被其拖到网络超时。
        return jobDone && WaitForVersionListTasks(deadline);
    }

    private bool WaitForVersionListTasks(long deadlineTickMs)
    {
        while (true)
        {
            Task[] pending;
            lock (_listGate) pending = _listTasks.Where(t => !t.IsCompleted).ToArray();
            if (pending.Length == 0) return true;
            var remaining = deadlineTickMs - Environment.TickCount64;
            if (remaining <= 0) return false;
            try { Task.WaitAll(pending, (int)Math.Min(remaining, int.MaxValue)); }
            catch (AggregateException) { }
        }
    }

    // ------------------------------------------------------------------ progress

    private async Task PumpProgressAsync(GameDownloadJob job)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_timeouts.ProgressInterval, job.PumpCts.Token).ConfigureAwait(false);
                EmitProgress(job);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn($"[Downloads] 进度发送循环异常: {ex.Message}"); }
    }

    private void EmitProgress(GameDownloadJob job)
    {
        var emitted = false;
        lock (_lock)
        {
            if (!ReferenceEquals(_activeJob, job)) return;
            emitted = EmitProgressLocked(job);
        }
        if (emitted) DrainOutbox();
    }

    private bool EmitProgressLocked(GameDownloadJob job)
    {
        var snapshot = job.Progress.Snapshot();
        if (_lastProgressSent is { } previous && previous.Equals(snapshot)) return false;
        _lastProgressSent = snapshot;
        EnqueueLocked(BuildProgressJson(job, snapshot));
        return true;
    }

    private async Task RunJobAsync(GameDownloadJob job)
    {
        try
        {
            await _installer.RunAsync(job).ConfigureAwait(false);
            CompleteTerminal(job, GameDownloadTerminal.Completed(job));
        }
        catch (OperationCanceledException) when (job.Gate.IsCancellationRequested)
        {
            CompleteTerminal(job, GameDownloadTerminal.Cancelled(job));
        }
        catch (DownloadException ex)
        {
            Log.Warn($"[Downloads] 版本 {job.VersionId} 下载失败（{ex.Code}）：{ex.ZhMessage}");
            CompleteTerminal(job, GameDownloadTerminal.Failed(job, ex.Code, ex.LocalizedMessage));
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 版本 {job.VersionId} 下载发生异常：{ex}");
            CompleteTerminal(job, GameDownloadTerminal.Failed(job, DownloadErrorCodes.Io,
                L($"下载失败：{ex.Message}", $"Download failed: {ex.Message}")));
        }
        finally
        {
            try { job.PumpCts.Cancel(); } catch (ObjectDisposedException) { }
            try { await job.PumpTask.ConfigureAwait(false); } catch { }
            job.Dispose();
        }
    }

    private void CompleteTerminal(GameDownloadJob job, GameDownloadTerminal terminal)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_activeJob, job)) return;
            EmitProgressLocked(job);
            _activeJob = null;
            _lastTerminal = terminal;
            _lastProgressSent = null;
            _lastRunTask = job.RunTask;
            EnqueueLocked(BuildTerminalEvent(terminal));
        }
        try { job.PumpCts.Cancel(); } catch (ObjectDisposedException) { }
        DrainOutbox();
    }

    // ------------------------------------------------------------------ state

    public string GetStateJson()
    {
        lock (_lock) return BuildStateJsonLocked();
    }

    /// <summary>
    /// 把当前状态快照按 outbox 的既有顺序入队（与之前的进度/终态事件保持原子顺序），
    /// 避免 get-state 直发时旧 active 快照排在 completed 之后、让界面一直停在活动状态。
    /// </summary>
    public void PostStateSnapshot()
    {
        lock (_lock)
        {
            EnqueueLocked(BuildStateJsonLocked());
        }
        DrainOutbox();
    }

    private string BuildStateJsonLocked()
    {
        object? active = null;
        object? lastTerminal = null;
        if (_activeJob is { } job)
        {
            var p = job.Progress.Snapshot();
            active = new
            {
                requestId = job.RequestId,
                jobId = job.JobId,
                versionId = job.VersionId,
                path = job.Path,
                phase = p.Phase,
                completedBytes = p.CompletedBytes,
                totalBytes = p.TotalBytes,
                filesDone = p.FilesDone,
                filesTotal = p.FilesTotal,
                speedBytesPerSecond = p.SpeedBytesPerSecond,
            };
        }
        if (_lastTerminal is { } terminal) lastTerminal = BuildTerminalPayload(terminal);
        return JsonSerializer.Serialize(new { type = "game-download-state", active, lastTerminal });
    }

    /// <summary>等待当前任务（含终态事件发送）完全结束；测试与关闭流程可用。</summary>
    public async Task WaitForIdleAsync()
    {
        while (true)
        {
            Task? run;
            lock (_lock) run = _activeJob?.RunTask ?? _lastRunTask;
            if (run is not null && !run.IsCompleted)
            {
                try { await run.ConfigureAwait(false); } catch { }
                continue;
            }
            bool idle;
            lock (_outboxLock) idle = _outbox.Count == 0 && !_draining;
            if (idle) return;
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ list

    public Task RequestVersionListAsync(long requestId, string? sourceText)
    {
        if (Volatile.Read(ref _shutdownRequested)) return Task.CompletedTask;
        Task task;
        lock (_listGate)
        {
            _listTasks.RemoveWhere(t => t.IsCompleted);
            task = RunVersionListAsync(requestId, sourceText);
            _listTasks.Add(task);
        }
        return task;
    }

    private async Task RunVersionListAsync(long requestId, string? sourceText)
    {
        try
        {
            if (!DownloadSourceKinds.TryParse(sourceText, out var source))
            {
                Post(JsonSerializer.Serialize(new
                {
                    type = "game-version-list-error",
                    requestId,
                    code = DownloadErrorCodes.InvalidRequest,
                    message = L("下载源无效。", "Invalid download source."),
                }));
                return;
            }

            using var client = new DownloadClient(_handlerFactory(), source, _timeouts);
            var bytes = await client.GetBytesAsync(new Uri(DownloadUrlResolver.ManifestUrl),
                DownloadMetadataParser.MaxManifestBytes, null, null, _shutdownCts.Token).ConfigureAwait(false);
            var manifest = DownloadMetadataParser.ParseManifest(bytes);
            var versions = manifest.Versions.Select(v => new { id = v.Id, type = v.Type, releaseTime = v.ReleaseTime }).ToArray();
            Post(JsonSerializer.Serialize(new
            {
                type = "game-version-list",
                requestId,
                source = DownloadSourceKinds.ToWire(source),
                versions,
                latestRelease = manifest.LatestRelease,
                latestSnapshot = manifest.LatestSnapshot,
            }));
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            // 窗口关闭期间：静默结束版本列表请求（outbox 已静音，用户不再收到错误事件）。
        }
        catch (DownloadException ex)
        {
            Log.Warn($"[Downloads] 获取版本列表失败（{ex.Code}）：{ex.ZhMessage}");
            Post(JsonSerializer.Serialize(new
            {
                type = "game-version-list-error",
                requestId,
                code = ex.Code,
                message = ex.LocalizedMessage,
            }));
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 获取版本列表发生异常：{ex}");
            Post(JsonSerializer.Serialize(new
            {
                type = "game-version-list-error",
                requestId,
                code = DownloadErrorCodes.Network,
                message = L("获取版本列表失败，请检查网络后重试。", "Failed to fetch the version list. Check your network and try again."),
            }));
        }
    }

    // ------------------------------------------------------------------ json builders

    /// <summary>按当前界面语言选择中英文文案（下载模块不依赖 Program.L 的私有作用域）。</summary>
    private static string L(string zh, string en) => Program.CurrentLanguage == "zh-CN" ? zh : en;

    private static string BuildProgressJson(GameDownloadJob job, DownloadProgressValues p) =>
        JsonSerializer.Serialize(new
        {
            type = "game-download-progress",
            requestId = job.RequestId,
            jobId = job.JobId,
            versionId = job.VersionId,
            path = job.Path,
            phase = p.Phase,
            completedBytes = p.CompletedBytes,
            totalBytes = p.TotalBytes,
            filesDone = p.FilesDone,
            filesTotal = p.FilesTotal,
            speedBytesPerSecond = p.SpeedBytesPerSecond,
        });

    private static string BuildTerminalEvent(GameDownloadTerminal t) => t.Kind switch
    {
        "completed" => JsonSerializer.Serialize(new
        {
            type = "game-download-completed",
            requestId = t.RequestId,
            jobId = t.JobId,
            versionId = t.VersionId,
            path = t.Path,
        }),
        "cancelled" => JsonSerializer.Serialize(new
        {
            type = "game-download-cancelled",
            requestId = t.RequestId,
            jobId = t.JobId,
            versionId = t.VersionId,
            path = t.Path,
        }),
        _ => JsonSerializer.Serialize(new
        {
            type = "game-download-failed",
            requestId = t.RequestId,
            jobId = t.JobId,
            versionId = t.VersionId,
            path = t.Path,
            code = t.Code,
            message = t.Message,
        }),
    };

    private static object BuildTerminalPayload(GameDownloadTerminal t) => t.Kind switch
    {
        "completed" => new
        {
            kind = "completed",
            requestId = t.RequestId,
            jobId = t.JobId,
            versionId = t.VersionId,
            path = t.Path,
        },
        "cancelled" => new
        {
            kind = "cancelled",
            requestId = t.RequestId,
            jobId = t.JobId,
            versionId = t.VersionId,
            path = t.Path,
        },
        _ => new
        {
            kind = "failed",
            requestId = t.RequestId,
            jobId = t.JobId,
            versionId = t.VersionId,
            path = t.Path,
            code = t.Code,
            message = t.Message,
        },
    };
}
