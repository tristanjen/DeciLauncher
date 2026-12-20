// 下载暂存目录：<root>/.decilauncher-downloads/<jobId>/{parts,version}；尽力清理，绝不在 versions/ 留半成品。
using System.Globalization;

namespace DeciLauncher.Downloading;

internal sealed class GameDownloadStaging : IDisposable
{
    public const string DirectoryName = ".decilauncher-downloads";

    private bool _disposed;

    public string GameRoot { get; }
    public string JobDirectory { get; }
    public string PartsDirectory { get; }
    public string VersionDirectory { get; }

    private GameDownloadStaging(string gameRoot, string jobDirectory)
    {
        GameRoot = gameRoot;
        JobDirectory = jobDirectory;
        PartsDirectory = Path.Combine(jobDirectory, "parts");
        VersionDirectory = Path.Combine(jobDirectory, "version");
    }

    public static GameDownloadStaging Create(string gameRoot, string jobId)
    {
        DownloadPaths.ValidateFileName(jobId, "jobId");
        var jobDirectory = DownloadPaths.ResolveUnderRoot(gameRoot, DirectoryName + "/" + jobId);
        var staging = new GameDownloadStaging(gameRoot, jobDirectory);
        Directory.CreateDirectory(staging.PartsDirectory);
        Directory.CreateDirectory(staging.VersionDirectory);
        return staging;
    }

    public string PartPath(int index) => Path.Combine(PartsDirectory, index.ToString(CultureInfo.InvariantCulture) + ".part");

    /// <summary>删除某个游戏目录下遗留的暂存任务目录（只在确认没有活动任务时调用）。</summary>
    public static void CleanupLeftovers(string gameRoot)
    {
        try
        {
            var root = Path.Combine(gameRoot, DirectoryName);
            if (!Directory.Exists(root)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[Downloads] 清理遗留暂存失败 {entry}: {ex.Message}");
                }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
            }
            catch (Exception ex)
            {
                Log.Warn($"[Downloads] 清理暂存根目录失败 {root}: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 清理遗留暂存失败: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (Directory.Exists(JobDirectory)) Directory.Delete(JobDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 删除任务暂存目录失败 {JobDirectory}: {ex.Message}");
        }
        try
        {
            var parent = Path.GetDirectoryName(JobDirectory);
            if (parent != null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 删除空暂存根目录失败: {ex.Message}");
        }
    }
}
