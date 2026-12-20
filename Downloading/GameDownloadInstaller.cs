// 一次游戏下载的安装流程：metadata → 预检（复用） → 并发下载 → 原子提交 → MinecraftParser 识别验证。
using System.Security.Cryptography;
using MinecraftLaunch.Components.Parser;

namespace DeciLauncher.Downloading;

internal sealed class GameDownloadInstaller
{
    private readonly Func<HttpMessageHandler> _handlerFactory;
    private readonly DownloadTimeoutOptions _timeouts;
    private readonly DownloadEnvironment _environment;
    private readonly Func<string, string, bool> _verifyInstalled;

    public GameDownloadInstaller(
        Func<HttpMessageHandler> handlerFactory,
        DownloadTimeoutOptions? timeouts = null,
        DownloadEnvironment? environment = null,
        Func<string, string, bool>? verifyInstalled = null)
    {
        _handlerFactory = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
        _timeouts = timeouts ?? DownloadTimeoutOptions.Default;
        _environment = environment ?? DownloadEnvironment.Current;
        _verifyInstalled = verifyInstalled ?? VerifyWithMinecraftParser;
    }

    /// <summary>默认提交后验证：用 MinecraftParser 确认能识别该版本。</summary>
    public static bool VerifyWithMinecraftParser(string gameRoot, string versionId)
    {
        try
        {
            var parser = new MinecraftParser(gameRoot);
            return parser.GetMinecraft(versionId) is not null;
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] MinecraftParser 无法识别版本 {versionId}: {ex.Message}");
            return false;
        }
    }

    public async Task RunAsync(GameDownloadJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var ct = job.Gate.Token;
        var gameRoot = job.Path;
        var id = job.VersionId;

        using var client = new DownloadClient(_handlerFactory(), job.Source, _timeouts);

        // ---------- metadata 阶段：只读入内存，不创建任何文件 ----------
        var manifestBytes = await client.GetBytesAsync(
            new Uri(DownloadUrlResolver.ManifestUrl), DownloadMetadataParser.MaxManifestBytes, null, null, ct)
            .ConfigureAwait(false);
        var manifest = DownloadMetadataParser.ParseManifest(manifestBytes);
        var entry = manifest.Find(id) ?? throw new DownloadException(DownloadErrorCodes.InvalidVersion,
            $"版本清单中找不到版本 {id}。", $"Version {id} was not found in the version manifest.");
        if (string.IsNullOrWhiteSpace(entry.Url))
            throw DownloadException.UnsupportedMetadata(
                $"版本清单中的 {id} 缺少 url。", $"Manifest entry for {id} is missing its url.");

        var versionBytes = await client.GetBytesAsync(
            DownloadUrlResolver.Parse(entry.Url), DownloadMetadataParser.MaxVersionBytes,
            entry.Sha1, entry.Size, ct).ConfigureAwait(false);
        var version = DownloadMetadataParser.ParseVersion(versionBytes, id);
        if (string.IsNullOrWhiteSpace(version.AssetIndex.Url))
            throw DownloadException.UnsupportedMetadata(
                "版本 JSON 缺少 assetIndex.url。", "Version JSON is missing assetIndex.url.");
        var assetIndexBytes = await client.GetBytesAsync(
            DownloadUrlResolver.Parse(version.AssetIndex.Url), DownloadMetadataParser.MaxAssetIndexBytes,
            version.AssetIndex.Sha1, version.AssetIndex.Size, ct).ConfigureAwait(false);
        var assetIndex = DownloadMetadataParser.ParseAssetIndex(assetIndexBytes);

        var plan = DownloadPlanner.CreatePlan(version, assetIndex, versionBytes, assetIndexBytes, _environment);

        // ---------- 预检：仍然不创建任何东西 ----------
        var versionsDirectory = Path.Combine(gameRoot, "versions");
        var versionDirectory = DownloadPaths.ResolveUnderRoot(gameRoot, $"versions/{id}");
        RejectIfVersionExists(versionDirectory, id);
        var stagingRoot = DownloadPaths.ResolveUnderRoot(gameRoot, GameDownloadStaging.DirectoryName);

        var destinations = new string[plan.Files.Count];
        var reused = new bool[plan.Files.Count];
        long reusedBytes = 0;
        var reusedFiles = 0;
        for (var i = 0; i < plan.Files.Count; i++)
        {
            var file = plan.Files[i];
            var destination = DownloadPaths.ResolveUnderRoot(gameRoot, file.RelativePath);
            destinations[i] = destination;
            if (IsSameOrUnder(destination, stagingRoot))
                throw DownloadException.UnsupportedMetadata(
                    $"下载目标与暂存目录冲突：{file.RelativePath}",
                    $"Download target conflicts with the staging directory: {file.RelativePath}");
            if (Directory.Exists(destination))
                throw new DownloadException(DownloadErrorCodes.Io,
                    $"下载目标已是一个目录：{file.RelativePath}", $"A download target is a directory: {file.RelativePath}");

            // 版本专属文件进入暂存目录后再整体提交；版本目录不存在时不参与复用。
            if (file.IsVersionFile || !File.Exists(destination)) continue;

            long length;
            try { length = new FileInfo(destination).Length; }
            catch (Exception ex)
            {
                throw new DownloadException(DownloadErrorCodes.Io,
                    $"无法读取已有文件 {file.RelativePath}：{ex.Message}",
                    $"Cannot read existing file {file.RelativePath}: {ex.Message}", ex);
            }
            if (length != file.Size) continue; // 大小不符直接重新下载

            string existingSha1;
            try { existingSha1 = await ComputeFileSha1Async(destination, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new DownloadException(DownloadErrorCodes.Io,
                    $"无法校验已有文件 {file.RelativePath}：{ex.Message}",
                    $"Cannot verify existing file {file.RelativePath}: {ex.Message}", ex);
            }
            if (!string.Equals(existingSha1, file.Sha1, StringComparison.Ordinal)) continue; // 损坏则替换
            reused[i] = true;
            reusedBytes += file.Size;
            reusedFiles++;
        }

        job.Progress.InitializePlan(plan.TotalBytes, plan.Files.Count, reusedBytes, reusedFiles);

        using var staging = GameDownloadStaging.Create(gameRoot, job.JobId);
        job.SetPhase(DownloadPhases.Download);

        // ---------- 并发下载阶段（最多 MaxConcurrency 个文件） ----------
        using (var workCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            using var semaphore = new SemaphoreSlim(Math.Max(1, _timeouts.MaxConcurrency));
            DownloadException? firstFailure = null;
            var tasks = new List<Task>(plan.Files.Count - reusedFiles);
            for (var i = 0; i < plan.Files.Count; i++)
            {
                if (reused[i]) continue;
                var index = i;
                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(workCts.Token).ConfigureAwait(false);
                    try
                    {
                        await ProcessFileAsync(client, job, staging, plan.Files[index], destinations[index], index, workCts.Token)
                            .ConfigureAwait(false);
                        job.Progress.MarkFileCompleted(plan.Files[index].Size);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (DownloadException ex)
                    {
                        if (Interlocked.CompareExchange(ref firstFailure, ex, null) is null)
                            Log.Warn($"[Downloads] 文件下载失败 {plan.Files[index].RelativePath}: {ex.ZhMessage}");
                        try { workCts.Cancel(); } catch (ObjectDisposedException) { }
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var wrapped = new DownloadException(DownloadErrorCodes.Io,
                            $"写入下载文件失败：{ex.Message}", $"Failed to write a downloaded file: {ex.Message}", ex);
                        if (Interlocked.CompareExchange(ref firstFailure, wrapped, null) is null)
                            Log.Warn($"[Downloads] 文件写入失败 {plan.Files[index].RelativePath}: {ex}");
                        try { workCts.Cancel(); } catch (ObjectDisposedException) { }
                        throw;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }));
            }

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch { /* 首个失败 / 用户取消在下方统一判断 */ }

            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (firstFailure is not null) throw firstFailure;
        }

        // ---------- commit 阶段：闸门通过后开始最终 rename，此后取消无效 ----------
        ct.ThrowIfCancellationRequested();
        if (!job.Gate.TryBeginCommit()) throw new OperationCanceledException(ct);
        job.SetPhase(DownloadPhases.Commit);

        RejectIfVersionExists(versionDirectory, id);
        try
        {
            Directory.CreateDirectory(versionsDirectory);
            Directory.Move(staging.VersionDirectory, versionDirectory);
        }
        catch (IOException ex)
        {
            if (Directory.Exists(versionDirectory) || File.Exists(versionDirectory))
                throw new DownloadException(DownloadErrorCodes.AlreadyInstalled,
                    $"版本 {id} 已存在，未覆盖。", $"Version {id} already exists and was not overwritten.", ex);
            throw new DownloadException(DownloadErrorCodes.Io,
                $"无法提交版本目录：{ex.Message}", $"Failed to commit the version directory: {ex.Message}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DownloadException(DownloadErrorCodes.Io,
                $"无法提交版本目录：{ex.Message}", $"Failed to commit the version directory: {ex.Message}", ex);
        }

        bool verified;
        try { verified = _verifyInstalled(gameRoot, id); }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 识别新安装版本失败 {id}: {ex}");
            verified = false;
        }
        if (!verified)
        {
            TryDeleteDirectory(versionDirectory);
            throw DownloadException.UnsupportedMetadata(
                $"下载完成但无法识别新安装的版本 {id}，已撤销。",
                $"The download completed but the newly installed version {id} could not be recognized; it was rolled back.");
        }
    }

    private static async Task ProcessFileAsync(
        DownloadClient client,
        GameDownloadJob job,
        GameDownloadStaging staging,
        PlannedFile file,
        string destinationPath,
        int index,
        CancellationToken ct)
    {
        var partPath = staging.PartPath(index);
        if (file.PrefetchedBytes is { } bytes)
        {
            if (bytes.LongLength != file.Size || !string.Equals(DownloadHash.ComputeSha1(bytes), file.Sha1, StringComparison.Ordinal))
                throw DownloadException.IntegrityFailure(
                    $"元数据内存文件 {file.RelativePath} 的大小或 SHA1 不匹配。",
                    $"In-memory metadata file {file.RelativePath} does not match its size or SHA1.");
            await File.WriteAllBytesAsync(partPath, bytes, ct).ConfigureAwait(false);
        }
        else
        {
            if (file.Url is null)
                throw DownloadException.UnsupportedMetadata(
                    $"下载计划缺少 URL：{file.RelativePath}", $"Download plan is missing a URL for {file.RelativePath}.");
            await client.DownloadToFileAsync(file.Url, partPath, file.Size, file.Sha1,
                received => job.Progress.AddReceived(received), ct).ConfigureAwait(false);
        }

        if (file.IsVersionFile)
        {
            var slash = file.RelativePath.LastIndexOf('/');
            var fileName = slash >= 0 ? file.RelativePath[(slash + 1)..] : file.RelativePath;
            DownloadPaths.ValidateFileName(fileName, "版本文件名");
            File.Move(partPath, Path.Combine(staging.VersionDirectory, fileName), overwrite: true);
        }
        else
        {
            var directory = Path.GetDirectoryName(destinationPath)
                ?? throw new DownloadException(DownloadErrorCodes.Io,
                    $"无法解析目标目录：{destinationPath}", $"Cannot resolve destination directory: {destinationPath}");
            Directory.CreateDirectory(directory);
            File.Move(partPath, destinationPath, overwrite: true);
        }
    }

    private static void RejectIfVersionExists(string versionDirectory, string id)
    {
        if (Directory.Exists(versionDirectory) || File.Exists(versionDirectory))
            throw new DownloadException(DownloadErrorCodes.AlreadyInstalled,
                $"版本 {id} 已存在，不会覆盖。", $"Version {id} is already installed and will not be overwritten.");
    }

    private static bool IsSameOrUnder(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(path, root, comparison)) return true;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, comparison);
    }

    private static async Task<string> ComputeFileSha1Async(string path, CancellationToken ct)
    {
#pragma warning disable CA5350 // SHA1 是 Minecraft 元数据协议规定的校验算法，并非安全用途
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
#pragma warning restore CA5350
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Downloads] 撤销版本目录失败 {directory}: {ex.Message}");
        }
    }
}
