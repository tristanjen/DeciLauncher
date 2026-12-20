// DownloadProgressState / SpeedMeter / DownloadCancellationGate 单元测试。
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadProgressAndGateTests
{
    [Fact]
    public void Progress_InitialState_IsMetadataWithZeros()
    {
        var state = new DownloadProgressState();

        var snapshot = state.Snapshot();

        Assert.Equal(DownloadPhases.Metadata, snapshot.Phase);
        Assert.Equal(0L, snapshot.CompletedBytes);
        Assert.Equal(0L, snapshot.TotalBytes);
        Assert.Equal(0, snapshot.FilesDone);
        Assert.Equal(0, snapshot.FilesTotal);
        Assert.Equal(0L, snapshot.SpeedBytesPerSecond);
    }

    [Fact]
    public void Progress_InitializePlan_CountsReusedFiles()
    {
        var state = new DownloadProgressState();

        state.InitializePlan(totalBytes: 1000, filesTotal: 5, reusedBytes: 250, reusedFiles: 2);

        var snapshot = state.Snapshot();
        Assert.Equal(1000L, snapshot.TotalBytes);
        Assert.Equal(5, snapshot.FilesTotal);
        Assert.Equal(250L, snapshot.CompletedBytes);
        Assert.Equal(2, snapshot.FilesDone);
        Assert.Equal(DownloadPhases.Metadata, snapshot.Phase);
    }

    [Fact]
    public void Progress_InitializePlan_ClampsReusedValues()
    {
        var state = new DownloadProgressState();

        state.InitializePlan(100, 2, 500, 10);
        var snapshot = state.Snapshot();
        Assert.Equal(100L, snapshot.CompletedBytes);
        Assert.Equal(2, snapshot.FilesDone);

        state.InitializePlan(100, 2, -50, -3);
        snapshot = state.Snapshot();
        Assert.Equal(0L, snapshot.CompletedBytes);
        Assert.Equal(0, snapshot.FilesDone);
    }

    [Fact]
    public void Progress_AddReceived_OnlyAffectsSpeed_NotCompletedBytes()
    {
        var state = new DownloadProgressState();
        state.InitializePlan(1000, 3, 0, 0);

        state.AddReceived(500);
        var snapshot = state.Snapshot();

        Assert.Equal(0L, snapshot.CompletedBytes);
        Assert.Equal(0, snapshot.FilesDone);
        Assert.True(snapshot.SpeedBytesPerSecond > 0);
    }

    [Fact]
    public void Progress_MarkFileCompleted_IsMonotonicAndClamped()
    {
        var state = new DownloadProgressState();
        state.InitializePlan(100, 2, 0, 0);

        state.MarkFileCompleted(40);
        var first = state.Snapshot();
        Assert.Equal(40L, first.CompletedBytes);
        Assert.Equal(1, first.FilesDone);

        state.MarkFileCompleted(80);
        var second = state.Snapshot();
        Assert.Equal(100L, second.CompletedBytes);
        Assert.Equal(2, second.FilesDone);

        state.MarkFileCompleted(10);
        var third = state.Snapshot();
        Assert.Equal(100L, third.CompletedBytes);
        Assert.Equal(2, third.FilesDone);
        Assert.True(third.CompletedBytes >= second.CompletedBytes);
    }

    [Fact]
    public void Progress_SetPhase_IsReflectedInSnapshot()
    {
        var state = new DownloadProgressState();

        state.SetPhase(DownloadPhases.Download);
        Assert.Equal("download", state.Snapshot().Phase);

        state.SetPhase(DownloadPhases.Commit);
        Assert.Equal("commit", state.Snapshot().Phase);
    }

    [Fact]
    public async Task Progress_ConcurrentUpdates_DoNotExceedTotalOrFilesTotal()
    {
        var state = new DownloadProgressState();
        state.InitializePlan(1000, 100, 0, 0);

        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                state.AddReceived(10);
                state.MarkFileCompleted(10);
            }
        }, TestContext.Current.CancellationToken));
        await Task.WhenAll(workers);

        var snapshot = state.Snapshot();
        Assert.Equal(1000L, snapshot.CompletedBytes);
        Assert.Equal(100, snapshot.FilesDone);
        Assert.InRange(snapshot.CompletedBytes, 0L, snapshot.TotalBytes);
        Assert.InRange(snapshot.FilesDone, 0, snapshot.FilesTotal);
    }

    [Fact]
    public void SpeedMeter_EmptyIsZero() => Assert.Equal(0L, new SpeedMeter().BytesPerSecond());

    [Fact]
    public void SpeedMeter_ComputesBytesPerSecondOverWindow()
    {
        long now = 0;
        var meter = new SpeedMeter(TimeSpan.FromSeconds(3), () => now);

        meter.Add(1000);          // t = 0
        now = 1000;
        meter.Add(500);           // t = 1000
        Assert.Equal(1500L, meter.BytesPerSecond());

        now = 2001;               // 老样本仍在窗口内（2001 <= 3000）
        Assert.Equal(749L, meter.BytesPerSecond());

        now = 3001;               // t = 0 的样本被移除 → 500 * 1000 / 2001
        Assert.Equal(249L, meter.BytesPerSecond());

        now = 4001;               // t = 1000 的样本也被移除
        Assert.Equal(0L, meter.BytesPerSecond());
    }

    [Fact]
    public void SpeedMeter_TrimsOldSamplesButKeepsRecentOnes()
    {
        long now = 0;
        var meter = new SpeedMeter(TimeSpan.FromSeconds(3), () => now);

        meter.Add(1000);          // t = 0
        now = 2000;
        meter.Add(1000);          // t = 2000
        now = 3000;               // 3000 - 0 = 3000，不越过窗口
        Assert.Equal(666L, meter.BytesPerSecond());

        now = 3001;               // 移除 t = 0 的样本 → 1000 * 1000 / 1001
        Assert.Equal(999L, meter.BytesPerSecond());
    }

    [Fact]
    public void SpeedMeter_IgnoresNonPositiveSamples()
    {
        long now = 0;
        var meter = new SpeedMeter(TimeSpan.FromSeconds(1), () => now);

        meter.Add(0);
        meter.Add(-5);
        now = 500;
        Assert.Equal(0L, meter.BytesPerSecond());

        meter.Add(2000);          // t = 500
        now = 1500;
        Assert.Equal(2000L, meter.BytesPerSecond()); // span = 1000

        now = 1501;               // 1501 - 500 = 1001 > 1000 → 移除
        Assert.Equal(0L, meter.BytesPerSecond());
    }

    [Fact]
    public void Gate_InitiallyNotCancelled()
    {
        using var gate = new DownloadCancellationGate();

        Assert.False(gate.Token.IsCancellationRequested);
        Assert.False(gate.IsCancellationRequested);
        Assert.False(gate.CommitStarted);
    }

    [Fact]
    public void Gate_CancelBeforeCommit_RequestsCancellation()
    {
        using var gate = new DownloadCancellationGate();

        Assert.True(gate.TryCancel());

        Assert.True(gate.Token.IsCancellationRequested);
        Assert.True(gate.IsCancellationRequested);
        Assert.False(gate.CommitStarted);
        Assert.False(gate.TryCancel());        // 幂等
        Assert.False(gate.TryBeginCommit());   // 已取消，不能开始提交
        Assert.False(gate.CommitStarted);
    }

    [Fact]
    public void Gate_BeginCommit_BlocksCancelAndReportsNotCancelled()
    {
        using var gate = new DownloadCancellationGate();

        Assert.True(gate.TryBeginCommit());

        Assert.True(gate.CommitStarted);
        Assert.False(gate.TryCancel());
        Assert.False(gate.Token.IsCancellationRequested);
        Assert.False(gate.IsCancellationRequested);
    }

    [Fact]
    public void Gate_TryBeginCommit_IsIdempotentAfterCommitStarted()
    {
        using var gate = new DownloadCancellationGate();

        Assert.True(gate.TryBeginCommit());
        Assert.True(gate.TryBeginCommit());
        Assert.True(gate.CommitStarted);
    }

    [Fact]
    public void Gate_Cancel_TriggersCancellationTokenCallbacks()
    {
        using var gate = new DownloadCancellationGate();
        using var registration = gate.Token.Register(() => { });
        Assert.False(gate.Token.IsCancellationRequested);

        Assert.True(gate.TryCancel());
        Assert.True(gate.Token.IsCancellationRequested);
    }
}
