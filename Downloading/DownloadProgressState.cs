// 下载进度（线程安全；completedBytes 单调递增，且只统计已校验完成的文件字节）。
namespace DeciLauncher.Downloading;

internal readonly record struct DownloadProgressValues(
    string Phase,
    long CompletedBytes,
    long TotalBytes,
    int FilesDone,
    int FilesTotal,
    long SpeedBytesPerSecond);

/// <summary>滑动窗口速度统计：只统计真实成功接收的字节。</summary>
internal sealed class SpeedMeter
{
    private readonly object _lock = new();
    private readonly Queue<(long TickMs, long Bytes)> _samples = new();
    private readonly long _windowMs;
    private readonly Func<long> _nowMs;
    private long _sum;

    public SpeedMeter(TimeSpan? window = null, Func<long>? nowMs = null)
    {
        _windowMs = Math.Max(1, (long)(window ?? TimeSpan.FromSeconds(3)).TotalMilliseconds);
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    public void Add(long bytes)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            var now = _nowMs();
            _samples.Enqueue((now, bytes));
            _sum += bytes;
            Trim(now);
        }
    }

    public long BytesPerSecond()
    {
        lock (_lock)
        {
            var now = _nowMs();
            Trim(now);
            if (_samples.Count == 0) return 0;
            var span = Math.Max(1, now - _samples.Peek().TickMs);
            return _sum * 1000L / span;
        }
    }

    private void Trim(long now)
    {
        while (_samples.Count > 0 && now - _samples.Peek().TickMs > _windowMs)
            _sum -= _samples.Dequeue().Bytes;
    }
}

internal sealed class DownloadProgressState
{
    private readonly object _lock = new();
    private readonly SpeedMeter _speed = new();
    private string _phase = DownloadPhases.Metadata;
    private long _completedBytes;
    private long _totalBytes;
    private int _filesDone;
    private int _filesTotal;

    /// <summary>预检得到下载计划后初始化；复用文件计入 completedBytes/filesDone。</summary>
    public void InitializePlan(long totalBytes, int filesTotal, long reusedBytes, int reusedFiles)
    {
        lock (_lock)
        {
            _totalBytes = Math.Max(0, totalBytes);
            _filesTotal = Math.Max(0, filesTotal);
            _completedBytes = Math.Clamp(reusedBytes, 0, _totalBytes);
            _filesDone = Math.Clamp(reusedFiles, 0, _filesTotal);
        }
    }

    public void SetPhase(string phase)
    {
        lock (_lock) _phase = phase;
    }

    /// <summary>真实成功接收的字节：只用于速度窗口，不直接计入 completedBytes。</summary>
    public void AddReceived(long bytes) => _speed.Add(bytes);

    /// <summary>一个文件完整校验并落位后计入完成字节数（包含可复用文件）。</summary>
    public void MarkFileCompleted(long size)
    {
        lock (_lock)
        {
            _completedBytes = Math.Min(_totalBytes, _completedBytes + Math.Max(0, size));
            if (_filesDone < _filesTotal) _filesDone++;
        }
    }

    public DownloadProgressValues Snapshot()
    {
        lock (_lock)
        {
            return new DownloadProgressValues(_phase, _completedBytes, _totalBytes, _filesDone, _filesTotal, _speed.BytesPerSecond());
        }
    }
}
