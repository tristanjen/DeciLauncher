// 下载功能的核心类型：下载源、来源（官方/镜像）、错误码、超时参数、环境描述。
using System.Runtime.InteropServices;

namespace DeciLauncher.Downloading;

/// <summary>前端传入的下载源模式。</summary>
internal enum DownloadSourceKind
{
    Mirror,
    OfficialFirst,
    Official,
}

internal static class DownloadSourceKinds
{
    public const string Mirror = "mirror";
    public const string OfficialFirst = "official-first";
    public const string Official = "official";

    public static bool TryParse(string? text, out DownloadSourceKind source)
    {
        switch (text)
        {
            case Mirror: source = DownloadSourceKind.Mirror; return true;
            case OfficialFirst: source = DownloadSourceKind.OfficialFirst; return true;
            case Official: source = DownloadSourceKind.Official; return true;
            default: source = default; return false;
        }
    }

    public static string ToWire(DownloadSourceKind source) => source switch
    {
        DownloadSourceKind.Mirror => Mirror,
        DownloadSourceKind.OfficialFirst => OfficialFirst,
        _ => Official,
    };
}

/// <summary>实际发出请求的来源：官方主机或 BMCLAPI 镜像。</summary>
internal enum DownloadOrigin
{
    Official,
    Mirror,
}

internal static class DownloadPhases
{
    public const string Metadata = "metadata";
    public const string Download = "download";
    public const string Commit = "commit";
}

internal static class DownloadErrorCodes
{
    public const string Busy = "busy";
    public const string AlreadyInstalled = "already-installed";
    public const string InvalidVersion = "invalid-version";
    public const string InvalidPath = "invalid-path";
    public const string UnsupportedMetadata = "unsupported-metadata";
    public const string Network = "network";
    public const string Integrity = "integrity";
    public const string Io = "io";
    public const string InvalidRequest = "invalid-request";
}

/// <summary>
/// 下载链路中可预期的失败：带稳定错误码与中英双语用户文案。
/// 用户可见消息统一经 <see cref="LocalizedMessage"/> 按当前界面语言选择。
/// </summary>
internal sealed class DownloadException : Exception
{
    public string Code { get; }
    public string ZhMessage { get; }
    public string EnMessage { get; }

    public DownloadException(string code, string zhMessage, string enMessage, Exception? inner = null)
        : base(zhMessage, inner)
    {
        Code = code;
        ZhMessage = zhMessage;
        EnMessage = enMessage;
    }

    public string LocalizedMessage => Program.CurrentLanguage == "zh-CN" ? ZhMessage : EnMessage;

    public static DownloadException UnsupportedMetadata(string zh, string en, Exception? inner = null) =>
        new(DownloadErrorCodes.UnsupportedMetadata, zh, en, inner);

    public static DownloadException NetworkFailure(string zh, string en, Exception? inner = null) =>
        new(DownloadErrorCodes.Network, zh, en, inner);

    public static DownloadException IntegrityFailure(string zh, string en, Exception? inner = null) =>
        new(DownloadErrorCodes.Integrity, zh, en, inner);
}

/// <summary>下载超时/重试/并发等参数；测试可注入短超时。</summary>
internal sealed class DownloadTimeoutOptions
{
    /// <summary>从发起请求到收到响应头的超时。</summary>
    public TimeSpan Header { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>读取响应体时，连续无进展的最长等待时间。</summary>
    public TimeSpan BodyIdle { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>所有候选整体最多尝试的轮数。</summary>
    public int MaxRounds { get; init; } = 2;

    /// <summary>每个候选在每轮内最多尝试次数（1 次初次 + 1 次重试）。</summary>
    public int AttemptsPerCandidatePerRound { get; init; } = 2;

    /// <summary>进度消息合并发送的最小间隔（阶段切换/终态不受限制）。</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>关闭窗口时等待下载取消清理的上限。</summary>
    public TimeSpan ShutdownWait { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>同时下载的文件数上限。</summary>
    public int MaxConcurrency { get; init; } = 8;

    public static DownloadTimeoutOptions Default { get; } = new();
}

/// <summary>规则评估/原生库选择所需的当前运行环境（测试可注入任意组合）。</summary>
internal sealed record DownloadEnvironment(string OsName, string OsVersion, string Arch)
{
    public static DownloadEnvironment Current { get; } = CreateCurrent();

    public static DownloadEnvironment CreateCurrent()
    {
        var os = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            var other => other.ToString().ToLowerInvariant(),
        };
        return new DownloadEnvironment(os, Environment.OSVersion.Version.ToString(), arch);
    }

    /// <summary>用于 legacy natives 的 ${arch} 占位符（Mojang 约定 32/64）。</summary>
    public string NativeBitness => Arch is "x64" or "arm64" ? "64" : "32";
}

internal static class DownloadHash
{
    public static bool IsValidSha1(string? sha1) =>
        sha1 is { Length: 40 } && sha1.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    public static string NormalizeSha1(string? sha1, string label)
    {
        if (!IsValidSha1(sha1))
            throw DownloadException.UnsupportedMetadata(
                $"元数据中 {label} 的 SHA1 缺失或无效。",
                $"SHA1 for {label} is missing or invalid in metadata.");
        return sha1!.ToLowerInvariant();
    }

#pragma warning disable CA5350 // SHA1 是 Minecraft 元数据协议规定的校验算法，并非安全用途
    public static string ComputeSha1(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[20];
        System.Security.Cryptography.SHA1.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
#pragma warning restore CA5350
}