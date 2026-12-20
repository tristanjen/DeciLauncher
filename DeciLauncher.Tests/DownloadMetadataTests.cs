// DownloadMetadataParser 严格性测试：manifest / version / asset index 的 DTO 解析与失败分类。
using System.Text;
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadMetadataTests
{
    private static readonly DownloadTestFixture Fixture = new();

    [Fact]
    public void ParseManifest_ReturnsAllEntriesAndLatestPointers()
    {
        var manifest = DownloadMetadataParser.ParseManifest(Fixture.ManifestBytes);

        Assert.Equal(DownloadTestFixture.VersionId, manifest.LatestRelease);
        Assert.Equal(DownloadTestFixture.SnapshotId, manifest.LatestSnapshot);
        Assert.Equal(2, manifest.Versions.Count);
        Assert.Equal(DownloadTestFixture.VersionId, manifest.Versions[0].Id);
        Assert.Equal("release", manifest.Versions[0].Type);
        Assert.Equal("2023-12-07T12:00:00+00:00", manifest.Versions[0].ReleaseTime);
        Assert.Equal(Fixture.VersionJsonUrl, manifest.Versions[0].Url);
        Assert.Equal(DownloadTestUtil.Sha1(Fixture.VersionJsonBytes), manifest.Versions[0].Sha1);
        Assert.Equal(Fixture.VersionJsonBytes.Length, manifest.Versions[0].Size);
        Assert.Equal("snapshot", manifest.Versions[1].Type);
    }

    [Fact]
    public void ParseManifest_FindByExactId()
    {
        var manifest = DownloadMetadataParser.ParseManifest(Fixture.ManifestBytes);
        Assert.NotNull(manifest.Find(DownloadTestFixture.VersionId));
        Assert.Equal(DownloadTestFixture.SnapshotId, manifest.Find(DownloadTestFixture.SnapshotId)!.Id);
        Assert.Null(manifest.Find("missing"));
        Assert.Null(manifest.Find("1.20.4 "));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"latest\":{\"release\":\"1.20.4\",\"snapshot\":\"24w03a\"}}")]
    [InlineData("{\"versions\":[]}")]
    [InlineData("{\"latest\":{\"release\":\"1.20.4\",\"snapshot\":\"24w03a\"},\"versions\":null}")]
    [InlineData("{\"latest\":{\"release\":\"\",\"snapshot\":\"24w03a\"},\"versions\":[]}")]
    [InlineData("{\"latest\":{\"release\":\"1.20.4\",\"snapshot\":\"24w03a\"},\"versions\":[{\"id\":\"1.20.4\"}]}")]
    [InlineData("{\"latest\":{\"release\":\"1.20.4\",\"snapshot\":\"24w03a\"},\"versions\":[null]}")]
    [InlineData("{\"latest\":{\"release\":\"1.20.4\",\"snapshot\":\"24w03a\"},\"versions\":[],}")]
    [InlineData("{\"latest\":{\"release\":\"1.20.4\",\"snapshot\":\"24w03a\"},/*c*/\"versions\":[]}")]
    public void ParseManifest_RejectsMalformedOrIncompletePayloads(string json)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadMetadataParser.ParseManifest(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void ParseManifest_RejectsNullBytes()
    {
        Assert.ThrowsAny<Exception>(() => DownloadMetadataParser.ParseManifest(null!));
    }

    [Fact]
    public void ParseVersion_MapsFieldsLibrariesLoggingAssetIndex()
    {
        var version = DownloadMetadataParser.ParseVersion(Fixture.VersionJsonBytes, DownloadTestFixture.VersionId);

        Assert.Equal(DownloadTestFixture.VersionId, version.Id);
        Assert.Equal("release", version.Type);
        Assert.Equal("net.minecraft.client.main.Main", version.MainClass);
        Assert.Equal("2023-12-07T12:00:00+00:00", version.ReleaseTime);
        Assert.Equal(Fixture.ClientJar.Length, version.Client.Size);
        Assert.Equal(DownloadTestUtil.Sha1(Fixture.ClientJar), version.Client.Sha1);
        Assert.Equal(Fixture.ClientUrl, version.Client.Url);
        Assert.Equal(DownloadTestFixture.AssetIndexId, version.AssetIndex.Id);
        Assert.Equal(Fixture.AssetIndexBytes.Length, version.AssetIndex.Size);
        Assert.Equal(DownloadTestFixture.LogFileName, version.LoggingFile!.Id);
        Assert.Equal(DownloadTestUtil.Sha1(Fixture.LogConfig), version.LoggingFile.Sha1);
        Assert.Equal(4, version.Libraries.Count);
        Assert.Equal("org.lwjgl:lwjgl:3.3.3", version.Libraries[3].Name);
        Assert.NotNull(version.Libraries[3].Classifiers);
        Assert.True(version.Libraries[3].Classifiers!.ContainsKey("natives-windows-64"));
        Assert.Equal("natives-windows-$" + "{arch}", version.Libraries[3].Natives!["windows"]);
        Assert.Single(version.Libraries[1].Rules);
        Assert.Equal("windows", version.Libraries[1].Rules[0].Os!.Name);
    }

    [Fact]
    public void ParseVersion_IdMismatchIsUnsupportedMetadata()
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadMetadataParser.ParseVersion(Fixture.VersionJsonBytes, "1.20.5"));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    public void ParseVersion_EmptyOrNonObjectIsUnsupportedMetadata(string json)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadMetadataParser.ParseVersion(Encoding.UTF8.GetBytes(json), "1.20.4"));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    private static string VersionJsonWithout(string propertyName)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Fixture.VersionJsonBytes);
        var dict = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        dict.Remove(propertyName);
        using var ms = new MemoryStream();
        using var writer = new System.Text.Json.Utf8JsonWriter(ms);
        writer.WriteStartObject();
        foreach (var pair in dict)
        {
            writer.WritePropertyName(pair.Key);
            pair.Value.WriteTo(writer);
        }
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Theory]
    [InlineData("downloads")]
    [InlineData("assetIndex")]
    [InlineData("mainClass")]
    [InlineData("type")]
    [InlineData("releaseTime")]
    public void ParseVersion_RequiresCoreFields(string property)
    {
        var json = VersionJsonWithout(property);
        var ex = Assert.Throws<DownloadException>(() => DownloadMetadataParser.ParseVersion(Encoding.UTF8.GetBytes(json), DownloadTestFixture.VersionId));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void ParseVersion_MissingLoggingIsAllowed()
    {
        var json = VersionJsonWithout("logging");
        var version = DownloadMetadataParser.ParseVersion(Encoding.UTF8.GetBytes(json), DownloadTestFixture.VersionId);
        Assert.Null(version.LoggingFile);
    }

    [Fact]
    public void ParseAssetIndex_AllObjectsWithValidatedHashesAndSizes()
    {
        var index = DownloadMetadataParser.ParseAssetIndex(Fixture.AssetIndexBytes);

        Assert.Equal(3, index.Objects.Count);
        Assert.True(index.Objects.ContainsKey("minecraft/lang/en_us.json"));
        Assert.True(index.Objects.ContainsKey("minecraft/sounds/click.ogg"));
        Assert.True(index.Objects.ContainsKey("minecraft/duplicate_alias.txt"));
        Assert.Equal(Fixture.Asset1Sha1, index.Objects["minecraft/lang/en_us.json"].Hash);
        Assert.Equal(Fixture.Asset1.Length, index.Objects["minecraft/lang/en_us.json"].Size);
        Assert.Equal(index.Objects["minecraft/lang/en_us.json"].Hash, index.Objects["minecraft/duplicate_alias.txt"].Hash);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"objects\":null}")]
    [InlineData("{\"objects\":{\"a\":null}}")]
    [InlineData("{\"objects\":{\"a\":{\"hash\":\"short\",\"size\":1}}}")]
    [InlineData("{\"objects\":{\"a\":{\"hash\":\"" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" + "\",\"size\":-1}}}")]
    [InlineData("{\"objects\":{\"a\":{\"hash\":\"" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" + "\"}}}")]
    [InlineData("{\"objects\":{\"\":{\"hash\":\"" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" + "\",\"size\":1}}}")]
    public void ParseAssetIndex_RejectsInvalidEntries(string json)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadMetadataParser.ParseAssetIndex(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void ParseAssetIndex_NormalisesUppercaseHashToLowercase()
    {
        const string upper = "ABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCD";
        var json = "{\"objects\":{\"a\":{\"hash\":\"" + upper + "\",\"size\":1}}}";
        var index = DownloadMetadataParser.ParseAssetIndex(Encoding.UTF8.GetBytes(json));
        Assert.Equal(upper.ToLowerInvariant(), index.Objects["a"].Hash);
    }

    [Fact]
    public void SizeLimits_MatchContract()
    {
        Assert.Equal(16 * 1024 * 1024, DownloadMetadataParser.MaxManifestBytes);
        Assert.Equal(8 * 1024 * 1024, DownloadMetadataParser.MaxVersionBytes);
        Assert.Equal(64 * 1024 * 1024, DownloadMetadataParser.MaxAssetIndexBytes);
    }
}
