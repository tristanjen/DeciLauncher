// 下载传输层：按候选源顺序/粘性/重试/超时下载字节，并做大小与 SHA1 校验。
using System.Buffers;
using System.Security.Cryptography;

namespace DeciLauncher.Downloading;

/// <summary>单次候选尝试可恢复的失败（触发重试/换源）；取消不属此类。</summary>
internal sealed class DownloadAttemptException : Exception
{
    public string Code { get; }
    public string ZhMessage { get; }
    public string EnMessage { get; }
    /// <summary>false 表示本地 IO 等重试/换源也无济于事的失败（直接转成终态错误，不再尝试其它候选）。</summary>
    public bool Retryable { get; init; } = true;

    public DownloadAttemptException(string code, string zhMessage, string enMessage, Exception? inner = null)
        : base(zhMessage, inner)
    {
        Code = code;
        ZhMessage = zhMessage;
        EnMessage = enMessage;
    }

    public DownloadException ToDownloadException() => new(Code, ZhMessage, EnMessage, this);
}

internal sealed class DownloadClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly DownloadSourceKind _source;
    private readonly DownloadTimeoutOptions _timeouts;
    private readonly object _stickyLock = new();
    private DownloadOrigin? _sticky;

    public DownloadClient(HttpMessageHandler handler, DownloadSourceKind source, DownloadTimeoutOptions? timeouts = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        // 处理器由本客户端独占拥有并随 Dispose 释放：调用方每次通过 handlerFactory 创建新实例。
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _source = source;
        _timeouts = timeouts ?? DownloadTimeoutOptions.Default;
    }

    /// <summary>最近一次成功请求的来源；后续文件优先使用它（粘性）。</summary>
    public DownloadOrigin? StickyOrigin
    {
        get { lock (_stickyLock) return _sticky; }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>下载到内存（用于 manifest / 版本 JSON / asset index），带大小与可选 SHA1 校验。</summary>
    public async Task<byte[]> GetBytesAsync(Uri url, long maxBytes, string? expectedSha1, long? expectedSize, CancellationToken ct)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var sha1 = expectedSha1 is null ? null : DownloadHash.NormalizeSha1(expectedSha1, "响应");
        if (expectedSize is < 0) throw new ArgumentOutOfRangeException(nameof(expectedSize));

        return await WithFallbackAsync(url, (candidate, token) =>
            AttemptBytesAsync(candidate, maxBytes, sha1, expectedSize, token), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 下载一个文件到 destinationPath：流式写临时文件并同时计算 SHA1，
    /// 大小或 SHA1 不符视为该候选失败（可换源）；完整校验通过才返回。
    /// </summary>
    public async Task DownloadToFileAsync(
        Uri url, string destinationPath, long expectedSize, string expectedSha1,
        Action<long>? onBytesReceived, CancellationToken ct)
    {
        var sha1 = DownloadHash.NormalizeSha1(expectedSha1, "下载文件");
        if (expectedSize < 0) throw new ArgumentOutOfRangeException(nameof(expectedSize));

        await WithFallbackAsync(url, (candidate, token) =>
            AttemptFileAsync(candidate, destinationPath, expectedSize, sha1, onBytesReceived, token), ct).ConfigureAwait(false);
    }

    private async Task<T> WithFallbackAsync<T>(Uri url, Func<DownloadCandidate, CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        var rounds = Math.Max(1, _timeouts.MaxRounds);
        var attemptsPerCandidate = Math.Max(1, _timeouts.AttemptsPerCandidatePerRound);
        DownloadAttemptException? last = null;

        for (var round = 0; round < rounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            // 每轮重新按当前粘性来源排候选：换源成功后，后续优先该源，原源仍可尝试。
            var candidates = DownloadUrlResolver.BuildCandidates(url, _source, StickyOrigin);
            foreach (var candidate in candidates)
            {
                for (var attemptNo = 0; attemptNo < attemptsPerCandidate; attemptNo++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var result = await attempt(candidate, ct).ConfigureAwait(false);
                        lock (_stickyLock) _sticky = candidate.Origin;
                        return result;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // 用户取消立即传播，不重试、不换源。
                        throw;
                    }
                    catch (DownloadAttemptException ex) when (!ex.Retryable)
                    {
                        throw ex.ToDownloadException();
                    }
                    catch (DownloadAttemptException ex)
                    {
                        last = ex;
                        Log.Warn($"[Downloads] {candidate.Origin} 获取失败（第 {round + 1} 轮，第 {attemptNo + 1} 次）：{candidate.Url} -> {ex.ZhMessage}");
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // 传输层可能抛出未包装的 IOException / HttpRequestException 等瞬态异常：按该候选失败处理，
                        // 照常重试/换源；取消已在上面单独传播，这里不会把取消包装成可重试失败。
                        last = new DownloadAttemptException(DownloadErrorCodes.Network,
                            $"网络请求失败：{ex.Message}", $"The network request failed: {ex.Message}", ex);
                        Log.Warn($"[Downloads] {candidate.Origin} 获取失败（第 {round + 1} 轮，第 {attemptNo + 1} 次）：{candidate.Url} -> {last.ZhMessage}");
                    }
                }
            }
        }

        throw last?.ToDownloadException()
            ?? DownloadException.NetworkFailure("下载失败：没有可用的下载源。", "Download failed: no source is available.");
    }

    private async Task<byte[]> AttemptBytesAsync(DownloadCandidate candidate, long maxBytes, string? expectedSha1, long? expectedSize, CancellationToken ct)
    {
        var limit = expectedSize is not null && expectedSize.Value < maxBytes ? expectedSize.Value : maxBytes;
        using var response = await SendAsync(candidate.Url, ct).ConfigureAwait(false);
        await using var stream = await ReadResponseBodyStreamAsync(response, ct).ConfigureAwait(false);

        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var n = await ReadChunkAsync(stream, buffer, idle, ct).ConfigureAwait(false);
                if (n == 0) break;
                if (ms.Length + n > limit)
                {
                    throw new DownloadAttemptException(DownloadErrorCodes.Integrity,
                        $"响应体超过允许大小（{limit} 字节）。", $"The response body exceeds the allowed size ({limit} bytes).");
                }
                ms.Write(buffer, 0, n);
            }

            var bytes = ms.ToArray();
            if (expectedSize is not null && bytes.LongLength != expectedSize.Value)
            {
                throw new DownloadAttemptException(DownloadErrorCodes.Integrity,
                    $"下载大小 {bytes.LongLength} 与预期 {expectedSize.Value} 不一致。",
                    $"Downloaded size {bytes.LongLength} does not match expected {expectedSize.Value}.");
            }
            if (expectedSha1 is not null && !string.Equals(DownloadHash.ComputeSha1(bytes), expectedSha1, StringComparison.Ordinal))
            {
                throw new DownloadAttemptException(DownloadErrorCodes.Integrity,
                    "下载内容的 SHA1 与元数据不一致。", "Downloaded SHA1 does not match the metadata.");
            }
            return bytes;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<bool> AttemptFileAsync(
        DownloadCandidate candidate, string destinationPath, long expectedSize, string expectedSha1,
        Action<long>? onBytesReceived, CancellationToken ct)
    {
        using var response = await SendAsync(candidate.Url, ct).ConfigureAwait(false);
        await using var stream = await ReadResponseBodyStreamAsync(response, ct).ConfigureAwait(false);

        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        FileStream fs;
        try
        {
            fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw CreateLocalIoFailure(ex);
        }

        try
        {
            await using (fs)
            {
                using var sha = SHA1.Create();
                long total = 0;
                while (true)
                {
                    var n = await ReadChunkAsync(stream, buffer, idle, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                    if (total > expectedSize)
                    {
                        throw new DownloadAttemptException(DownloadErrorCodes.Integrity,
                            $"下载内容超过预期大小 {expectedSize} 字节。", $"Downloaded content exceeds the expected size of {expectedSize} bytes.");
                    }
                    try
                    {
                        fs.Write(buffer, 0, n);
                        sha.TransformBlock(buffer, 0, n, null, 0);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw CreateLocalIoFailure(ex);
                    }
                    onBytesReceived?.Invoke(n);
                }
                try
                {
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw CreateLocalIoFailure(ex);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

                if (total != expectedSize)
                {
                    throw new DownloadAttemptException(DownloadErrorCodes.Integrity,
                        $"下载大小 {total} 与预期 {expectedSize} 不一致。",
                        $"Downloaded size {total} does not match expected {expectedSize}.");
                }
                var actual = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                if (!string.Equals(actual, expectedSha1, StringComparison.Ordinal))
                {
                    throw new DownloadAttemptException(DownloadErrorCodes.Integrity,
                        "下载内容的 SHA1 与元数据不一致。", "Downloaded SHA1 does not match the metadata.");
                }
                return true;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static DownloadAttemptException CreateLocalIoFailure(Exception ex) =>
        new(DownloadErrorCodes.Io,
            $"写入下载暂存文件失败：{ex.Message}", $"Failed to write the download staging file: {ex.Message}", ex)
        {
            Retryable = false,
        };

    private static async Task<Stream> ReadResponseBodyStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            throw new DownloadAttemptException(DownloadErrorCodes.Network,
                $"读取响应体失败：{ex.Message}", $"Failed to read the response body: {ex.Message}", ex);
        }
    }

    private async Task<int> ReadChunkAsync(Stream stream, byte[] buffer, CancellationTokenSource idle, CancellationToken ct)
    {
        idle.CancelAfter(_timeouts.BodyIdle);
        try
        {
            return await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), idle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DownloadAttemptException(DownloadErrorCodes.Network,
                "读取响应体超时（长时间没有新数据）。", "Timed out reading the response body (no progress).");
        }
        catch (IOException ex)
        {
            throw new DownloadAttemptException(DownloadErrorCodes.Network,
                $"读取响应体失败：{ex.Message}", $"Failed to read the response body: {ex.Message}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadAttemptException(DownloadErrorCodes.Network,
                $"读取响应体失败：{ex.Message}", $"Failed to read the response body: {ex.Message}", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(_timeouts.Header);
        try
        {
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new DownloadAttemptException(DownloadErrorCodes.Network,
                    $"服务器返回 HTTP {status}。", $"The server returned HTTP {status}.");
            }
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DownloadAttemptException(DownloadErrorCodes.Network,
                "等待服务器响应超时。", "Timed out waiting for the server response.");
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadAttemptException(DownloadErrorCodes.Network,
                $"网络请求失败：{ex.Message}", $"The network request failed: {ex.Message}", ex);
        }
    }
}
