// DownloadClient 传输层测试：候选顺序/粘性、重试轮次、超时、大小与 SHA1 校验、取消传播。全用 fake handler。
using System.Diagnostics;
using System.Net;
using System.Text;
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadClientTests
{
    private const string OfficialHost = "piston-data.mojang.com";
    private const string MirrorHost = "bmclapi2.bangbang93.com";
    private const string FileUrl = "https://piston-data.mojang.com/v1/objects/abc/client.jar";

    private static DownloadTimeoutOptions Fast(int attempts = 1, int rounds = 1, int headerMs = 2000, int bodyIdleMs = 2000)
        => DownloadTestUtil.TestTimeouts(headerMs: headerMs, bodyIdleMs: bodyIdleMs, attemptsPerCandidate: attempts, rounds: rounds);

    [Fact]
    public async Task MirrorMode_BmclFailsThenOfficialSucceeds_AndStickyBecomesOfficial()
    {
        var body = DownloadTestUtil.Utf8("official-body");
        var sha = DownloadTestUtil.Sha1(body);
        var handler = new FakeHttpHandler((request, _) =>
            request.RequestUri!.Host == MirrorHost
                ? Task.FromResult(DownloadTestUtil.Status(HttpStatusCode.InternalServerError))
                : Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(attempts: 2, rounds: 1));

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, sha, body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(3, handler.CallCount);
        Assert.Equal(MirrorHost, handler.Requests[0].Host);
        Assert.Equal(MirrorHost, handler.Requests[1].Host);
        Assert.Equal(OfficialHost, handler.Requests[2].Host);
        Assert.Equal(DownloadOrigin.Official, client.StickyOrigin);
    }

    [Fact]
    public async Task Sticky_SuccessfulSourceIsPreferredNext_ButOriginalCanStillBeRetriedIfItFails()
    {
        var body = DownloadTestUtil.Utf8("sticky-body");
        var sha = DownloadTestUtil.Sha1(body);
        var mirrorDown = true;
        var officialDown = false;
        var handler = new FakeHttpHandler((request, _) =>
        {
            var host = request.RequestUri!.Host;
            if (host == MirrorHost) return Task.FromResult(mirrorDown ? DownloadTestUtil.Status(HttpStatusCode.BadGateway) : DownloadTestUtil.Ok(body));
            if (host == OfficialHost) return Task.FromResult(officialDown ? DownloadTestUtil.Status(HttpStatusCode.BadGateway) : DownloadTestUtil.Ok(body));
            return Task.FromResult(DownloadTestUtil.Status(HttpStatusCode.NotFound));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        // 第一轮：BMCL 失败，官方成功 → 粘性官方
        var first = await client.GetBytesAsync(new Uri(FileUrl), 1024, sha, body.Length, CancellationToken.None);
        Assert.Equal(body, first);
        Assert.Equal(DownloadOrigin.Official, client.StickyOrigin);
        Assert.Equal(new[] { MirrorHost, OfficialHost }, handler.Requests.Select(r => r.Host).ToArray());

        // 下一个文件：直接先试官方（粘性）
        handler.ClearRequests();
        mirrorDown = false;
        var second = await client.GetBytesAsync(new Uri(FileUrl), 1024, sha, body.Length, CancellationToken.None);
        Assert.Equal(body, second);
        Assert.Single(handler.Requests);
        Assert.Equal(OfficialHost, handler.Requests[0].Host);

        // 粘性官方失败时仍可回退 BMCL
        handler.ClearRequests();
        officialDown = true;
        var third = await client.GetBytesAsync(new Uri(FileUrl), 1024, sha, body.Length, CancellationToken.None);
        Assert.Equal(body, third);
        Assert.Equal(new[] { OfficialHost, MirrorHost }, handler.Requests.Select(r => r.Host).ToArray());
        Assert.Equal(DownloadOrigin.Mirror, client.StickyOrigin);
    }

    [Fact]
    public async Task OfficialOnly_DoesNotFallBackToMirror_AndHonoursAttemptsTimesRounds()
    {
        var handler = new FakeHttpHandler(_ => DownloadTestUtil.Status(HttpStatusCode.BadGateway));
        using var client = new DownloadClient(handler, DownloadSourceKind.Official, Fast(attempts: 2, rounds: 2));

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, null, null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Network, ex.Code);
        Assert.Equal(4, handler.CallCount);
        Assert.All(handler.Requests, u => Assert.Equal(OfficialHost, u.Host));
        Assert.Null(client.StickyOrigin);
    }

    [Fact]
    public async Task OfficialFirst_TriesOfficialThenBmcl()
    {
        var body = DownloadTestUtil.Utf8("mirror-body");
        var handler = new FakeHttpHandler((request, _) =>
            request.RequestUri!.Host == OfficialHost
                ? Task.FromResult(DownloadTestUtil.Status(HttpStatusCode.ServiceUnavailable))
                : Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.OfficialFirst, Fast());

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(2, handler.CallCount);
        Assert.Equal(OfficialHost, handler.Requests[0].Host);
        Assert.Equal(MirrorHost, handler.Requests[1].Host);
        Assert.Equal(DownloadOrigin.Mirror, client.StickyOrigin);
    }

    [Fact]
    public async Task MirrorMode_BmclSuccess_IsStickyAndAvoidsOfficial()
    {
        var body = DownloadTestUtil.Utf8("bmcl-ok");
        var handler = new FakeHttpHandler((request, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);
        await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(DownloadOrigin.Mirror, client.StickyOrigin);
        Assert.All(handler.Requests, u => Assert.Equal(MirrorHost, u.Host));
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task Retry_WithinSameCandidate_BeforeFallback()
    {
        var body = DownloadTestUtil.Utf8("retry-ok");
        var calls = 0;
        var handler = new FakeHttpHandler((request, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1 ? DownloadTestUtil.Status(HttpStatusCode.InternalServerError) : DownloadTestUtil.Ok(body));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(attempts: 2, rounds: 1));

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(2, handler.CallCount);
        Assert.All(handler.Requests, u => Assert.Equal(MirrorHost, u.Host));
        Assert.Equal(DownloadOrigin.Mirror, client.StickyOrigin);
    }

    [Fact]
    public async Task SecondRound_CanRetryAfterFirstRoundExhausted()
    {
        var body = DownloadTestUtil.Utf8("second-round-ok");
        var calls = 0;
        var handler = new FakeHttpHandler((request, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1 ? DownloadTestUtil.Status(HttpStatusCode.InternalServerError) : DownloadTestUtil.Ok(body));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Official, Fast(attempts: 1, rounds: 2));

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(2, handler.CallCount);
        Assert.All(handler.Requests, u => Assert.Equal(OfficialHost, u.Host));
    }

    [Fact]
    public async Task HashMismatch_IsIntegrityFailure_AndFallsBackToOtherCandidate()
    {
        var good = DownloadTestUtil.Utf8("good-bytes");
        var bad = DownloadTestUtil.Utf8("evil-bytes");
        var handler = new FakeHttpHandler((request, _) =>
            request.RequestUri!.Host == MirrorHost
                ? Task.FromResult(DownloadTestUtil.Ok(bad))
                : Task.FromResult(DownloadTestUtil.Ok(good)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(good), good.Length, CancellationToken.None);

        Assert.Equal(good, bytes);
        Assert.Equal(new[] { MirrorHost, OfficialHost }, handler.Requests.Select(r => r.Host).ToArray());
    }

    [Fact]
    public async Task HashMismatch_WhenAllCandidatesFail_ReportsIntegrity()
    {
        var good = DownloadTestUtil.Utf8("good-bytes");
        var bad = DownloadTestUtil.Utf8("evil-bytes");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(bad)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(good), good.Length, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Integrity, ex.Code);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task SizeMismatch_ReportsIntegrity_AfterTryingCandidates()
    {
        var body = DownloadTestUtil.Utf8("short");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length + 1, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Integrity, ex.Code);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task OversizeResponse_IsRejectedByLimit()
    {
        var body = DownloadTestUtil.Utf8("0123456789");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.GetBytesAsync(new Uri(FileUrl), 4, null, null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Integrity, ex.Code);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task LargeValidGetBytes_ReturnsExactBytes()
    {
        var body = new byte[200_000];
        new Random(42).NextBytes(body);
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Official, Fast());

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1_000_000, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body.Length, bytes.Length);
        Assert.Equal(body, bytes);
    }

    [Fact]
    public async Task HeaderTimeout_IsNetworkFailure_AndFallsBack()
    {
        var body = DownloadTestUtil.Utf8("after-timeout");
        var handler = new FakeHttpHandler(async (request, ct) =>
        {
            if (request.RequestUri!.Host == MirrorHost)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            return DownloadTestUtil.Ok(body);
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(headerMs: 80, bodyIdleMs: 2000));
        var sw = Stopwatch.StartNew();

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(new[] { MirrorHost, OfficialHost }, handler.Requests.Select(r => r.Host).ToArray());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "header timeout should be prompt: " + sw.Elapsed);
    }

    [Fact]
    public async Task HeaderTimeout_WhenOnlyOfficial_ReportsNetwork()
    {
        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return DownloadTestUtil.Status(HttpStatusCode.InternalServerError);
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Official, Fast(headerMs: 80, bodyIdleMs: 2000));

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, null, null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Network, ex.Code);
        Assert.Single(handler.Requests);
    }

    private static HttpResponseMessage StallingResponse(byte[] body)
        => new(HttpStatusCode.OK) { Content = new StreamContent(new StallAfterDataStream(body)) };

    [Fact]
    public async Task BodyIdleTimeout_IsNetworkFailure_AndFallsBack()
    {
        var body = DownloadTestUtil.Utf8("body-then-stall");
        var handler = new FakeHttpHandler((request, _) =>
        {
            if (request.RequestUri!.Host == MirrorHost) return Task.FromResult(StallingResponse(body));
            return Task.FromResult(DownloadTestUtil.Ok(body));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(headerMs: 2000, bodyIdleMs: 100));
        var sw = Stopwatch.StartNew();

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(new[] { MirrorHost, OfficialHost }, handler.Requests.Select(r => r.Host).ToArray());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "body idle timeout should be prompt: " + sw.Elapsed);
    }

    [Fact]
    public async Task BodyIdleTimeout_WhenOnlyOfficial_ReportsNetwork()
    {
        var body = DownloadTestUtil.Utf8("body-then-stall");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(StallingResponse(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Official, Fast(headerMs: 2000, bodyIdleMs: 100));

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, null, null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Network, ex.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task PreCancelledToken_ThrowsWithoutAnyRequest()
    {
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(new byte[] { 1 })));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, null, null, cts.Token));

        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task CancellationDuringBody_PropagatesImmediately_WithoutSwitchingSource()
    {
        var body = DownloadTestUtil.Utf8("some-body-data");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(StallingResponse(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(headerMs: 2000, bodyIdleMs: 5000));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, null, null, cts.Token));

        Assert.Single(handler.Requests);
        Assert.Equal(MirrorHost, handler.Requests[0].Host);
        Assert.Null(client.StickyOrigin);
    }

    [Fact]
    public async Task CancellationAfterFailedAttempt_StopsBeforeRetry()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHttpHandler((_, _) =>
        {
            cts.Cancel();
            return Task.FromResult(DownloadTestUtil.Status(HttpStatusCode.InternalServerError));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(attempts: 2, rounds: 2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetBytesAsync(new Uri(FileUrl), 1024, null, null, cts.Token));

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task DownloadToFile_Success_WritesValidatedBytesAndReportsReceived()
    {
        using var tmp = new TempGameRoot();
        var path = Path.Combine(tmp.Root, "out.bin");
        var body = DownloadTestUtil.Utf8("file-download-payload");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());
        long received = 0;

        await client.DownloadToFileAsync(new Uri(FileUrl), path, body.Length, DownloadTestUtil.Sha1(body), n => Interlocked.Add(ref received, n), CancellationToken.None);

        Assert.Equal(body, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(body.Length, received);
        Assert.Equal(DownloadOrigin.Mirror, client.StickyOrigin);
    }

    [Fact]
    public async Task DownloadToFile_HashMismatchOnFirstCandidate_FallsBackAndWritesGoodBytes()
    {
        using var tmp = new TempGameRoot();
        var path = Path.Combine(tmp.Root, "out.bin");
        var good = DownloadTestUtil.Utf8("good-file-bytes");
        var bad = DownloadTestUtil.Utf8("bad!-file-bytes");
        Assert.Equal(good.Length, bad.Length);
        var handler = new FakeHttpHandler((request, _) =>
            request.RequestUri!.Host == MirrorHost
                ? Task.FromResult(DownloadTestUtil.Ok(bad))
                : Task.FromResult(DownloadTestUtil.Ok(good)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());
        long received = 0;

        await client.DownloadToFileAsync(new Uri(FileUrl), path, good.Length, DownloadTestUtil.Sha1(good), n => Interlocked.Add(ref received, n), CancellationToken.None);

        Assert.Equal(good, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.CallCount);
        Assert.Equal(DownloadOrigin.Official, client.StickyOrigin);
        Assert.True(received >= good.Length);
    }

    [Fact]
    public async Task DownloadToFile_AllHashMismatch_ReportsIntegrity()
    {
        using var tmp = new TempGameRoot();
        var path = Path.Combine(tmp.Root, "out.bin");
        var good = DownloadTestUtil.Utf8("good-file-bytes");
        var bad = DownloadTestUtil.Utf8("bad!-file-bytes");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(bad)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.DownloadToFileAsync(new Uri(FileUrl), path, good.Length, DownloadTestUtil.Sha1(good), null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Integrity, ex.Code);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task DownloadToFile_BodyLargerThanExpected_ReportsIntegrity()
    {
        using var tmp = new TempGameRoot();
        var path = Path.Combine(tmp.Root, "out.bin");
        var body = DownloadTestUtil.Utf8("1234567890");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var ex = await Assert.ThrowsAsync<DownloadException>(() => client.DownloadToFileAsync(new Uri(FileUrl), path, 4, DownloadTestUtil.Sha1(body), null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Integrity, ex.Code);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task DownloadToFile_CancelledDuringBody_ThrowsCancellation_NoFallback()
    {
        using var tmp = new TempGameRoot();
        var path = Path.Combine(tmp.Root, "out.bin");
        var body = DownloadTestUtil.Utf8("cancelled-file-download");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(StallingResponse(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(headerMs: 2000, bodyIdleMs: 5000));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadToFileAsync(new Uri(FileUrl), path, body.Length, DownloadTestUtil.Sha1(body), null, cts.Token));

        Assert.Single(handler.Requests);
        Assert.Equal(MirrorHost, handler.Requests[0].Host);
    }

    [Fact]
    public async Task RawTransientException_IsWrappedAndFallsBackToOtherCandidate()
    {
        var body = DownloadTestUtil.Utf8("transient-fallback-body");
        var handler = new FakeHttpHandler((request, _) =>
        {
            if (request.RequestUri!.Host == MirrorHost)
                return Task.FromException<HttpResponseMessage>(new IOException("connection reset by peer"));
            return Task.FromResult(DownloadTestUtil.Ok(body));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(new[] { MirrorHost, OfficialHost }, handler.Requests.Select(r => r.Host).ToArray());
        Assert.Equal(DownloadOrigin.Official, client.StickyOrigin);
    }

    [Fact]
    public async Task RawTransientException_IsRetriedWithinSameCandidate()
    {
        var body = DownloadTestUtil.Utf8("transient-retry-body");
        var calls = 0;
        var handler = new FakeHttpHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return Task.FromException<HttpResponseMessage>(new IOException("temporary read failure"));
            return Task.FromResult(DownloadTestUtil.Ok(body));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(attempts: 2, rounds: 1));

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(2, handler.CallCount);
        Assert.All(handler.Requests, u => Assert.Equal(MirrorHost, u.Host));
        Assert.Equal(DownloadOrigin.Mirror, client.StickyOrigin);
    }

    [Fact]
    public async Task DownloadToFile_LocalIoFailure_IsIoError_AndDoesNotRetryOrFallback()
    {
        using var tmp = new TempGameRoot();
        Directory.CreateDirectory(tmp.Root);
        var blocker = Path.Combine(tmp.Root, "blocker");
        await File.WriteAllTextAsync(blocker, "x", TestContext.Current.CancellationToken);
        var path = Path.Combine(blocker, "out.bin");
        var body = DownloadTestUtil.Utf8("local-io-payload");
        var handler = new FakeHttpHandler((_, _) => Task.FromResult(DownloadTestUtil.Ok(body)));
        using var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast(attempts: 2, rounds: 2));

        var ex = await Assert.ThrowsAsync<DownloadException>(() =>
            client.DownloadToFileAsync(new Uri(FileUrl), path, body.Length, DownloadTestUtil.Sha1(body), null, CancellationToken.None));

        Assert.Equal(DownloadErrorCodes.Io, ex.Code);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal(MirrorHost, handler.Requests[0].Host);
        Assert.Null(client.StickyOrigin);
    }

    [Fact]
    public void DownloadHttpHandler_Creation_DisablesRedirectsAndDecompression()
    {
        using var handler = DownloadHttpHandler.Create();

        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
    }

    [Fact]
    public async Task RedirectStatus_IsTreatedAsFailedCandidate_AndFallsBack()
    {
        var body = DownloadTestUtil.Utf8("redirect-target-body");
        var handler = new FakeHttpHandler((request, _) =>
        {
            if (request.RequestUri!.Host == OfficialHost)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example/redirected.bin");
                return Task.FromResult(redirect);
            }
            return Task.FromResult(DownloadTestUtil.Ok(body));
        });
        using var client = new DownloadClient(handler, DownloadSourceKind.OfficialFirst, Fast());

        var bytes = await client.GetBytesAsync(new Uri(FileUrl), 1024, DownloadTestUtil.Sha1(body), body.Length, CancellationToken.None);

        Assert.Equal(body, bytes);
        Assert.Equal(new[] { OfficialHost, MirrorHost }, handler.Requests.Select(r => r.Host).ToArray());
        Assert.DoesNotContain(handler.Requests, u => u.Host == "evil.example");
    }

    [Fact]
    public void Dispose_DisposesOwnedHandler()
    {
        var handler = new DisposeTrackingHandler();
        var client = new DownloadClient(handler, DownloadSourceKind.Mirror, Fast());
        Assert.Equal(0, handler.DisposeCalls);

        client.Dispose();

        Assert.Equal(1, handler.DisposeCalls);
    }

    private sealed class DisposeTrackingHandler : HttpMessageHandler
    {
        public int DisposeCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(DownloadTestUtil.Ok(Array.Empty<byte>()));

        protected override void Dispose(bool disposing)
        {
            Interlocked.Increment(ref DisposeCalls);
            base.Dispose(disposing);
        }
    }
}
