// 下载测试共用工具：fake HTTP handler（绝不访问真实网络）、可阻塞流、完整版本 fixture、消息日志。
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

internal static class DownloadTestUtil
{
    public static string Sha1(byte[] data)
    {
#pragma warning disable CA5350 // 测试用 SHA1（与 Minecraft 协议一致）
        return Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
#pragma warning restore CA5350
    }

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    public static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    /// <summary>快速超时：测试内不访问真实网络，等待上限都放短。</summary>
    public static DownloadTimeoutOptions TestTimeouts(
        int headerMs = 5000,
        int bodyIdleMs = 5000,
        int attemptsPerCandidate = 2,
        int rounds = 2,
        int progressMs = 20,
        int shutdownMs = 5000) => new()
        {
            Header = TimeSpan.FromMilliseconds(headerMs),
            BodyIdle = TimeSpan.FromMilliseconds(bodyIdleMs),
            MaxRounds = rounds,
            AttemptsPerCandidatePerRound = attemptsPerCandidate,
            ProgressInterval = TimeSpan.FromMilliseconds(progressMs),
            ShutdownWait = TimeSpan.FromMilliseconds(shutdownMs),
            MaxConcurrency = 8,
        };

    public static async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("等待超时: " + description);
            await Task.Delay(10).ConfigureAwait(false);
        }
    }
}

/// <summary>记录每次请求的 HttpMessageHandler；行为完全由测试回调决定。</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
    private readonly object _gate = new();
    private readonly List<Uri> _requests = new();

    public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : this((request, _) => Task.FromResult(responder(request)))
    {
    }

    public IReadOnlyList<Uri> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public int CallCount
    {
        get { lock (_gate) return _requests.Count; }
    }

    public int CountHost(string host) => Requests.Count(u => string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase));

    public void ClearRequests()
    {
        lock (_gate) _requests.Clear();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate) _requests.Add(request.RequestUri!);
        return await _responder(request, cancellationToken).ConfigureAwait(false);
    }

    // 测试里同一个 fake handler 会被多个 DownloadClient / 多个 job 复用（每次客户端 Dispose 都会按其所有权
    // 释放 handler）；因此这里让释放保持无操作，只记录请求。
    protected override void Dispose(bool disposing)
    {
    }
}

/// <summary>先吐出给定字节，然后无限等待（用于 body idle 超时测试）。</summary>
internal sealed class StallAfterDataStream : Stream
{
    private readonly byte[] _data;
    private int _position;

    public StallAfterDataStream(byte[] data) => _data = data;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < _data.Length)
        {
            var n = Math.Min(buffer.Length, _data.Length - _position);
            _data.AsSpan(_position, n).CopyTo(buffer.Span);
            _position += n;
            return n;
        }
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>收集协调器发出的事件（线程安全）。</summary>
internal sealed class DownloadMessageLog
{
    private readonly object _gate = new();
    private readonly List<string> _messages = new();

    public void Send(string json)
    {
        lock (_gate) _messages.Add(json);
    }

    public string[] Snapshot()
    {
        lock (_gate) return _messages.ToArray();
    }

    public int Count
    {
        get { lock (_gate) return _messages.Count; }
    }

    public List<JsonDocument> Docs() => Snapshot().Select(json => JsonDocument.Parse(json)).ToList();

    public List<JsonDocument> OfType(string type) =>
        Docs().Where(d => d.RootElement.GetProperty("type").GetString() == type).ToList();

    public bool HasType(string type) =>
        Snapshot().Any(m => JsonDocument.Parse(m).RootElement.GetProperty("type").GetString() == type);

    public JsonDocument? LastOfType(string type) => OfType(type).LastOrDefault();
}

/// <summary>一次性完整版本 fixture：manifest → version JSON → asset index → 全部文件，全部注册到 fake handler。</summary>
internal sealed class DownloadTestFixture
{
    public const string VersionId = "1.20.4";
    public const string SnapshotId = "24w03a";
    public const string AssetIndexId = "5";
    public const string LogFileName = "client-1.12.xml";

    public static readonly DownloadEnvironment WindowsX64 = new("windows", "10.0.19045", "x64");
    public static readonly DownloadEnvironment WindowsX86 = new("windows", "10.0.19045", "x86");

    public byte[] ClientJar { get; } = DownloadTestUtil.Utf8("client-jar-contents-v1");
    public byte[] LibJar { get; } = DownloadTestUtil.Utf8("library-jar-contents");
    public byte[] WindowsOnlyLibJar { get; } = DownloadTestUtil.Utf8("windows-only-library-contents");
    public byte[] OsxOnlyLibJar { get; } = DownloadTestUtil.Utf8("osx-only-library-contents");
    public byte[] LwjglJar { get; } = DownloadTestUtil.Utf8("lwjgl-jar-contents");
    public byte[] Native64Jar { get; } = DownloadTestUtil.Utf8("lwjgl-natives-windows-64-contents");
    public byte[] Native32Jar { get; } = DownloadTestUtil.Utf8("lwjgl-natives-windows-32-contents");
    public byte[] LogConfig { get; } = DownloadTestUtil.Utf8("<log4j-configuration/>");
    public byte[] Asset1 { get; } = DownloadTestUtil.Utf8("asset-one-content");
    public byte[] Asset2 { get; } = DownloadTestUtil.Utf8("asset-two-content-different-length");

    // 官方 artifact.path 是相对 libraries/ 的路径（不含 libraries/ 前缀）；下载计划的目标路径才是 libraries/<path>。
    public string LibPath => "org/example/lib/1.0/lib-1.0.jar";
    public string WindowsOnlyLibPath => "org/example/windows-only/1.0/windows-only-1.0.jar";
    public string OsxOnlyLibPath => "org/example/osx-only/1.0/osx-only-1.0.jar";
    public string LwjglPath => "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar";
    public string Native64Path => "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-windows-64.jar";
    public string Native32Path => "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-windows-32.jar";

    public string VersionJsonRelativePath => "versions/" + VersionId + "/" + VersionId + ".json";
    public string ClientJarRelativePath => "versions/" + VersionId + "/" + VersionId + ".jar";

    public string Asset1Sha1 { get; }
    public string Asset2Sha1 { get; }
    public string AssetIndexSha1 { get; }

    public string LibUrl { get; }
    public string WindowsOnlyLibUrl { get; }
    public string OsxOnlyLibUrl { get; }
    public string LwjglUrl { get; }
    public string Native64Url { get; }
    public string Native32Url { get; }
    public string ClientUrl { get; }
    public string LogUrl { get; }
    public string AssetIndexUrl { get; }
    public string VersionJsonUrl { get; }

    public byte[] AssetIndexBytes { get; }
    public byte[] VersionJsonBytes { get; }
    public byte[] ManifestBytes { get; }

    public Dictionary<string, byte[]> Routes { get; } = new(StringComparer.Ordinal);

    public DownloadTestFixture()
    {
        Asset1Sha1 = DownloadTestUtil.Sha1(Asset1);
        Asset2Sha1 = DownloadTestUtil.Sha1(Asset2);

        var objects = new Dictionary<string, object>
        {
            ["minecraft/lang/en_us.json"] = new { hash = Asset1Sha1, size = Asset1.Length },
            ["minecraft/sounds/click.ogg"] = new { hash = Asset2Sha1, size = Asset2.Length },
            ["minecraft/duplicate_alias.txt"] = new { hash = Asset1Sha1, size = Asset1.Length },
        };
        AssetIndexBytes = JsonSerializer.SerializeToUtf8Bytes(new { objects });
        AssetIndexSha1 = DownloadTestUtil.Sha1(AssetIndexBytes);
        AssetIndexUrl = "https://piston-meta.mojang.com/v1/packages/" + AssetIndexSha1 + "/" + AssetIndexId + ".json";

        LibUrl = "https://libraries.minecraft.net/" + LibPath;
        WindowsOnlyLibUrl = "https://libraries.minecraft.net/" + WindowsOnlyLibPath;
        OsxOnlyLibUrl = "https://libraries.minecraft.net/" + OsxOnlyLibPath;
        LwjglUrl = "https://libraries.minecraft.net/" + LwjglPath;
        Native64Url = "https://libraries.minecraft.net/" + Native64Path;
        Native32Url = "https://libraries.minecraft.net/" + Native32Path;

        ClientUrl = "https://piston-data.mojang.com/v1/objects/" + DownloadTestUtil.Sha1(ClientJar) + "/client.jar";
        LogUrl = "https://piston-data.mojang.com/v1/objects/" + DownloadTestUtil.Sha1(LogConfig) + "/" + LogFileName;

        var libraries = new object[]
        {
            new
            {
                name = "org.example:lib:1.0",
                downloads = new
                {
                    artifact = new
                    {
                        path = LibPath,
                        sha1 = DownloadTestUtil.Sha1(LibJar),
                        size = LibJar.Length,
                        url = LibUrl,
                    },
                },
            },
            new
            {
                name = "org.example:windows-only:1.0",
                rules = new object[] { new { action = "allow", os = new { name = "windows" } } },
                downloads = new
                {
                    artifact = new
                    {
                        path = WindowsOnlyLibPath,
                        sha1 = DownloadTestUtil.Sha1(WindowsOnlyLibJar),
                        size = WindowsOnlyLibJar.Length,
                        url = WindowsOnlyLibUrl,
                    },
                },
            },
            new
            {
                name = "org.example:osx-only:1.0",
                rules = new object[] { new { action = "allow", os = new { name = "osx" } } },
                downloads = new
                {
                    artifact = new
                    {
                        path = OsxOnlyLibPath,
                        sha1 = DownloadTestUtil.Sha1(OsxOnlyLibJar),
                        size = OsxOnlyLibJar.Length,
                        url = OsxOnlyLibUrl,
                    },
                },
            },
            new
            {
                name = "org.lwjgl:lwjgl:3.3.3",
                downloads = new
                {
                    artifact = new
                    {
                        path = LwjglPath,
                        sha1 = DownloadTestUtil.Sha1(LwjglJar),
                        size = LwjglJar.Length,
                        url = LwjglUrl,
                    },
                    classifiers = new Dictionary<string, object>
                    {
                        ["natives-windows-64"] = new
                        {
                            path = Native64Path,
                            sha1 = DownloadTestUtil.Sha1(Native64Jar),
                            size = Native64Jar.Length,
                            url = Native64Url,
                        },
                        ["natives-windows-32"] = new
                        {
                            path = Native32Path,
                            sha1 = DownloadTestUtil.Sha1(Native32Jar),
                            size = Native32Jar.Length,
                            url = Native32Url,
                        },
                    },
                },
                natives = new Dictionary<string, string>
                {
                    ["windows"] = "natives-windows-$" + "{arch}",
                    ["linux"] = "natives-linux",
                },
            },
        };

        var versionObject = new
        {
            id = VersionId,
            type = "release",
            releaseTime = "2023-12-07T12:00:00+00:00",
            mainClass = "net.minecraft.client.main.Main",
            arguments = new { game = Array.Empty<string>(), jvm = Array.Empty<string>() },
            assetIndex = new { id = AssetIndexId, sha1 = AssetIndexSha1, size = AssetIndexBytes.Length, url = AssetIndexUrl },
            downloads = new { client = new { sha1 = DownloadTestUtil.Sha1(ClientJar), size = ClientJar.Length, url = ClientUrl } },
            libraries,
            logging = new
            {
                client = new
                {
                    file = new
                    {
                        id = LogFileName,
                        sha1 = DownloadTestUtil.Sha1(LogConfig),
                        size = LogConfig.Length,
                        url = LogUrl,
                    },
                },
            },
        };
        VersionJsonBytes = JsonSerializer.SerializeToUtf8Bytes(versionObject);
        var versionSha1 = DownloadTestUtil.Sha1(VersionJsonBytes);
        VersionJsonUrl = "https://piston-meta.mojang.com/v1/packages/" + versionSha1 + "/" + VersionId + ".json";

        ManifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            latest = new { release = VersionId, snapshot = SnapshotId },
            versions = new object[]
            {
                new
                {
                    id = VersionId,
                    type = "release",
                    url = VersionJsonUrl,
                    sha1 = versionSha1,
                    size = VersionJsonBytes.Length,
                    releaseTime = "2023-12-07T12:00:00+00:00",
                },
                new
                {
                    id = SnapshotId,
                    type = "snapshot",
                    url = "https://piston-meta.mojang.com/v1/packages/" + new string('f', 40) + "/" + SnapshotId + ".json",
                    sha1 = new string('f', 40),
                    size = 10,
                    releaseTime = "2024-01-17T12:00:00+00:00",
                },
            },
        });

        Register(DownloadUrlResolver.ManifestUrl, ManifestBytes);
        Register(VersionJsonUrl, VersionJsonBytes);
        Register(AssetIndexUrl, AssetIndexBytes);
        Register(ClientUrl, ClientJar);
        Register(LibUrl, LibJar);
        Register(WindowsOnlyLibUrl, WindowsOnlyLibJar);
        Register(OsxOnlyLibUrl, OsxOnlyLibJar);
        Register(LwjglUrl, LwjglJar);
        Register(Native64Url, Native64Jar);
        Register(Native32Url, Native32Jar);
        Register(LogUrl, LogConfig);
        Register(DownloadUrlResolver.AssetObjectUrl(Asset1Sha1).AbsoluteUri, Asset1);
        Register(DownloadUrlResolver.AssetObjectUrl(Asset2Sha1).AbsoluteUri, Asset2);
    }

    public string Asset1RelativePath => "assets/objects/" + Asset1Sha1[..2] + "/" + Asset1Sha1;
    public string Asset2RelativePath => "assets/objects/" + Asset2Sha1[..2] + "/" + Asset2Sha1;
    public string AssetIndexRelativePath => "assets/indexes/" + AssetIndexId + ".json";
    public string LogConfigRelativePath => "assets/log_configs/" + LogFileName;

    public Dictionary<string, byte[]> SharedFiles => new(StringComparer.Ordinal)
    {
        [AssetIndexRelativePath] = AssetIndexBytes,
        [Asset1RelativePath] = Asset1,
        [Asset2RelativePath] = Asset2,
        [LogConfigRelativePath] = LogConfig,
        ["libraries/" + LibPath] = LibJar,
        ["libraries/" + WindowsOnlyLibPath] = WindowsOnlyLibJar,
        ["libraries/" + LwjglPath] = LwjglJar,
        ["libraries/" + Native64Path] = Native64Jar,
    };

    public Dictionary<string, byte[]> ExpectedFiles
    {
        get
        {
            var files = SharedFiles;
            files[VersionJsonRelativePath] = VersionJsonBytes;
            files[ClientJarRelativePath] = ClientJar;
            return files;
        }
    }

    public long ExpectedTotalBytes => ExpectedFiles.Values.Sum(b => (long)b.Length);

    public int ExpectedFileCount => ExpectedFiles.Count;

    public string Asset1Url => DownloadUrlResolver.AssetObjectUrl(Asset1Sha1).AbsoluteUri;
    public string Asset2Url => DownloadUrlResolver.AssetObjectUrl(Asset2Sha1).AbsoluteUri;

    public bool IsUrlFor(Uri requested, string officialUrl)
    {
        var official = new Uri(officialUrl);
        return requested.AbsoluteUri == official.AbsoluteUri
            || requested.AbsoluteUri == DownloadUrlResolver.ToMirror(official).AbsoluteUri;
    }

    public bool IsAsset1Request(Uri requested) => IsUrlFor(requested, Asset1Url);

    private void Register(string officialUrl, byte[] bytes)
    {
        var uri = new Uri(officialUrl);
        Routes[uri.AbsoluteUri] = bytes;
        Routes[DownloadUrlResolver.ToMirror(uri).AbsoluteUri] = bytes;
    }

    public HttpResponseMessage Route(HttpRequestMessage request)
    {
        if (Routes.TryGetValue(request.RequestUri!.AbsoluteUri, out var bytes))
            return DownloadTestUtil.Ok(bytes);
        return DownloadTestUtil.Status(HttpStatusCode.NotFound);
    }

    public FakeHttpHandler CreateHandler() => new((request, _) => Task.FromResult(Route(request)));

    public FakeHttpHandler CreateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) => new(responder);
}

internal sealed class TempGameRoot : IDisposable
{
    public string Root { get; }
    public string GameDir { get; }

    public TempGameRoot()
    {
        Root = Path.Combine(Path.GetTempPath(), "decilauncher-tests", "downloads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        GameDir = Path.Combine(Root, "game");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // 测试清理尽力而为
        }
    }
}
