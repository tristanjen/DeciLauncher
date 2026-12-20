// 取消/提交闸门：最终 rename 开始后取消无效（报 completed）；之前取消生效。
namespace DeciLauncher.Downloading;

internal sealed class DownloadCancellationGate : IDisposable
{
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _cancelRequested;
    private bool _commitStarted;

    public CancellationToken Token => _cts.Token;

    public bool IsCancellationRequested
    {
        get { lock (_lock) return _cancelRequested && !_commitStarted; }
    }

    public bool CommitStarted
    {
        get { lock (_lock) return _commitStarted; }
    }

    /// <summary>在最终提交前请求取消；已开始提交或已请求过则返回 false。</summary>
    public bool TryCancel()
    {
        lock (_lock)
        {
            if (_commitStarted || _cancelRequested) return false;
            _cancelRequested = true;
        }
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    /// <summary>提交闸门：只有尚未取消时才允许开始最终 rename。</summary>
    public bool TryBeginCommit()
    {
        lock (_lock)
        {
            if (_cancelRequested) return false;
            _commitStarted = true;
            return true;
        }
    }

    public void Dispose() => _cts.Dispose();
}
