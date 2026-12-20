// 协调器端到端测试：真实安装器 + fake HTTP + 真实 MinecraftParser；覆盖成功/失败/取消/复用/状态/单任务/关闭。
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using DeciLauncher.Downloading;
using MinecraftLaunch.Components.Parser;

namespace DeciLauncher.Tests;

public class DownloadCoordinatorTests
{
    private static readonly DownloadTestFixture Fx = new();

    private static string P(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static JsonElement State(GameDownloadCoordinator coordinator) =>
        JsonDocument.Parse(coordinator.GetStateJson()).RootElement.Clone();

    private static GameDownloadCoordinator Create(
        FakeHttpHandler handler,
        DownloadMessageLog log,
        DownloadTimeoutOptions? timeouts = null,
        Func<string, string, bool>? verifyInstalled = null,
        Func<string>? jobIdFactory = null)
        => new(() => handler, log.Send,
            timeouts ?? DownloadTestUtil.TestTimeouts(progressMs: 10),
            DownloadTestFixture.WindowsX64,
            verifyInstalled,
            jobIdFactory);

    private static void AssertAllExpectedFiles(string gameDir)
    {
        foreach (var pair in Fx.ExpectedFiles)
        {
            var path = P(gameDir, pair.Key);
            Assert.True(File.Exists(path), "missing file: " + pair.Key);
            Assert.Equal(pair.Value, File.ReadAllBytes(path));
        }
        Assert.False(File.Exists(P(gameDir, "libraries/" + Fx.OsxOnlyLibPath)));
    }

    private static void AssertNoStaging(string gameDir)
    {
        Assert.False(Directory.Exists(P(gameDir, GameDownloadStaging.DirectoryName)), "staging directory should be removed");
    }

    private static string VersionDirectory(string gameDir) => P(gameDir, "versions/" + DownloadTestFixture.VersionId);

    private static bool IsManifest(Uri uri) =>
        uri.AbsolutePath.EndsWith("/mc/game/version_manifest_v2.json", StringComparison.Ordinal);

    private static bool IsClientJar(Uri uri) => uri.AbsolutePath.EndsWith("/client.jar", StringComparison.Ordinal);

    [Fact]
    public async Task FullInstall_WithMirrorSource_Completes_AllFilesValid_AndParserRecognizes()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log, jobIdFactory: () => "job-full");

        coordinator.Start(101, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var path = Path.GetFullPath(tmp.GameDir);

        AssertAllExpectedFiles(tmp.GameDir);
        AssertNoStaging(tmp.GameDir);
        var parsedEntry = new MinecraftParser(tmp.GameDir).GetMinecraft(DownloadTestFixture.VersionId);
        Assert.NotNull(parsedEntry);

        // 安装结果必须与启动器的 classpath 布局一致：libraries/<artifact.path>（不能多一层 libraries/）。
        var classPath = LibraryPathMapper.BuildClassPath(parsedEntry!, tmp.GameDir);
        var classPathEntries = classPath.Split(Path.PathSeparator).Select(Path.GetFullPath).ToArray();
        Assert.NotEmpty(classPathEntries);
        Assert.Contains(P(tmp.GameDir, Fx.ClientJarRelativePath), classPathEntries);
        Assert.Contains(P(tmp.GameDir, "libraries/" + Fx.LibPath), classPathEntries);
        Assert.Contains(P(tmp.GameDir, "libraries/" + Fx.WindowsOnlyLibPath), classPathEntries);
        Assert.Contains(P(tmp.GameDir, "libraries/" + Fx.LwjglPath), classPathEntries);
        Assert.DoesNotContain(classPathEntries, p => p.Contains("libraries" + Path.DirectorySeparatorChar + "libraries", StringComparison.OrdinalIgnoreCase));
        Assert.All(classPathEntries, p => Assert.True(File.Exists(p) || p.EndsWith("osx-only-1.0.jar", StringComparison.Ordinal),
            "classpath entry should exist unless it is the rules-excluded osx-only library: " + p));

        var startedDocs = log.OfType("game-download-started");
        Assert.Single(startedDocs);
        var started = startedDocs[0].RootElement;
        Assert.Equal(101, started.GetProperty("requestId").GetInt64());
        Assert.Equal("job-full", started.GetProperty("jobId").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, started.GetProperty("versionId").GetString());
        Assert.Equal(path, started.GetProperty("path").GetString());
        Assert.Equal("mirror", started.GetProperty("source").GetString());

        var completedDocs = log.OfType("game-download-completed");
        Assert.Single(completedDocs);
        var completed = completedDocs[0].RootElement;
        Assert.Equal(101, completed.GetProperty("requestId").GetInt64());
        Assert.Equal("job-full", completed.GetProperty("jobId").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, completed.GetProperty("versionId").GetString());
        Assert.Equal(path, completed.GetProperty("path").GetString());

        Assert.False(log.HasType("game-download-failed"));
        Assert.False(log.HasType("game-download-cancelled"));

        var allTypes = log.Docs().Select(d => d.RootElement.GetProperty("type").GetString()).ToArray();
        Assert.Equal("game-download-started", allTypes[0]);
        Assert.Equal("game-download-completed", allTypes[^1]);

        var progress = log.OfType("game-download-progress").Select(d => d.RootElement.Clone()).ToList();
        Assert.NotEmpty(progress);
        Assert.Contains(progress, p => p.GetProperty("phase").GetString() == "metadata");
        Assert.Contains(progress, p => p.GetProperty("phase").GetString() == "download");
        Assert.Contains(progress, p => p.GetProperty("phase").GetString() == "commit");
        Assert.All(progress, p =>
        {
            Assert.Equal(101, p.GetProperty("requestId").GetInt64());
            Assert.Equal("job-full", p.GetProperty("jobId").GetString());
            Assert.Equal(DownloadTestFixture.VersionId, p.GetProperty("versionId").GetString());
            Assert.Equal(path, p.GetProperty("path").GetString());
            Assert.False(p.TryGetProperty("source", out _));
            Assert.InRange(p.GetProperty("completedBytes").GetInt64(), 0L, p.GetProperty("totalBytes").GetInt64());
            Assert.InRange(p.GetProperty("filesDone").GetInt32(), 0, p.GetProperty("filesTotal").GetInt32());
        });
        for (var i = 1; i < progress.Count; i++)
        {
            Assert.True(progress[i].GetProperty("completedBytes").GetInt64() >= progress[i - 1].GetProperty("completedBytes").GetInt64(),
                "completedBytes must be monotonic");
        }
        var lastProgress = progress[^1];
        Assert.Equal("commit", lastProgress.GetProperty("phase").GetString());
        Assert.Equal(Fx.ExpectedTotalBytes, lastProgress.GetProperty("totalBytes").GetInt64());
        Assert.Equal(Fx.ExpectedTotalBytes, lastProgress.GetProperty("completedBytes").GetInt64());
        Assert.Equal(Fx.ExpectedFileCount, lastProgress.GetProperty("filesTotal").GetInt32());
        Assert.Equal(Fx.ExpectedFileCount, lastProgress.GetProperty("filesDone").GetInt32());
        Assert.True(lastProgress.GetProperty("speedBytesPerSecond").GetInt64() >= 0);

        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, u => Assert.Equal("bmclapi2.bangbang93.com", u.Host));

        var state = State(coordinator);
        Assert.Equal("game-download-state", state.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        Assert.False(state.TryGetProperty("requestId", out _));
        var terminal = state.GetProperty("lastTerminal");
        Assert.Equal("completed", terminal.GetProperty("kind").GetString());
        Assert.Equal(101, terminal.GetProperty("requestId").GetInt64());
        Assert.Equal("job-full", terminal.GetProperty("jobId").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, terminal.GetProperty("versionId").GetString());
        Assert.Equal(path, terminal.GetProperty("path").GetString());
        Assert.False(terminal.TryGetProperty("code", out _));
        Assert.False(terminal.TryGetProperty("message", out _));
        Assert.False(coordinator.HasActiveJob);
    }

    [Fact]
    public void State_BeforeAnyJob_HasNullActiveAndNullTerminal()
    {
        var log = new DownloadMessageLog();
        var coordinator = Create(Fx.CreateHandler(), log);

        var state = State(coordinator);

        Assert.Equal("game-download-state", state.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("lastTerminal").ValueKind);
        Assert.False(state.TryGetProperty("requestId", out _));
        Assert.False(coordinator.HasActiveJob);
        Assert.Null(coordinator.ActiveJobId);
        Assert.Equal(0, log.Count);
    }

    [Fact]
    public async Task CommitValidationFailure_RollsBackNewVersion_AndReportsUnsupportedMetadata()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log, verifyInstalled: (_, _) => false, jobIdFactory: () => "job-verify");

        coordinator.Start(7, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(7, failed.GetProperty("requestId").GetInt64());
        Assert.Equal("job-verify", failed.GetProperty("jobId").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, failed.GetProperty("versionId").GetString());
        Assert.Equal(Path.GetFullPath(tmp.GameDir), failed.GetProperty("path").GetString());
        Assert.Equal("unsupported-metadata", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));

        // 版本目录已撤销，共享文件仍保留，暂存已清理。
        Assert.False(Directory.Exists(VersionDirectory(tmp.GameDir)));
        Assert.Equal(Fx.Asset1, File.ReadAllBytes(P(tmp.GameDir, Fx.Asset1RelativePath)));
        AssertNoStaging(tmp.GameDir);
        Assert.False(log.HasType("game-download-completed"));

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        var terminal = state.GetProperty("lastTerminal");
        Assert.Equal("failed", terminal.GetProperty("kind").GetString());
        Assert.Equal("unsupported-metadata", terminal.GetProperty("code").GetString());
        Assert.Equal("job-verify", terminal.GetProperty("jobId").GetString());
        Assert.Equal(7, terminal.GetProperty("requestId").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(terminal.GetProperty("message").GetString()));
        Assert.False(coordinator.HasActiveJob);
    }

    [Fact]
    public async Task Preflight_InvalidVersionId_IsRejectedWithNullJobId_AndNoHttp()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log, jobIdFactory: () => "never-used");

        coordinator.Start(201, "../evil", tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(201, failed.GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("jobId").ValueKind);
        Assert.Equal("../evil", failed.GetProperty("versionId").GetString());
        Assert.Equal(Path.GetFullPath(tmp.GameDir), failed.GetProperty("path").GetString());
        Assert.Equal("invalid-version", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.Equal(0, handler.CallCount);
        Assert.False(Directory.Exists(tmp.GameDir));
        Assert.False(coordinator.HasActiveJob);

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        var terminal = state.GetProperty("lastTerminal");
        Assert.Equal("failed", terminal.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, terminal.GetProperty("jobId").ValueKind);
        Assert.Equal("invalid-version", terminal.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Preflight_InvalidPath_IsRejectedWithRawPath_AndNoHttp()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log);
        var filePath = Path.Combine(tmp.Root, "not-a-directory.txt");
        await File.WriteAllTextAsync(filePath, "x", TestContext.Current.CancellationToken);

        coordinator.Start(202, DownloadTestFixture.VersionId, filePath, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(202, failed.GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("jobId").ValueKind);
        Assert.Equal(DownloadTestFixture.VersionId, failed.GetProperty("versionId").GetString());
        Assert.Equal(filePath, failed.GetProperty("path").GetString());
        Assert.Equal("invalid-path", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.Equal(0, handler.CallCount);
        Assert.False(coordinator.HasActiveJob);
        Assert.Equal("invalid-path", State(coordinator).GetProperty("lastTerminal").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Preflight_InvalidSource_IsRejectedWithInvalidRequest_AndNoHttp()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log);

        coordinator.Start(203, DownloadTestFixture.VersionId, tmp.GameDir, "ftp");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(203, failed.GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("jobId").ValueKind);
        Assert.Equal("invalid-request", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.Equal(0, handler.CallCount);
        Assert.False(Directory.Exists(tmp.GameDir));
        Assert.Equal("invalid-request", State(coordinator).GetProperty("lastTerminal").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AlreadyInstalled_IsRejectedWithoutHttp_AndDoesNotTouchExistingFiles()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log, jobIdFactory: () => "never-used");
        var existingDirectory = VersionDirectory(tmp.GameDir);
        Directory.CreateDirectory(existingDirectory);
        var marker = Path.Combine(existingDirectory, "marker.txt");
        await File.WriteAllTextAsync(marker, "keep", TestContext.Current.CancellationToken);

        coordinator.Start(301, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(301, failed.GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("jobId").ValueKind);
        Assert.Equal("already-installed", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.Equal(0, handler.CallCount);
        Assert.True(File.Exists(marker));
        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.False(Directory.Exists(P(tmp.GameDir, GameDownloadStaging.DirectoryName)));

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        var terminal = state.GetProperty("lastTerminal");
        Assert.Equal("failed", terminal.GetProperty("kind").GetString());
        Assert.Equal("already-installed", terminal.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, terminal.GetProperty("jobId").ValueKind);
    }

    [Fact]
    public async Task Busy_SecondStartIsRejected_ButActiveJobContinues_AndStateShowsBoth()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var manifestGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manifestEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsManifest(request.RequestUri!))
            {
                manifestEntered.TrySetResult(true);
                await manifestGate.Task.WaitAsync(ct);
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-busy");

        coordinator.Start(401, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await manifestEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(coordinator.HasActiveJob);
        Assert.Equal("job-busy", coordinator.ActiveJobId);

        coordinator.Start(402, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(402, failed.GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("jobId").ValueKind);
        Assert.Equal("busy", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.Equal(DownloadTestFixture.VersionId, failed.GetProperty("versionId").GetString());
        Assert.Equal(Path.GetFullPath(tmp.GameDir), failed.GetProperty("path").GetString());

        var during = State(coordinator);
        Assert.Equal("job-busy", during.GetProperty("active").GetProperty("jobId").GetString());
        Assert.Equal(401, during.GetProperty("active").GetProperty("requestId").GetInt64());
        Assert.Equal("failed", during.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(402, during.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
        Assert.Equal("busy", during.GetProperty("lastTerminal").GetProperty("code").GetString());
        Assert.True(coordinator.HasActiveJob);
        Assert.Equal("job-busy", coordinator.ActiveJobId);

        manifestGate.TrySetResult(true);
        await coordinator.WaitForIdleAsync();

        var completedDocs = log.OfType("game-download-completed");
        Assert.Single(completedDocs);
        Assert.Equal(401, completedDocs[0].RootElement.GetProperty("requestId").GetInt64());
        AssertAllExpectedFiles(tmp.GameDir);
        AssertNoStaging(tmp.GameDir);

        var after = State(coordinator);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("active").ValueKind);
        Assert.Equal("completed", after.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(401, after.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
        Assert.False(coordinator.HasActiveJob);
    }

    [Fact]
    public async Task NewStart_ClearsPreviousTerminal_AndStateShowsOnlyActive()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var clientJarGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientJarEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsClientJar(request.RequestUri!))
            {
                clientJarEntered.TrySetResult(true);
                await clientJarGate.Task.WaitAsync(ct);
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-a");

        coordinator.Start(11, DownloadTestFixture.VersionId, tmp.GameDir, "bogus");
        await coordinator.WaitForIdleAsync();
        Assert.Equal("failed", State(coordinator).GetProperty("lastTerminal").GetProperty("kind").GetString());

        coordinator.Start(12, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await clientJarEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var during = State(coordinator);
        Assert.Equal("job-a", during.GetProperty("active").GetProperty("jobId").GetString());
        Assert.Equal(12, during.GetProperty("active").GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, during.GetProperty("lastTerminal").ValueKind);

        clientJarGate.TrySetResult(true);
        await coordinator.WaitForIdleAsync();

        var after = State(coordinator);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("active").ValueKind);
        Assert.Equal("completed", after.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(12, after.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
        AssertAllExpectedFiles(tmp.GameDir);
    }

    [Fact]
    public async Task CancelDuringDownload_ReportsCancelled_RemovesStaging_AndIsIdempotent()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var clientJarGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientJarEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsClientJar(request.RequestUri!))
            {
                clientJarEntered.TrySetResult(true);
                await clientJarGate.Task.WaitAsync(ct);
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-cancel");

        coordinator.Start(501, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await clientJarEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(coordinator.HasActiveJob);

        coordinator.Cancel("job-cancel");
        await coordinator.WaitForIdleAsync();
        clientJarGate.TrySetResult(true);

        var cancelledDocs = log.OfType("game-download-cancelled");
        Assert.Single(cancelledDocs);
        var cancelled = cancelledDocs[0].RootElement;
        Assert.Equal(501, cancelled.GetProperty("requestId").GetInt64());
        Assert.Equal("job-cancel", cancelled.GetProperty("jobId").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, cancelled.GetProperty("versionId").GetString());
        Assert.Equal(Path.GetFullPath(tmp.GameDir), cancelled.GetProperty("path").GetString());
        Assert.False(log.HasType("game-download-completed"));
        Assert.False(log.HasType("game-download-failed"));

        Assert.False(Directory.Exists(VersionDirectory(tmp.GameDir)));
        AssertNoStaging(tmp.GameDir);

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        var terminal = state.GetProperty("lastTerminal");
        Assert.Equal("cancelled", terminal.GetProperty("kind").GetString());
        Assert.Equal(501, terminal.GetProperty("requestId").GetInt64());
        Assert.Equal("job-cancel", terminal.GetProperty("jobId").GetString());
        Assert.False(terminal.TryGetProperty("code", out _));
        Assert.False(coordinator.HasActiveJob);

        // 取消幂等：终态后重复/未知 jobId 不改变任何东西。
        var countAfter = log.Count;
        coordinator.Cancel("job-cancel");
        coordinator.Cancel("unknown");
        coordinator.Cancel(null);
        await Task.Delay(40, TestContext.Current.CancellationToken);
        Assert.Equal(countAfter, log.Count);

        // 取消后仍可重新开始（版本目录未留下）。
        coordinator.Start(502, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();
        var completedDocs = log.OfType("game-download-completed");
        Assert.Single(completedDocs);
        Assert.Equal(502, completedDocs[0].RootElement.GetProperty("requestId").GetInt64());
        AssertAllExpectedFiles(tmp.GameDir);
        AssertNoStaging(tmp.GameDir);
    }

    [Fact]
    public async Task OldJobIdCancellation_DoesNotAffectNewTask()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var firstManifestEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondManifestEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondManifestGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manifestAttempts = 0;
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsManifest(request.RequestUri!))
            {
                var attempt = Interlocked.Increment(ref manifestAttempts);
                if (attempt == 1)
                {
                    firstManifestEntered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct);
                }
                if (attempt == 2)
                {
                    secondManifestEntered.TrySetResult(true);
                    await secondManifestGate.Task.WaitAsync(ct);
                }
            }
            return Fx.Route(request);
        });
        var ids = new Queue<string>(new[] { "job-1", "job-2" });
        var coordinator = Create(handler, log, jobIdFactory: () => ids.Dequeue());

        coordinator.Start(601, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await firstManifestEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        coordinator.Cancel("job-1");
        await coordinator.WaitForIdleAsync();
        Assert.Single(log.OfType("game-download-cancelled"));
        Assert.False(log.HasType("game-download-completed"));

        coordinator.Start(602, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await secondManifestEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("job-2", coordinator.ActiveJobId);

        coordinator.Cancel("job-1");
        coordinator.Cancel("unknown-job");
        await Task.Delay(80, TestContext.Current.CancellationToken);
        Assert.True(coordinator.HasActiveJob);
        Assert.Equal("job-2", coordinator.ActiveJobId);

        secondManifestGate.TrySetResult(true);
        await coordinator.WaitForIdleAsync();

        var completedDocs = log.OfType("game-download-completed");
        Assert.Single(completedDocs);
        Assert.Equal(602, completedDocs[0].RootElement.GetProperty("requestId").GetInt64());
        Assert.Equal("job-2", completedDocs[0].RootElement.GetProperty("jobId").GetString());
        AssertAllExpectedFiles(tmp.GameDir);
        AssertNoStaging(tmp.GameDir);
    }

    [Fact]
    public async Task CancelAfterCommitStarted_IsIneffective_AndTaskCompletes()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        GameDownloadCoordinator? coordinator = null;
        var activeDuringVerify = false;
        var verifyCalls = 0;
        coordinator = Create(handler, log, verifyInstalled: (_, _) =>
        {
            verifyCalls++;
            coordinator!.Cancel("job-commit");
            activeDuringVerify = coordinator.HasActiveJob;
            return true;
        }, jobIdFactory: () => "job-commit");

        coordinator.Start(701, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        Assert.Equal(1, verifyCalls);
        Assert.True(activeDuringVerify);
        var completedDocs = log.OfType("game-download-completed");
        Assert.Single(completedDocs);
        Assert.Equal(701, completedDocs[0].RootElement.GetProperty("requestId").GetInt64());
        Assert.Equal("job-commit", completedDocs[0].RootElement.GetProperty("jobId").GetString());
        Assert.False(log.HasType("game-download-cancelled"));
        Assert.False(log.HasType("game-download-failed"));
        AssertAllExpectedFiles(tmp.GameDir);

        var state = State(coordinator);
        Assert.Equal("completed", state.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(701, state.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
    }

    [Fact]
    public async Task RuntimeHashMismatch_FailsWithIntegrity_RetainsJobId_AndLeavesNoVersion()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler((request, ct) =>
        {
            if (IsClientJar(request.RequestUri!))
                return Task.FromResult(DownloadTestUtil.Ok(DownloadTestUtil.Utf8("corrupted-client-jar-contents")));
            return Task.FromResult(Fx.Route(request));
        });
        var coordinator = Create(handler, log,
            DownloadTestUtil.TestTimeouts(progressMs: 10, attemptsPerCandidate: 1, rounds: 1),
            jobIdFactory: () => "job-bad");

        coordinator.Start(801, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(801, failed.GetProperty("requestId").GetInt64());
        Assert.Equal("job-bad", failed.GetProperty("jobId").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, failed.GetProperty("versionId").GetString());
        Assert.Equal(Path.GetFullPath(tmp.GameDir), failed.GetProperty("path").GetString());
        Assert.Equal("integrity", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.False(Directory.Exists(VersionDirectory(tmp.GameDir)));
        AssertNoStaging(tmp.GameDir);
        Assert.False(log.HasType("game-download-completed"));

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        var terminal = state.GetProperty("lastTerminal");
        Assert.Equal("failed", terminal.GetProperty("kind").GetString());
        Assert.Equal("integrity", terminal.GetProperty("code").GetString());
        Assert.Equal("job-bad", terminal.GetProperty("jobId").GetString());
        Assert.Equal(801, terminal.GetProperty("requestId").GetInt64());
    }

    [Fact]
    public async Task UnknownVersionInManifest_FailsAsInvalidVersion_WithJobId_AndNoFilesCreated()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log,
            DownloadTestUtil.TestTimeouts(progressMs: 10, attemptsPerCandidate: 1, rounds: 1),
            jobIdFactory: () => "job-unknown");

        coordinator.Start(1201, "1.20.5", tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal(1201, failed.GetProperty("requestId").GetInt64());
        Assert.Equal("job-unknown", failed.GetProperty("jobId").GetString());
        Assert.Equal("1.20.5", failed.GetProperty("versionId").GetString());
        Assert.Equal("invalid-version", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.False(Directory.Exists(tmp.GameDir));
    }

    [Fact]
    public async Task MetadataIntegrityFailure_AbortsBeforeCreatingAnything()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler((request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/1.20.4.json", StringComparison.Ordinal))
                return Task.FromResult(DownloadTestUtil.Ok(DownloadTestUtil.Utf8("{}")));
            return Task.FromResult(Fx.Route(request));
        });
        var coordinator = Create(handler, log,
            DownloadTestUtil.TestTimeouts(progressMs: 10, attemptsPerCandidate: 1, rounds: 1),
            jobIdFactory: () => "job-meta");

        coordinator.Start(802, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        var failedDocs = log.OfType("game-download-failed");
        Assert.Single(failedDocs);
        var failed = failedDocs[0].RootElement;
        Assert.Equal("job-meta", failed.GetProperty("jobId").GetString());
        Assert.Equal(802, failed.GetProperty("requestId").GetInt64());
        Assert.Equal("integrity", failed.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("message").GetString()));
        Assert.False(Directory.Exists(tmp.GameDir));
        Assert.False(coordinator.HasActiveJob);
        Assert.Equal(JsonValueKind.Null, State(coordinator).GetProperty("active").ValueKind);
    }

    [Fact]
    public async Task Start_CleansLeftoverStaging_WithoutDeletingUnrelatedFiles()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log, jobIdFactory: () => "job-clean");
        Directory.CreateDirectory(tmp.GameDir);
        var stalePart = P(tmp.GameDir, ".decilauncher-downloads/stale-job/parts/0.part");
        Directory.CreateDirectory(Path.GetDirectoryName(stalePart)!);
        await File.WriteAllTextAsync(stalePart, "stale", TestContext.Current.CancellationToken);
        var keepFile = P(tmp.GameDir, "keep.txt");
        await File.WriteAllTextAsync(keepFile, "keep", TestContext.Current.CancellationToken);

        coordinator.Start(1301, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        Assert.False(Directory.Exists(P(tmp.GameDir, ".decilauncher-downloads")));
        Assert.True(File.Exists(keepFile));
        AssertAllExpectedFiles(tmp.GameDir);
        Assert.Single(log.OfType("game-download-completed"));
    }

    [Fact]
    public async Task Reuse_ValidSharedFilesAreCounted_AndCorruptOnesReplaced()
    {
        using var tmp = new TempGameRoot();
        var log1 = new DownloadMessageLog();
        var coordinator1 = Create(Fx.CreateHandler(), log1, jobIdFactory: () => "job-reuse-1");
        coordinator1.Start(111, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator1.WaitForIdleAsync();
        Assert.Single(log1.OfType("game-download-completed"));

        // 移除版本专属目录以允许重装；共享文件保留，其中 asset1 同长度损坏、lib 截断。
        Directory.Delete(VersionDirectory(tmp.GameDir), recursive: true);
        await File.WriteAllBytesAsync(P(tmp.GameDir, Fx.Asset1RelativePath), new byte[Fx.Asset1.Length], TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(P(tmp.GameDir, "libraries/" + Fx.LibPath), "truncated", TestContext.Current.CancellationToken);

        var log2 = new DownloadMessageLog();
        var handler2 = Fx.CreateHandler();
        var coordinator2 = Create(handler2, log2, jobIdFactory: () => "job-reuse-2");
        coordinator2.Start(112, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator2.WaitForIdleAsync();

        AssertAllExpectedFiles(tmp.GameDir);
        AssertNoStaging(tmp.GameDir);
        var completedDocs = log2.OfType("game-download-completed");
        Assert.Single(completedDocs);
        Assert.Equal(112, completedDocs[0].RootElement.GetProperty("requestId").GetInt64());
        Assert.Equal("job-reuse-2", completedDocs[0].RootElement.GetProperty("jobId").GetString());

        var progress = log2.OfType("game-download-progress").Select(d => d.RootElement.Clone()).ToList();
        var downloadPhase = progress.Where(p => p.GetProperty("phase").GetString() == "download").ToList();
        Assert.NotEmpty(downloadPhase);
        long reusedBytes = Fx.ExpectedTotalBytes - Fx.ClientJar.Length - Fx.VersionJsonBytes.Length - Fx.Asset1.Length - Fx.LibJar.Length;
        int reusedFiles = Fx.ExpectedFileCount - 4;
        Assert.Contains(downloadPhase, p =>
            p.GetProperty("completedBytes").GetInt64() == reusedBytes &&
            p.GetProperty("filesDone").GetInt32() == reusedFiles);
        for (var i = 1; i < progress.Count; i++)
            Assert.True(progress[i].GetProperty("completedBytes").GetInt64() >= progress[i - 1].GetProperty("completedBytes").GetInt64());
        var finalProgress = progress[^1];
        Assert.Equal(Fx.ExpectedTotalBytes, finalProgress.GetProperty("completedBytes").GetInt64());
        Assert.Equal(Fx.ExpectedFileCount, finalProgress.GetProperty("filesDone").GetInt32());

        // 损坏的两个共享文件重新下载；版本专属文件总是重新下载；未损坏的共享文件不请求。
        Assert.Contains(handler2.Requests, u => u.AbsolutePath.EndsWith("/" + Fx.Asset1Sha1, StringComparison.Ordinal));
        Assert.Contains(handler2.Requests, u => u.AbsolutePath.EndsWith("/lib-1.0.jar", StringComparison.Ordinal));
        Assert.Contains(handler2.Requests, u => IsClientJar(u));
        Assert.DoesNotContain(handler2.Requests, u => u.AbsolutePath.EndsWith("/" + Fx.Asset2Sha1, StringComparison.Ordinal));
        Assert.DoesNotContain(handler2.Requests, u => u.AbsolutePath.EndsWith("/" + DownloadTestFixture.LogFileName, StringComparison.Ordinal));

        var state = State(coordinator2);
        Assert.Equal("completed", state.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(112, state.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
    }

    [Fact]
    public async Task ListGameVersions_ReturnsAllEntriesAndLatestFromManifest()
    {
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log);

        await coordinator.RequestVersionListAsync(55, "mirror");

        var listDocs = log.OfType("game-version-list");
        Assert.Single(listDocs);
        var root = listDocs[0].RootElement;
        Assert.Equal(55, root.GetProperty("requestId").GetInt64());
        Assert.Equal("mirror", root.GetProperty("source").GetString());
        Assert.Equal(DownloadTestFixture.VersionId, root.GetProperty("latestRelease").GetString());
        Assert.Equal(DownloadTestFixture.SnapshotId, root.GetProperty("latestSnapshot").GetString());
        var versions = root.GetProperty("versions");
        Assert.Equal(2, versions.GetArrayLength());
        Assert.Equal(DownloadTestFixture.VersionId, versions[0].GetProperty("id").GetString());
        Assert.Equal("release", versions[0].GetProperty("type").GetString());
        Assert.Equal("2023-12-07T12:00:00+00:00", versions[0].GetProperty("releaseTime").GetString());
        Assert.Equal(DownloadTestFixture.SnapshotId, versions[1].GetProperty("id").GetString());
        Assert.Equal("snapshot", versions[1].GetProperty("type").GetString());
        Assert.Equal("2024-01-17T12:00:00+00:00", versions[1].GetProperty("releaseTime").GetString());
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, u => Assert.Equal("bmclapi2.bangbang93.com", u.Host));
        Assert.False(log.HasType("game-version-list-error"));
        Assert.False(coordinator.HasActiveJob);
    }

    [Fact]
    public async Task ListGameVersions_OfficialFirst_QueriesOfficialFirst_AndReportsRequestedSource()
    {
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log);

        await coordinator.RequestVersionListAsync(56, "official-first");

        var listDocs = log.OfType("game-version-list");
        Assert.Single(listDocs);
        Assert.Equal("official-first", listDocs[0].RootElement.GetProperty("source").GetString());
        Assert.Equal("piston-meta.mojang.com", handler.Requests[0].Host);
        Assert.Equal("piston-meta.mojang.com", handler.Requests[^1].Host);
    }

    [Fact]
    public async Task ListGameVersions_NetworkFailure_SendsError_DoesNotThrow_AndLeavesStateUntouched()
    {
        var log = new DownloadMessageLog();
        var handler = new FakeHttpHandler(_ => DownloadTestUtil.Status(HttpStatusCode.BadGateway));
        var coordinator = Create(handler, log,
            DownloadTestUtil.TestTimeouts(progressMs: 10, attemptsPerCandidate: 1, rounds: 1));

        await coordinator.RequestVersionListAsync(57, "mirror");

        var errorDocs = log.OfType("game-version-list-error");
        Assert.Single(errorDocs);
        var error = errorDocs[0].RootElement;
        Assert.Equal(57, error.GetProperty("requestId").GetInt64());
        Assert.Equal("network", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.False(log.HasType("game-version-list"));
        Assert.Equal(2, handler.CallCount);

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("lastTerminal").ValueKind);
    }

    [Fact]
    public async Task ListGameVersions_InvalidSource_SendsInvalidRequest_WithoutHttp()
    {
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler();
        var coordinator = Create(handler, log);

        await coordinator.RequestVersionListAsync(58, "not-a-source");

        var errorDocs = log.OfType("game-version-list-error");
        Assert.Single(errorDocs);
        var error = errorDocs[0].RootElement;
        Assert.Equal(58, error.GetProperty("requestId").GetInt64());
        Assert.Equal("invalid-request", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task ListGameVersions_InvalidManifest_SendsUnsupportedMetadataError()
    {
        var log = new DownloadMessageLog();
        var handler = Fx.CreateHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(DownloadTestUtil.Utf8("{}"))));
        var coordinator = Create(handler, log,
            DownloadTestUtil.TestTimeouts(progressMs: 10, attemptsPerCandidate: 1, rounds: 1));

        await coordinator.RequestVersionListAsync(59, "official");

        var errorDocs = log.OfType("game-version-list-error");
        Assert.Single(errorDocs);
        var error = errorDocs[0].RootElement;
        Assert.Equal(59, error.GetProperty("requestId").GetInt64());
        Assert.Equal("unsupported-metadata", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task VersionList_WhileDownloadIsActive_DoesNotDisturbJobOrState()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var clientJarGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientJarEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsClientJar(request.RequestUri!))
            {
                clientJarEntered.TrySetResult(true);
                await clientJarGate.Task.WaitAsync(ct);
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-list");

        coordinator.Start(901, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await clientJarEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var before = State(coordinator);
        var beforeJob = before.GetProperty("active").GetProperty("jobId").GetString();

        await coordinator.RequestVersionListAsync(902, "mirror");

        Assert.Single(log.OfType("game-version-list"));
        var after = State(coordinator);
        Assert.Equal(beforeJob, after.GetProperty("active").GetProperty("jobId").GetString());
        Assert.Equal(901, after.GetProperty("active").GetProperty("requestId").GetInt64());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("lastTerminal").ValueKind);

        clientJarGate.TrySetResult(true);
        await coordinator.WaitForIdleAsync();

        var completedDocs = log.OfType("game-download-completed");
        Assert.Single(completedDocs);
        Assert.Equal(901, completedDocs[0].RootElement.GetProperty("requestId").GetInt64());
        AssertAllExpectedFiles(tmp.GameDir);
        Assert.Equal("completed", State(coordinator).GetProperty("lastTerminal").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Shutdown_CancelsActiveJob_MutesFurtherEvents_AndReturnsWhenCleanedUp()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var clientJarGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientJarEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsClientJar(request.RequestUri!))
            {
                clientJarEntered.TrySetResult(true);
                await clientJarGate.Task.WaitAsync(ct);
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-shut");

        coordinator.Start(1001, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await clientJarEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var graceful = coordinator.Shutdown(TimeSpan.FromSeconds(5));

        Assert.True(graceful);
        Assert.False(coordinator.HasActiveJob);
        Assert.False(Directory.Exists(VersionDirectory(tmp.GameDir)));
        AssertNoStaging(tmp.GameDir);
        Assert.False(log.HasType("game-download-cancelled"));
        Assert.False(log.HasType("game-download-completed"));
        Assert.False(log.HasType("game-download-failed"));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var afterCount = log.Count;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(afterCount, log.Count);

        var state = State(coordinator);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("active").ValueKind);
        Assert.Equal("cancelled", state.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(1001, state.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
    }

    [Fact]
    public async Task Shutdown_WithUnresponsiveHandler_ReturnsFalseWithinBound_ThenFinishesWhenReleased()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, _) =>
        {
            if (IsClientJar(request.RequestUri!))
            {
                entered.TrySetResult(true);
                await release.Task;
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-stuck");

        coordinator.Start(1002, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        var graceful = coordinator.Shutdown(TimeSpan.FromMilliseconds(200));
        sw.Stop();

        Assert.False(graceful);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "Shutdown must be bounded: " + sw.Elapsed);
        Assert.True(coordinator.HasActiveJob);

        release.TrySetResult(true);
        await coordinator.WaitForIdleAsync();

        Assert.False(coordinator.HasActiveJob);
        Assert.False(log.HasType("game-download-completed"));
        Assert.False(log.HasType("game-download-cancelled"));
        Assert.False(log.HasType("game-download-failed"));
        Assert.Equal(JsonValueKind.Null, State(coordinator).GetProperty("active").ValueKind);
    }

    [Fact]
    public async Task Download_UsesAtMostEightConcurrentRequests()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var sync = new object();
        var current = 0;
        var max = 0;
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            lock (sync)
            {
                current++;
                if (current > max) max = current;
            }
            try
            {
                await Task.Delay(60, ct);
                return Fx.Route(request);
            }
            finally
            {
                lock (sync) current--;
            }
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-par");

        coordinator.Start(1101, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await coordinator.WaitForIdleAsync();

        Assert.InRange(max, 2, 8);
        AssertAllExpectedFiles(tmp.GameDir);
        Assert.Single(log.OfType("game-download-completed"));
    }

    [Fact]
    public async Task PostStateSnapshot_IsEnqueuedInOrder_AndReflectsActiveThenTerminal()
    {
        using var tmp = new TempGameRoot();
        var log = new DownloadMessageLog();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Fx.CreateHandler(async (request, ct) =>
        {
            if (IsClientJar(request.RequestUri!))
            {
                entered.TrySetResult(true);
                await gate.Task.WaitAsync(ct);
            }
            return Fx.Route(request);
        });
        var coordinator = Create(handler, log, jobIdFactory: () => "job-order");

        coordinator.Start(1201, DownloadTestFixture.VersionId, tmp.GameDir, "mirror");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        coordinator.PostStateSnapshot();
        await DownloadTestUtil.WaitUntilAsync(() => log.HasType("game-download-state"), "active state snapshot sent");

        var docsDuring = log.Docs();
        var activeSnapshotIndex = docsDuring.FindIndex(d => d.RootElement.GetProperty("type").GetString() == "game-download-state");
        Assert.True(activeSnapshotIndex >= 0);
        var activeSnapshot = docsDuring[activeSnapshotIndex].RootElement.GetProperty("active");
        Assert.Equal("job-order", activeSnapshot.GetProperty("jobId").GetString());
        Assert.Equal(1201, activeSnapshot.GetProperty("requestId").GetInt64());
        Assert.Equal("download", activeSnapshot.GetProperty("phase").GetString());
        Assert.DoesNotContain(docsDuring, d => d.RootElement.GetProperty("type").GetString() == "game-download-completed");
        Assert.True(activeSnapshot.GetProperty("completedBytes").GetInt64() <= Fx.ExpectedTotalBytes);

        gate.TrySetResult(true);
        await coordinator.WaitForIdleAsync();

        var docsAfter = log.Docs();
        var completedIndex = docsAfter.FindIndex(d => d.RootElement.GetProperty("type").GetString() == "game-download-completed");
        Assert.True(completedIndex > activeSnapshotIndex, "state snapshot queued before the terminal event must stay before it");
        Assert.Equal(docsAfter.Count - 1, completedIndex);

        coordinator.PostStateSnapshot();
        var docsFinal = log.Docs();
        var finalState = docsFinal[^1].RootElement;
        Assert.Equal("game-download-state", finalState.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, finalState.GetProperty("active").ValueKind);
        Assert.Equal("completed", finalState.GetProperty("lastTerminal").GetProperty("kind").GetString());
        Assert.Equal(1201, finalState.GetProperty("lastTerminal").GetProperty("requestId").GetInt64());
        Assert.Equal("job-order", finalState.GetProperty("lastTerminal").GetProperty("jobId").GetString());
        Assert.All(docsFinal, d => Assert.True(d.RootElement.GetProperty("type").GetString() != "game-download-progress"
            || d.RootElement.GetProperty("completedBytes").GetInt64() <= Fx.ExpectedTotalBytes));
    }

    [Fact]
    public async Task Shutdown_CancelsPendingVersionListRequest_AndStaysSilent()
    {
        var log = new DownloadMessageLog();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct);
            return DownloadTestUtil.Status(HttpStatusCode.InternalServerError);
        });
        var coordinator = Create(handler, log);

        var listTask = coordinator.RequestVersionListAsync(1501, "mirror");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        var graceful = coordinator.Shutdown(TimeSpan.FromSeconds(5));
        sw.Stop();

        Assert.True(graceful);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "shutdown should promptly cancel pending list request: " + sw.Elapsed);
        await listTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.CallCount);
        Assert.False(log.HasType("game-version-list"));
        Assert.False(log.HasType("game-version-list-error"));
        Assert.Equal(JsonValueKind.Null, State(coordinator).GetProperty("active").ValueKind);
        Assert.Equal(JsonValueKind.Null, State(coordinator).GetProperty("lastTerminal").ValueKind);

        // 关闭后新的列表请求立即静默结束，不再访问网络。
        await coordinator.RequestVersionListAsync(1502, "mirror");
        Assert.Equal(1, handler.CallCount);
        Assert.Equal(0, log.Count);
    }

    [Fact]
    public async Task Shutdown_WithUnresponsiveVersionListHandler_IsBounded_ThenMutesLateResponse()
    {
        var log = new DownloadMessageLog();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpHandler(async (_, _) =>
        {
            entered.TrySetResult(true);
            await release.Task;
            return DownloadTestUtil.Ok(Fx.ManifestBytes);
        });
        var coordinator = Create(handler, log);

        var listTask = coordinator.RequestVersionListAsync(1503, "mirror");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        var graceful = coordinator.Shutdown(TimeSpan.FromMilliseconds(200));
        sw.Stop();

        Assert.False(graceful);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "shutdown must be bounded: " + sw.Elapsed);

        release.TrySetResult(true);
        await listTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(log.HasType("game-version-list"));
        Assert.False(log.HasType("game-version-list-error"));
        Assert.Equal(0, log.Count);
    }
}
