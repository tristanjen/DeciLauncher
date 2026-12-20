// 单个下载任务的运行时状态（由协调器创建并持有）。
namespace DeciLauncher.Downloading;

internal sealed class GameDownloadJob : IDisposable
{
    private int _disposed;

    public GameDownloadJob(long requestId, string jobId, string versionId, string path, DownloadSourceKind source)
    {
        RequestId = requestId;
        JobId = jobId;
        VersionId = versionId;
        Path = path;
        Source = source;
    }

    public long RequestId { get; }
    public string JobId { get; }
    public string VersionId { get; }
    /// <summary>规范化的绝对游戏目录。</summary>
    public string Path { get; }
    public DownloadSourceKind Source { get; }

    /// <summary>取消/提交闸门：最终 rename 开始后取消无效。</summary>
    public DownloadCancellationGate Gate { get; } = new();

    /// <summary>线程安全的进度状态。</summary>
    public DownloadProgressState Progress { get; } = new();

    /// <summary>100ms 合并进度泵的取消源。</summary>
    public CancellationTokenSource PumpCts { get; } = new();

    public Task PumpTask { get; set; } = Task.CompletedTask;
    public Task RunTask { get; set; } = Task.CompletedTask;

    /// <summary>阶段切换时由安装器触发：协调器立即发送一次进度，不等 100ms 合并窗口。</summary>
    public Action? PhaseChanged { get; set; }

    public void SetPhase(string phase)
    {
        Progress.SetPhase(phase);
        PhaseChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { PumpCts.Dispose(); } catch (ObjectDisposedException) { }
        Gate.Dispose();
    }
}
