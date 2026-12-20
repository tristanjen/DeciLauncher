// Minecraft 版本清单 / 版本 JSON / 资源索引的 DTO 与严格解析。
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeciLauncher.Downloading;

internal sealed class ManifestEntry
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public required string ReleaseTime { get; init; }
    public string? Url { get; init; }
    public string? Sha1 { get; init; }
    public long? Size { get; init; }
}

internal sealed class VersionManifest
{
    public required string LatestRelease { get; init; }
    public required string LatestSnapshot { get; init; }
    public required IReadOnlyList<ManifestEntry> Versions { get; init; }

    public ManifestEntry? Find(string id) => Versions.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.Ordinal));
}

internal sealed class DownloadArtifactMetadata
{
    public string? Path { get; init; }
    public string? Sha1 { get; init; }
    public long? Size { get; init; }
    public string? Url { get; init; }
}

internal sealed class AssetIndexMetadata
{
    public required string Id { get; init; }
    public string? Sha1 { get; init; }
    public long? Size { get; init; }
    public string? Url { get; init; }
}

internal sealed class LoggingFileMetadata
{
    public required string Id { get; init; }
    public string? Sha1 { get; init; }
    public long? Size { get; init; }
    public string? Url { get; init; }
}

internal sealed class RuleOsMetadata
{
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? Arch { get; init; }
}

internal sealed class RuleMetadata
{
    public required string Action { get; init; }
    public RuleOsMetadata? Os { get; init; }
    public IReadOnlyDictionary<string, bool>? Features { get; init; }
}

internal sealed class LibraryMetadata
{
    public required string Name { get; init; }
    public required IReadOnlyList<RuleMetadata> Rules { get; init; }
    public DownloadArtifactMetadata? Artifact { get; init; }
    public IReadOnlyDictionary<string, DownloadArtifactMetadata>? Classifiers { get; init; }
    public IReadOnlyDictionary<string, string?>? Natives { get; init; }
}

internal sealed class VersionMetadata
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    public required string ReleaseTime { get; init; }
    public required string MainClass { get; init; }
    public required DownloadArtifactMetadata Client { get; init; }
    public required AssetIndexMetadata AssetIndex { get; init; }
    public required IReadOnlyList<LibraryMetadata> Libraries { get; init; }
    public LoggingFileMetadata? LoggingFile { get; init; }
}

internal sealed class AssetObjectMetadata
{
    public required string Hash { get; init; }
    public required long Size { get; init; }
}

internal sealed class AssetIndexMetadataFile
{
    public required IReadOnlyDictionary<string, AssetObjectMetadata> Objects { get; init; }
}

internal static class DownloadMetadataParser
{
    public const int MaxManifestBytes = 16 * 1024 * 1024;
    public const int MaxVersionBytes = 8 * 1024 * 1024;
    public const int MaxAssetIndexBytes = 64 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static VersionManifest ParseManifest(byte[] bytes)
    {
        ManifestDto? dto;
        try { dto = JsonSerializer.Deserialize<ManifestDto>(bytes, JsonOptions); }
        catch (JsonException ex) { throw Invalid("版本清单 JSON 无效。", "Invalid version manifest JSON.", ex); }
        if (dto?.Latest is null || dto.Versions is null)
            throw Invalid("版本清单缺少 latest 或 versions。", "Version manifest is missing latest or versions.");

        var latestRelease = RequiredText(dto.Latest.Release, "latest.release");
        var latestSnapshot = RequiredText(dto.Latest.Snapshot, "latest.snapshot");
        var versions = new List<ManifestEntry>(dto.Versions.Count);
        foreach (var item in dto.Versions)
        {
            if (item is null) throw Invalid("版本清单包含空条目。", "Version manifest contains a null entry.");
            versions.Add(new ManifestEntry
            {
                Id = RequiredText(item.Id, "versions[].id"),
                Type = RequiredText(item.Type, "versions[].type"),
                ReleaseTime = RequiredText(item.ReleaseTime, "versions[].releaseTime"),
                Url = item.Url,
                Sha1 = item.Sha1,
                Size = item.Size,
            });
        }

        return new VersionManifest { LatestRelease = latestRelease, LatestSnapshot = latestSnapshot, Versions = versions };
    }

    public static VersionMetadata ParseVersion(byte[] bytes, string expectedId)
    {
        VersionJsonDto? dto;
        try { dto = JsonSerializer.Deserialize<VersionJsonDto>(bytes, JsonOptions); }
        catch (JsonException ex) { throw Invalid("版本 JSON 无效。", "Invalid version JSON.", ex); }
        if (dto is null) throw Invalid("版本 JSON 为空。", "Version JSON is empty.");
        if (!string.Equals(dto.Id, expectedId, StringComparison.Ordinal))
            throw Invalid("版本 JSON 的 id 与请求不一致。", "Version JSON id does not match the request.");
        if (dto.Downloads?.Client is null)
            throw Invalid("版本 JSON 缺少 downloads.client。", "Version JSON is missing downloads.client.");
        if (dto.AssetIndex is null)
            throw Invalid("版本 JSON 缺少 assetIndex。", "Version JSON is missing assetIndex.");

        var libraries = new List<LibraryMetadata>();
        if (dto.Libraries is not null)
        {
            foreach (var lib in dto.Libraries)
            {
                if (lib is null) throw Invalid("版本 JSON 的 libraries 含空条目。", "Version JSON libraries contain a null entry.");
                libraries.Add(ConvertLibrary(lib));
            }
        }

        LoggingFileMetadata? logging = null;
        var file = dto.Logging?.Client?.File;
        if (file is not null)
        {
            logging = new LoggingFileMetadata
            {
                Id = RequiredText(file.Id, "logging.client.file.id"),
                Sha1 = file.Sha1,
                Size = file.Size,
                Url = file.Url,
            };
        }

        return new VersionMetadata
        {
            Id = dto.Id!,
            Type = RequiredText(dto.Type, "type"),
            ReleaseTime = RequiredText(dto.ReleaseTime, "releaseTime"),
            MainClass = RequiredText(dto.MainClass, "mainClass"),
            Client = ConvertArtifact(dto.Downloads.Client)!,
            AssetIndex = new AssetIndexMetadata
            {
                Id = RequiredText(dto.AssetIndex.Id, "assetIndex.id"),
                Sha1 = dto.AssetIndex.Sha1,
                Size = dto.AssetIndex.Size,
                Url = dto.AssetIndex.Url,
            },
            Libraries = libraries,
            LoggingFile = logging,
        };
    }

    public static AssetIndexMetadataFile ParseAssetIndex(byte[] bytes)
    {
        AssetIndexDto? dto;
        try { dto = JsonSerializer.Deserialize<AssetIndexDto>(bytes, JsonOptions); }
        catch (JsonException ex) { throw Invalid("资源索引 JSON 无效。", "Invalid asset index JSON.", ex); }
        if (dto?.Objects is null)
            throw Invalid("资源索引缺少 objects。", "Asset index is missing objects.");

        var objects = new Dictionary<string, AssetObjectMetadata>(StringComparer.Ordinal);
        foreach (var (name, obj) in dto.Objects)
        {
            if (string.IsNullOrEmpty(name) || obj is null)
                throw Invalid("资源索引包含空对象。", "Asset index contains an empty object.");
            if (!DownloadHash.IsValidSha1(obj.Hash))
                throw Invalid($"资源对象 {name} 的 SHA1 缺失或无效。", $"Asset object {name} has a missing or invalid SHA1.");
            if (obj.Size is null || obj.Size < 0)
                throw Invalid($"资源对象 {name} 的 size 缺失或无效。", $"Asset object {name} has a missing or invalid size.");
            objects[name] = new AssetObjectMetadata { Hash = obj.Hash!.ToLowerInvariant(), Size = obj.Size.Value };
        }

        return new AssetIndexMetadataFile { Objects = objects };
    }

    private static LibraryMetadata ConvertLibrary(LibraryDto lib)
    {
        var rules = new List<RuleMetadata>();
        if (lib.Rules is not null)
        {
            foreach (var rule in lib.Rules)
            {
                if (rule is null) throw Invalid("library rules 含空条目。", "Library rules contain a null entry.");
                rules.Add(new RuleMetadata
                {
                    Action = RequiredText(rule.Action, "rule.action"),
                    Os = rule.Os is null ? null : new RuleOsMetadata { Name = rule.Os.Name, Version = rule.Os.Version, Arch = rule.Os.Arch },
                    Features = rule.Features,
                });
            }
        }

        IReadOnlyDictionary<string, DownloadArtifactMetadata>? classifiers = null;
        if (lib.Downloads?.Classifiers is not null)
        {
            var map = new Dictionary<string, DownloadArtifactMetadata>(StringComparer.Ordinal);
            foreach (var (key, value) in lib.Downloads.Classifiers)
            {
                if (value is null) throw Invalid($"library classifier {key} 为空。", $"Library classifier {key} is null.");
                map[key] = ConvertArtifact(value)!;
            }
            classifiers = map;
        }

        return new LibraryMetadata
        {
            Name = RequiredText(lib.Name, "library.name"),
            Rules = rules,
            Artifact = ConvertArtifact(lib.Downloads?.Artifact),
            Classifiers = classifiers,
            Natives = lib.Natives,
        };
    }

    private static DownloadArtifactMetadata? ConvertArtifact(DownloadArtifactDto? dto) =>
        dto is null ? null : new DownloadArtifactMetadata { Path = dto.Path, Sha1 = dto.Sha1, Size = dto.Size, Url = dto.Url };

    private static string RequiredText(string? value, string label) =>
        string.IsNullOrWhiteSpace(value)
            ? throw Invalid($"元数据缺少 {label}。", $"Metadata is missing {label}.")
            : value;

    private static DownloadException Invalid(string zh, string en, Exception? inner = null) =>
        DownloadException.UnsupportedMetadata(zh, en, inner);

    private sealed class ManifestDto
    {
        [JsonPropertyName("latest")] public ManifestLatestDto? Latest { get; set; }
        [JsonPropertyName("versions")] public List<ManifestVersionDto?>? Versions { get; set; }
    }

    private sealed class ManifestLatestDto
    {
        [JsonPropertyName("release")] public string? Release { get; set; }
        [JsonPropertyName("snapshot")] public string? Snapshot { get; set; }
    }

    private sealed class ManifestVersionDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("sha1")] public string? Sha1 { get; set; }
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("releaseTime")] public string? ReleaseTime { get; set; }
    }

    private sealed class VersionJsonDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("mainClass")] public string? MainClass { get; set; }
        [JsonPropertyName("releaseTime")] public string? ReleaseTime { get; set; }
        [JsonPropertyName("libraries")] public List<LibraryDto?>? Libraries { get; set; }
        [JsonPropertyName("downloads")] public VersionDownloadsDto? Downloads { get; set; }
        [JsonPropertyName("assetIndex")] public AssetIndexRefDto? AssetIndex { get; set; }
        [JsonPropertyName("logging")] public LoggingDto? Logging { get; set; }
    }

    private sealed class VersionDownloadsDto
    {
        [JsonPropertyName("client")] public DownloadArtifactDto? Client { get; set; }
    }

    private sealed class DownloadArtifactDto
    {
        [JsonPropertyName("path")] public string? Path { get; set; }
        [JsonPropertyName("sha1")] public string? Sha1 { get; set; }
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
    }

    private sealed class AssetIndexRefDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("sha1")] public string? Sha1 { get; set; }
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
    }

    private sealed class LoggingDto
    {
        [JsonPropertyName("client")] public LoggingClientDto? Client { get; set; }
    }

    private sealed class LoggingClientDto
    {
        [JsonPropertyName("file")] public LoggingFileDto? File { get; set; }
    }

    private sealed class LoggingFileDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("sha1")] public string? Sha1 { get; set; }
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
    }

    private sealed class LibraryDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("rules")] public List<RuleDto?>? Rules { get; set; }
        [JsonPropertyName("downloads")] public LibraryDownloadsDto? Downloads { get; set; }
        [JsonPropertyName("natives")] public Dictionary<string, string?>? Natives { get; set; }
    }

    private sealed class LibraryDownloadsDto
    {
        [JsonPropertyName("artifact")] public DownloadArtifactDto? Artifact { get; set; }
        [JsonPropertyName("classifiers")] public Dictionary<string, DownloadArtifactDto?>? Classifiers { get; set; }
    }

    private sealed class RuleDto
    {
        [JsonPropertyName("action")] public string? Action { get; set; }
        [JsonPropertyName("os")] public RuleOsDto? Os { get; set; }
        [JsonPropertyName("features")] public Dictionary<string, bool>? Features { get; set; }
    }

    private sealed class RuleOsDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("arch")] public string? Arch { get; set; }
    }

    private sealed class AssetIndexDto
    {
        [JsonPropertyName("objects")] public Dictionary<string, AssetObjectDto?>? Objects { get; set; }
    }

    private sealed class AssetObjectDto
    {
        [JsonPropertyName("hash")] public string? Hash { get; set; }
        [JsonPropertyName("size")] public long? Size { get; set; }
    }
}