// 官方元数据 URL 的校验与 BMCLAPI 镜像映射（纯函数，无网络）。
namespace DeciLauncher.Downloading;

internal readonly record struct DownloadCandidate(DownloadOrigin Origin, Uri Url);

internal static class DownloadUrlResolver
{
    public const string MirrorRoot = "https://bmclapi2.bangbang93.com";
    public const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    public const string ResourcesRoot = "https://resources.download.minecraft.net";
    public const string LibrariesRoot = "https://libraries.minecraft.net";

    private const string MirrorHost = "bmclapi2.bangbang93.com";
    private const string ResourcesHost = "resources.download.minecraft.net";
    private const string LibrariesHost = "libraries.minecraft.net";

    // 这些官方主机的镜像 URL 与官方 URL 路径相同，直接拼到镜像根。
    private static readonly HashSet<string> PathPreservingHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "piston-meta.mojang.com",
        "launchermeta.mojang.com",
        "launcher.mojang.com",
        "piston-data.mojang.com",
    };

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "piston-meta.mojang.com",
        "launchermeta.mojang.com",
        "launcher.mojang.com",
        "piston-data.mojang.com",
        ResourcesHost,
        LibrariesHost,
        MirrorHost,
    };

    public static DownloadOrigin OriginOf(Uri url)
    {
        var validated = Validate(url);
        return string.Equals(validated.Host, MirrorHost, StringComparison.OrdinalIgnoreCase)
            ? DownloadOrigin.Mirror
            : DownloadOrigin.Official;
    }

    /// <summary>校验元数据中的 URL：仅允许 https 的已知官方主机或 BMCL 主机。</summary>
    public static Uri Validate(Uri? url)
    {
        if (url is null || !url.IsAbsoluteUri)
            throw Bad("元数据中的 URL 无效。", "The metadata URL is invalid.");
        if (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw Bad($"元数据 URL 必须使用 https：{url}", $"Metadata URL must use https: {url}");
        if (url.UserInfo.Length > 0)
            throw Bad($"元数据 URL 不允许包含用户信息：{url}", $"Metadata URL must not contain user info: {url}");
        if (url.Fragment.Length > 0)
            throw Bad($"元数据 URL 不允许包含片段：{url}", $"Metadata URL must not contain a fragment: {url}");
        if (!url.IsDefaultPort)
            throw Bad($"元数据 URL 端口不受支持：{url}", $"Metadata URL port is not supported: {url}");
        if (!AllowedHosts.Contains(url.Host))
            throw Bad($"元数据 URL 主机不受支持：{url.Host}", $"Metadata URL host is not supported: {url.Host}");

        var path = url.AbsolutePath;
        foreach (var segment in path.Split('/'))
        {
            if (segment == ".." || segment == ".")
                throw Bad($"元数据 URL 路径不允许包含相对段：{url}", $"Metadata URL path may not contain relative segments: {url}");
        }

        return url;
    }

    public static Uri Parse(string? urlText)
    {
        if (string.IsNullOrWhiteSpace(urlText) || !Uri.TryCreate(urlText, UriKind.Absolute, out var uri))
            throw Bad($"元数据 URL 无效：{urlText}", $"Invalid metadata URL: {urlText}");
        return Validate(uri);
    }

    /// <summary>把官方 URL 改写为 BMCL 镜像 URL；BMCL URL 原样返回（不二次改写）。</summary>
    public static Uri ToMirror(Uri url)
    {
        var validated = Validate(url);
        if (string.Equals(validated.Host, MirrorHost, StringComparison.OrdinalIgnoreCase))
            return validated;

        var pathAndQuery = validated.PathAndQuery;
        if (PathPreservingHosts.Contains(validated.Host))
            return new Uri(MirrorRoot + pathAndQuery, UriKind.Absolute);
        if (string.Equals(validated.Host, ResourcesHost, StringComparison.OrdinalIgnoreCase))
            return new Uri(MirrorRoot + "/assets" + pathAndQuery, UriKind.Absolute);
        if (string.Equals(validated.Host, LibrariesHost, StringComparison.OrdinalIgnoreCase))
            return new Uri(MirrorRoot + "/maven" + pathAndQuery, UriKind.Absolute);

        throw Bad($"元数据 URL 主机不受支持：{validated.Host}", $"Metadata URL host is not supported: {validated.Host}");
    }

    /// <summary>
    /// 按下载源模式与已固定的「成功来源」列出候选顺序。
    /// mirror: BMCL→official；official-first: official→BMCL；official: 仅 official。
    /// 一旦换源成功，后续文件优先使用成功来源（sticky），但原来源仍作为候选。
    /// 已经是 BMCL 的 URL 不做二次改写。
    /// </summary>
    public static IReadOnlyList<DownloadCandidate> BuildCandidates(Uri url, DownloadSourceKind source, DownloadOrigin? sticky)
    {
        var validated = Validate(url);
        if (string.Equals(validated.Host, MirrorHost, StringComparison.OrdinalIgnoreCase))
            return new[] { new DownloadCandidate(DownloadOrigin.Mirror, validated) };

        var mirror = ToMirror(validated);
        var official = new DownloadCandidate(DownloadOrigin.Official, validated);
        var mirrored = new DownloadCandidate(DownloadOrigin.Mirror, mirror);

        if (source == DownloadSourceKind.Official)
            return new[] { official };

        var mirrorFirst = source == DownloadSourceKind.Mirror;
        if (sticky == DownloadOrigin.Mirror) mirrorFirst = true;
        else if (sticky == DownloadOrigin.Official) mirrorFirst = false;

        return mirrorFirst ? new[] { mirrored, official } : new[] { official, mirrored };
    }

    public static Uri AssetObjectUrl(string hash) =>
        new(ResourcesRoot + "/" + hash[..2] + "/" + hash, UriKind.Absolute);

    public static Uri LibraryUrl(string relativePath) =>
        new(LibrariesRoot + "/" + relativePath.TrimStart('/'), UriKind.Absolute);

    private static DownloadException Bad(string zh, string en) =>
        DownloadException.UnsupportedMetadata(zh, en);
}