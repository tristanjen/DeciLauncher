// 把版本元数据 + 资源索引转成完整、去重、可校验的下载计划（纯函数）。
namespace DeciLauncher.Downloading;

internal enum PlannedFileKind
{
    VersionJson,
    VersionJar,
    Shared,
}

internal sealed class PlannedFile
{
    public required string RelativePath { get; init; }
    public required PlannedFileKind Kind { get; init; }
    public Uri? Url { get; init; }
    public byte[]? PrefetchedBytes { get; init; }
    public required string Sha1 { get; init; }
    public required long Size { get; init; }

    public bool IsVersionFile => Kind != PlannedFileKind.Shared;
}

internal sealed class DownloadPlan
{
    public required string VersionId { get; init; }
    public required IReadOnlyList<PlannedFile> Files { get; init; }
    public required long TotalBytes { get; init; }
}

internal static class DownloadPlanner
{
    public static DownloadPlan CreatePlan(
        VersionMetadata version,
        AssetIndexMetadataFile assetIndex,
        byte[] versionJsonBytes,
        byte[] assetIndexBytes,
        DownloadEnvironment environment)
    {
        if (!DownloadPaths.IsValidVersionId(version.Id))
            throw new DownloadException(DownloadErrorCodes.InvalidVersion,
                $"版本 id 无效：{version.Id}", $"Invalid version id: {version.Id}");

        var id = version.Id;
        var files = new List<PlannedFile>();
        var byPath = new Dictionary<string, PlannedFile>(StringComparer.OrdinalIgnoreCase);

        void AddFile(string relativePath, string sha1, long size, Uri? url, byte[]? data, PlannedFileKind kind)
        {
            var relative = DownloadPaths.ValidateRelativePath(relativePath);
            if (byPath.TryGetValue(relative, out var existing))
            {
                if (!string.Equals(existing.Sha1, sha1, StringComparison.Ordinal) || existing.Size != size)
                    throw DownloadException.UnsupportedMetadata(
                        $"下载计划中同一路径 {relative} 对应了不同的内容。",
                        $"The download plan maps {relative} to conflicting content.");
                return;
            }

            var file = new PlannedFile
            {
                RelativePath = relative,
                Kind = kind,
                Url = url,
                PrefetchedBytes = data,
                Sha1 = sha1,
                Size = size,
            };
            byPath.Add(relative, file);
            files.Add(file);
        }

        // 1) versions/<id>/<id>.json（原始官方字节，无需再下载）
        var jsonSha1 = DownloadHash.ComputeSha1(versionJsonBytes);
        AddFile($"versions/{id}/{id}.json", jsonSha1, versionJsonBytes.LongLength, null, versionJsonBytes, PlannedFileKind.VersionJson);

        // 2) versions/<id>/<id>.jar
        var clientSha1 = NormalizeSha1(version.Client.Sha1, "downloads.client.sha1");
        var clientSize = RequireSize(version.Client.Size, "downloads.client.size");
        var clientUrl = DownloadUrlResolver.Parse(version.Client.Url);
        AddFile($"versions/{id}/{id}.jar", clientSha1, clientSize, clientUrl, null, PlannedFileKind.VersionJar);

        // 3) assets/indexes/<assetIndex.id>.json（metadata 阶段已取得并校验）
        var indexId = DownloadPaths.ValidateFileName(version.AssetIndex.Id, "assetIndex.id");
        var indexSha1 = NormalizeSha1(version.AssetIndex.Sha1, "assetIndex.sha1");
        var indexSize = RequireSize(version.AssetIndex.Size, "assetIndex.size");
        if (assetIndexBytes.LongLength != indexSize || !string.Equals(DownloadHash.ComputeSha1(assetIndexBytes), indexSha1, StringComparison.Ordinal))
            throw DownloadException.IntegrityFailure("资源索引的大小或 SHA1 与元数据不一致。", "Asset index size or SHA1 does not match metadata.");
        AddFile($"assets/indexes/{indexId}.json", indexSha1, indexSize, null, assetIndexBytes, PlannedFileKind.Shared);

        // 4) assets/objects/<hash[0..2]>/<hash>（按 hash 去重）
        foreach (var pair in assetIndex.Objects)
        {
            var obj = pair.Value;
            if (!DownloadHash.IsValidSha1(obj.Hash))
                throw DownloadException.UnsupportedMetadata(
                    $"资源对象 {pair.Key} 的 SHA1 无效。", $"Asset object {pair.Key} has an invalid SHA1.");
            var hash = obj.Hash.ToLowerInvariant();
            if (obj.Size < 0)
                throw DownloadException.UnsupportedMetadata(
                    $"资源对象 {pair.Key} 的 size 无效。", $"Asset object {pair.Key} has an invalid size.");
            AddFile($"assets/objects/{hash[..2]}/{hash}", hash, obj.Size, DownloadUrlResolver.AssetObjectUrl(hash), null, PlannedFileKind.Shared);
        }

        // 5) logging.client.file -> assets/log_configs/<id>（有才下载）
        if (version.LoggingFile is not null)
        {
            var log = version.LoggingFile;
            var logId = DownloadPaths.ValidateFileName(log.Id, "logging.client.file.id");
            var logSha1 = NormalizeSha1(log.Sha1, "logging.client.file.sha1");
            var logSize = RequireSize(log.Size, "logging.client.file.size");
            var logUrl = DownloadUrlResolver.Parse(log.Url);
            AddFile($"assets/log_configs/{logId}", logSha1, logSize, logUrl, null, PlannedFileKind.Shared);
        }

        // 6) libraries（按 rules 选择 artifact 与 natives classifier）
        foreach (var lib in version.Libraries)
        {
            if (!DownloadRules.IsAllowed(lib.Rules, environment)) continue;

            var any = false;
            if (lib.Artifact is not null)
            {
                AddLibraryArtifact(lib, lib.Artifact, null, AddFile);
                any = true;
            }
            if (lib.Natives is not null)
            {
                var classifier = DownloadRules.ResolveNativeClassifier(lib, environment);
                if (lib.Classifiers is null || !lib.Classifiers.TryGetValue(classifier, out var nativeArtifact) || nativeArtifact is null)
                    throw DownloadException.UnsupportedMetadata(
                        $"library {lib.Name} 缺少 natives classifier {classifier}。",
                        $"Library {lib.Name} is missing natives classifier {classifier}.");
                AddLibraryArtifact(lib, nativeArtifact, classifier, AddFile);
                any = true;
            }
            if (!any) Log.Warn($"[Downloads] 跳过没有文件的 library: {lib.Name}");
        }

        return new DownloadPlan { VersionId = id, Files = files, TotalBytes = files.Sum(f => f.Size) };
    }

    private static void AddLibraryArtifact(
        LibraryMetadata library,
        DownloadArtifactMetadata artifact,
        string? classifier,
        Action<string, string, long, Uri?, byte[]?, PlannedFileKind> addFile)
    {
        var label = $"library {library.Name}";
        var sha1 = NormalizeSha1(artifact.Sha1, label + ".sha1");
        var size = RequireSize(artifact.Size, label + ".size");

        string relativePath;
        if (!string.IsNullOrWhiteSpace(artifact.Path))
        {
            relativePath = DownloadPaths.ValidateRelativePath(artifact.Path, label + ".path");
        }
        else if (MavenCoordinates.TryBuildPath(library.Name, classifier, out var derived))
        {
            relativePath = derived;
        }
        else
        {
            throw DownloadException.UnsupportedMetadata(
                $"library {library.Name} 缺少 path 且无法从 Maven 坐标推导。",
                $"Library {library.Name} has no path and its Maven coordinates cannot be derived.");
        }

        // 官方 artifact.path / Maven 推导路径都是相对 libraries/ 的（没有 libraries/ 前缀）。
        // 少量第三方元数据可能自带 libraries/ 前缀：统一剥离一次，避免落到 libraries/libraries/。
        relativePath = StripOptionalLibrariesPrefix(relativePath);

        Uri url;
        if (!string.IsNullOrWhiteSpace(artifact.Url))
        {
            url = DownloadUrlResolver.Parse(artifact.Url);
        }
        else
        {
            url = DownloadUrlResolver.LibraryUrl(relativePath);
        }

        // 下载计划的目标路径是相对游戏目录的：库文件在 libraries/ 下（LibraryPathMapper.BuildClassPath 同此布局）。
        addFile("libraries/" + relativePath, sha1, size, url, null, PlannedFileKind.Shared);
    }

    private static string StripOptionalLibrariesPrefix(string relativePath)
    {
        const string prefix = "libraries/";
        if (!relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return relativePath;

        var stripped = relativePath[prefix.Length..];
        if (stripped.Length == 0)
            throw DownloadException.UnsupportedMetadata(
                "library 的 path 只包含 libraries/ 前缀。", "The library path only contains a libraries/ prefix.");
        return stripped;
    }

    private static DownloadArtifactMetadata ValidateArtifact(DownloadArtifactMetadata artifact, string label)
    {
        _ = NormalizeSha1(artifact.Sha1, label + ".sha1");
        _ = RequireSize(artifact.Size, label + ".size");
        _ = DownloadUrlResolver.Parse(artifact.Url);
        return artifact;
    }

    private static string NormalizeSha1(string? sha1, string label) => DownloadHash.NormalizeSha1(sha1, label);

    private static long RequireSize(long? size, string label)
    {
        if (size is null || size < 0)
            throw DownloadException.UnsupportedMetadata(
                $"元数据缺少有效的 {label}。", $"Metadata is missing a valid {label}.");
        return size.Value;
    }
}

/// <summary>从 Maven 坐标（group:artifact:version[:classifier][@ext]）推导库文件相对路径。</summary>
internal static class MavenCoordinates
{
    public static bool TryBuildPath(string name, string? classifier, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return false;

        var ext = "jar";
        var coords = name;
        var at = name.LastIndexOf('@');
        if (at >= 0)
        {
            ext = name[(at + 1)..];
            coords = name[..at];
        }
        if (ext.Length == 0 || !IsSimpleToken(ext)) return false;

        var parts = coords.Split(':');
        if (parts.Length is < 3 or > 4) return false;
        var group = parts[0];
        var artifact = parts[1];
        var version = parts[2];
        var nameClassifier = parts.Length == 4 ? parts[3] : null;
        if (group.Length == 0 || artifact.Length == 0 || version.Length == 0) return false;
        if (!IsSimpleToken(artifact) || !IsSimpleToken(version)) return false;
        if (group.Split('.').Any(part => !IsSimpleToken(part))) return false;
        if (nameClassifier is not null && !IsSimpleToken(nameClassifier)) return false;
        if (classifier is not null && !IsSimpleToken(classifier)) return false;

        var finalClassifier = classifier ?? nameClassifier;
        var fileName = artifact + "-" + version + (finalClassifier is null ? "" : "-" + finalClassifier) + "." + ext;
        path = string.Join('/', group.Split('.')) + "/" + artifact + "/" + version + "/" + fileName;
        return true;
    }

    private static bool IsSimpleToken(string token) =>
        token.Length is > 0 and <= 128 && token.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+');
}
