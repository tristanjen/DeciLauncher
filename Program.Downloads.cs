// 游戏下载：IPC 消息桥接（list/start/cancel/get-state）与下载协调器的生命周期。
using System.Text.Json;
using DeciLauncher.Downloading;
using Photino.NET;

namespace DeciLauncher;

partial class Program
{
    private static GameDownloadCoordinator? _downloadCoordinator;

    /// <summary>在窗口创建后调用：建立下载协调器，并清理默认游戏目录中遗留的暂存任务目录。</summary>
    internal static void InitializeDownloads(PhotinoWindow window)
    {
        if (_downloadCoordinator is not null) return;
        _downloadCoordinator = new GameDownloadCoordinator(
            CreateDownloadHandler,
            json => TryNotifyWindow(window, json));

        try { GameDownloadStaging.CleanupLeftovers(DownloadPaths.DefaultGameDirectory()); }
        catch (Exception ex) { Log.Warn($"[Downloads] 启动清理遗留下载目录失败: {ex.Message}"); }
    }

    /// <summary>窗口关闭（close 消息或 WaitForClose 返回）时调用：请求取消并有界等待清理。</summary>
    internal static void ShutdownDownloads()
    {
        try { _downloadCoordinator?.Shutdown(); }
        catch (Exception ex) { Log.Warn($"[Downloads] 关闭下载任务失败: {ex.Message}"); }
    }

    private static HttpMessageHandler CreateDownloadHandler() => DownloadHttpHandler.Create();

    // ------------------------------------------------------------------ IPC handlers

    private static void HandleListGameVersions(PhotinoWindow window, JsonElement root)
    {
        var requestId = ReadDownloadRequestId(root);
        var source = ReadDownloadString(root, "source");
        var coordinator = _downloadCoordinator;
        if (coordinator is null)
        {
            TryNotifyWindow(window, JsonSerializer.Serialize(new
            {
                type = "game-version-list-error",
                requestId,
                code = DownloadErrorCodes.InvalidRequest,
                message = L("下载服务尚未就绪。", "Download service is not ready yet."),
            }));
            return;
        }
        _ = coordinator.RequestVersionListAsync(requestId, source);
    }

    private static void HandleStartGameDownload(PhotinoWindow window, JsonElement root)
    {
        var requestId = ReadDownloadRequestId(root);
        var versionId = ReadDownloadString(root, "versionId");
        var path = ReadDownloadString(root, "path");
        var source = ReadDownloadString(root, "source");
        var coordinator = _downloadCoordinator;
        if (coordinator is null)
        {
            TryNotifyWindow(window, JsonSerializer.Serialize(new
            {
                type = "game-download-failed",
                requestId,
                jobId = (string?)null,
                versionId = versionId ?? string.Empty,
                path = path ?? string.Empty,
                code = DownloadErrorCodes.InvalidRequest,
                message = L("下载服务尚未就绪。", "Download service is not ready yet."),
            }));
            return;
        }
        coordinator.Start(requestId, versionId, path, source);
    }

    private static void HandleCancelGameDownload(JsonElement root)
    {
        var jobId = ReadDownloadString(root, "jobId");
        _downloadCoordinator?.Cancel(jobId);
    }

    private static void HandleGetGameDownloadState(PhotinoWindow window, JsonElement root)
    {
        var coordinator = _downloadCoordinator;
        if (coordinator is null)
        {
            TryNotifyWindow(window, JsonSerializer.Serialize(new
            {
                type = "game-download-state",
                active = (object?)null,
                lastTerminal = (object?)null,
            }));
            return;
        }
        // 通过协调器的 outbox 入队，保证状态快照与进度/终态事件严格同序（不能直发 TryNotifyWindow）。
        coordinator.PostStateSnapshot();
    }

    // ------------------------------------------------------------------ json helpers

    private static long ReadDownloadRequestId(JsonElement root)
    {
        if (root.TryGetProperty("requestId", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var requestId))
            return requestId;
        return 0;
    }

    private static string? ReadDownloadString(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return null;
    }
}
