// DownloadPlanner 测试：完整计划、rules/arch/natives、去重、logging、Maven 路径与逃逸拒绝。
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadPlannerTests
{
    private static readonly DownloadTestFixture Fixture = new();

    private static (VersionMetadata Version, AssetIndexMetadataFile Index) LoadFixture()
    {
        var manifest = DownloadMetadataParser.ParseManifest(Fixture.ManifestBytes);
        var entry = manifest.Find(DownloadTestFixture.VersionId)!;
        var version = DownloadMetadataParser.ParseVersion(Fixture.VersionJsonBytes, entry.Id);
        var index = DownloadMetadataParser.ParseAssetIndex(Fixture.AssetIndexBytes);
        return (version, index);
    }

    private static DownloadPlan PlanFor(VersionMetadata version, AssetIndexMetadataFile index, DownloadEnvironment? env = null)
        => DownloadPlanner.CreatePlan(version, index, Fixture.VersionJsonBytes, Fixture.AssetIndexBytes, env ?? DownloadTestFixture.WindowsX64);

    private static VersionMetadata Copy(
        VersionMetadata v,
        string? id = null,
        DownloadArtifactMetadata? client = null,
        AssetIndexMetadata? assetIndex = null,
        IReadOnlyList<LibraryMetadata>? libraries = null,
        LoggingFileMetadata? loggingFile = null,
        bool omitLogging = false) => new()
        {
            Id = id ?? v.Id,
            Type = v.Type,
            ReleaseTime = v.ReleaseTime,
            MainClass = v.MainClass,
            Client = client ?? v.Client,
            AssetIndex = assetIndex ?? v.AssetIndex,
            Libraries = libraries ?? v.Libraries,
            LoggingFile = omitLogging ? null : loggingFile ?? v.LoggingFile,
        };

    private static LibraryMetadata Lib(
        string name,
        string path,
        string sha1,
        long size,
        string? url = null,
        IReadOnlyList<RuleMetadata>? rules = null,
        IReadOnlyDictionary<string, DownloadArtifactMetadata>? classifiers = null,
        IReadOnlyDictionary<string, string?>? natives = null) => new()
        {
            Name = name,
            Rules = rules ?? Array.Empty<RuleMetadata>(),
            Artifact = new DownloadArtifactMetadata { Path = path, Sha1 = sha1, Size = size, Url = url },
            Classifiers = classifiers,
            Natives = natives,
        };

    private static HashSet<string> PathSet(DownloadPlan plan) => plan.Files.Select(f => f.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // 计划中的 library 目标位于 libraries/ 下；官方 artifact.path 与 Maven 推导路径不带该前缀。
    private static string LibDest(string libraryRelativePath) => "libraries/" + libraryRelativePath;

    [Fact]
    public void CreatePlan_WindowsX64_ProducesExactExpectedFilesWithValidatedHashesAndSizes()
    {
        var (version, index) = LoadFixture();
        var plan = PlanFor(version, index);

        Assert.Equal(DownloadTestFixture.VersionId, plan.VersionId);
        Assert.Equal(Fixture.ExpectedFileCount, plan.Files.Count);
        Assert.Equal(Fixture.ExpectedTotalBytes, plan.TotalBytes);
        Assert.Equal(plan.Files.Sum(f => f.Size), plan.TotalBytes);
        Assert.Equal(Fixture.ExpectedFiles.Count, plan.Files.Select(f => f.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var expectedKeys = Fixture.ExpectedFiles.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var actualKeys = plan.Files.Select(f => f.RelativePath).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedKeys, actualKeys);

        foreach (var file in plan.Files)
        {
            var expected = Fixture.ExpectedFiles[file.RelativePath];
            Assert.Equal(DownloadTestUtil.Sha1(expected), file.Sha1);
            Assert.Equal(expected.Length, file.Size);
        }
    }

    [Fact]
    public void CreatePlan_WindowsX64_AppliesRulesAndSelects64BitNativeClassifier()
    {
        var (version, index) = LoadFixture();
        var paths = PathSet(PlanFor(version, index));

        Assert.Contains(LibDest(Fixture.LibPath), paths);
        Assert.Contains(LibDest(Fixture.WindowsOnlyLibPath), paths);
        Assert.Contains(LibDest(Fixture.LwjglPath), paths);
        Assert.Contains(LibDest(Fixture.Native64Path), paths);
        Assert.DoesNotContain(LibDest(Fixture.OsxOnlyLibPath), paths);
        Assert.DoesNotContain(LibDest(Fixture.Native32Path), paths);
    }

    [Fact]
    public void CreatePlan_WindowsX86_Selects32BitNativeClassifierOnly()
    {
        var (version, index) = LoadFixture();
        var paths = PathSet(PlanFor(version, index, DownloadTestFixture.WindowsX86));

        Assert.Contains(LibDest(Fixture.Native32Path), paths);
        Assert.DoesNotContain(LibDest(Fixture.Native64Path), paths);
        Assert.Contains(LibDest(Fixture.WindowsOnlyLibPath), paths);
        Assert.DoesNotContain(LibDest(Fixture.OsxOnlyLibPath), paths);
    }

    [Fact]
    public void CreatePlan_OrdersVersionJsonThenJarThenSharedFiles()
    {
        var (version, index) = LoadFixture();
        var plan = PlanFor(version, index);

        Assert.Equal(PlannedFileKind.VersionJson, plan.Files[0].Kind);
        Assert.Equal(Fixture.VersionJsonRelativePath, plan.Files[0].RelativePath);
        Assert.Equal(PlannedFileKind.VersionJar, plan.Files[1].Kind);
        Assert.Equal(Fixture.ClientJarRelativePath, plan.Files[1].RelativePath);
        Assert.Equal(Fixture.AssetIndexRelativePath, plan.Files[2].RelativePath);
        Assert.All(plan.Files.Skip(2), f => Assert.Equal(PlannedFileKind.Shared, f.Kind));
        Assert.False(plan.Files[0].IsVersionFile == false);
        Assert.True(plan.Files[1].IsVersionFile);
    }

    [Fact]
    public void CreatePlan_PrefetchedMetadataIsUsedForVersionJsonAndAssetIndex()
    {
        var (version, index) = LoadFixture();
        var plan = PlanFor(version, index);

        var json = plan.Files.Single(f => f.RelativePath == Fixture.VersionJsonRelativePath);
        Assert.Equal(Fixture.VersionJsonBytes, json.PrefetchedBytes);
        Assert.Null(json.Url);
        Assert.Equal(DownloadTestUtil.Sha1(Fixture.VersionJsonBytes), json.Sha1);

        var indexFile = plan.Files.Single(f => f.RelativePath == Fixture.AssetIndexRelativePath);
        Assert.Equal(Fixture.AssetIndexBytes, indexFile.PrefetchedBytes);
        Assert.Null(indexFile.Url);
        Assert.Equal(Fixture.AssetIndexSha1, indexFile.Sha1);

        var jar = plan.Files.Single(f => f.RelativePath == Fixture.ClientJarRelativePath);
        Assert.Null(jar.PrefetchedBytes);
        Assert.Equal(Fixture.ClientUrl, jar.Url!.AbsoluteUri);
    }

    [Fact]
    public void CreatePlan_UrlsMapToOfficialHostsAndExpectedResources()
    {
        var (version, index) = LoadFixture();
        var plan = PlanFor(version, index);
        var byPath = plan.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(Fixture.Asset1Url, byPath[Fixture.Asset1RelativePath].Url!.AbsoluteUri);
        Assert.Equal(Fixture.Asset2Url, byPath[Fixture.Asset2RelativePath].Url!.AbsoluteUri);
        Assert.Equal(Fixture.LogUrl, byPath[Fixture.LogConfigRelativePath].Url!.AbsoluteUri);
        Assert.Equal(Fixture.LwjglUrl, byPath[LibDest(Fixture.LwjglPath)].Url!.AbsoluteUri);
        Assert.Equal(Fixture.Native64Url, byPath[LibDest(Fixture.Native64Path)].Url!.AbsoluteUri);
    }

    [Fact]
    public void CreatePlan_DedupesAssetObjectsByHash_AndSkipsDuplicateAliases()
    {
        var (version, index) = LoadFixture();
        var plan = PlanFor(version, index);

        var assets = plan.Files.Where(f => f.RelativePath.StartsWith("assets/objects/", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, assets.Count);
        Assert.Contains(assets, f => f.RelativePath == Fixture.Asset1RelativePath);
        Assert.Contains(assets, f => f.RelativePath == Fixture.Asset2RelativePath);
        Assert.DoesNotContain(plan.Files, f => f.RelativePath.Contains("duplicate_alias", StringComparison.Ordinal));
    }

    [Fact]
    public void CreatePlan_WithoutLoggingFile_DoesNotPlanLogConfig()
    {
        var (version, index) = LoadFixture();
        var plan = PlanFor(Copy(version, omitLogging: true), index);

        Assert.DoesNotContain(plan.Files, f => f.RelativePath == Fixture.LogConfigRelativePath);
        Assert.Equal(Fixture.ExpectedFileCount - 1, plan.Files.Count);
        Assert.Equal(Fixture.ExpectedTotalBytes - Fixture.LogConfig.Length, plan.TotalBytes);
    }

    [Fact]
    public void CreatePlan_Linux_ExcludesWindowsOnlyAndOsxOnlyLibraries()
    {
        var (version, index) = LoadFixture();
        var libs = version.Libraries.Where(l => l.Name != "org.lwjgl:lwjgl:3.3.3").ToArray();
        var linux = new DownloadEnvironment("linux", "6.5.0", "x64");

        var paths = PathSet(PlanFor(Copy(version, libraries: libs), index, linux));

        Assert.Contains(LibDest(Fixture.LibPath), paths);
        Assert.DoesNotContain(LibDest(Fixture.WindowsOnlyLibPath), paths);
        Assert.DoesNotContain(LibDest(Fixture.OsxOnlyLibPath), paths);
    }

    [Fact]
    public void CreatePlan_MacOs_IncludesOsxOnlyLibraryAndExcludesWindowsOnly()
    {
        var (version, index) = LoadFixture();
        var libs = version.Libraries.Where(l => l.Name != "org.lwjgl:lwjgl:3.3.3").ToArray();
        var mac = new DownloadEnvironment("osx", "14.0", "arm64");

        var paths = PathSet(PlanFor(Copy(version, libraries: libs), index, mac));

        Assert.Contains(LibDest(Fixture.OsxOnlyLibPath), paths);
        Assert.DoesNotContain(LibDest(Fixture.WindowsOnlyLibPath), paths);
    }

    [Fact]
    public void CreatePlan_LwjglMissingLinuxClassifier_ThrowsUnsupportedMetadata()
    {
        var (version, index) = LoadFixture();
        var linux = new DownloadEnvironment("linux", "6.5.0", "x64");

        var ex = Assert.Throws<DownloadException>(() => PlanFor(version, index, linux));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_NoMatchingNativePlatform_ThrowsUnsupportedMetadata()
    {
        var (version, index) = LoadFixture();
        var mac = new DownloadEnvironment("osx", "14.0", "arm64");

        var ex = Assert.Throws<DownloadException>(() => PlanFor(version, index, mac));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_MissingNativeClassifierForArch_ThrowsUnsupportedMetadata()
    {
        var (version, index) = LoadFixture();
        var lib = new LibraryMetadata
        {
            Name = "org.lwjgl:lwjgl:3.3.3",
            Rules = Array.Empty<RuleMetadata>(),
            Artifact = new DownloadArtifactMetadata { Path = Fixture.LwjglPath, Sha1 = DownloadTestUtil.Sha1(Fixture.LwjglJar), Size = Fixture.LwjglJar.Length, Url = Fixture.LwjglUrl },
            Classifiers = new Dictionary<string, DownloadArtifactMetadata>
            {
                ["natives-windows-32"] = new DownloadArtifactMetadata { Path = Fixture.Native32Path, Sha1 = DownloadTestUtil.Sha1(Fixture.Native32Jar), Size = Fixture.Native32Jar.Length, Url = Fixture.Native32Url },
            },
            Natives = new Dictionary<string, string?> { ["windows"] = "natives-windows-$" + "{arch}" },
        };

        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, libraries: new[] { lib }), index, DownloadTestFixture.WindowsX64));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    private static LibraryMetadata DerivedLib(string name, byte[] content, string? path = null, string? url = null) => new()
    {
        Name = name,
        Rules = Array.Empty<RuleMetadata>(),
        Artifact = new DownloadArtifactMetadata { Path = path, Sha1 = DownloadTestUtil.Sha1(content), Size = content.Length, Url = url },
    };

    [Fact]
    public void CreatePlan_DerivesMavenPathAndLibrariesUrl_WhenArtifactPathAndUrlAreAbsent()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("derived-maven-content");
        var lib = DerivedLib("org.example:derived:2.0", content);

        var plan = PlanFor(Copy(version, libraries: new[] { lib }), index);
        var file = plan.Files.Single(f => f.RelativePath == "libraries/org/example/derived/2.0/derived-2.0.jar");

        Assert.Equal("https://libraries.minecraft.net/org/example/derived/2.0/derived-2.0.jar", file.Url!.AbsoluteUri);
        Assert.Equal(DownloadTestUtil.Sha1(content), file.Sha1);
        Assert.Equal(content.Length, file.Size);
    }

    [Fact]
    public void CreatePlan_DerivesClassifierFromMavenName_WhenArtifactPathAbsent()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("derived-classifier-content");
        var lib = DerivedLib("org.example:derived:2.0:natives-windows-64", content);

        var plan = PlanFor(Copy(version, libraries: new[] { lib }), index, DownloadTestFixture.WindowsX64);

        Assert.Contains(plan.Files, f => f.RelativePath == "libraries/org/example/derived/2.0/derived-2.0-natives-windows-64.jar");
    }

    [Fact]
    public void CreatePlan_ArtifactPathWithOptionalLibrariesPrefix_IsNormalizedOnce_AndUrlUsesMavenMappingOnly()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("prefixed-libraries-content");
        var lib = DerivedLib("org.example:prefixed:1.0", content,
            path: "libraries/org/example/prefixed/1.0/prefixed-1.0.jar");

        var plan = PlanFor(Copy(version, libraries: new[] { lib }), index);
        var file = plan.Files.Single(f => f.RelativePath == "libraries/org/example/prefixed/1.0/prefixed-1.0.jar");

        Assert.Equal("https://libraries.minecraft.net/org/example/prefixed/1.0/prefixed-1.0.jar", file.Url!.AbsoluteUri);
        Assert.DoesNotContain(plan.Files, f => f.RelativePath.StartsWith("libraries/libraries/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("/maven/libraries/", file.Url.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("https://bmclapi2.bangbang93.com/maven/org/example/prefixed/1.0/prefixed-1.0.jar",
            DownloadUrlResolver.ToMirror(file.Url).AbsoluteUri);
    }

    [Fact]
    public void CreatePlan_DerivedMavenLibrary_MirrorUrlHasSingleMavenPrefix_AndLibrariesDestination()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("derived-maven-mirror-content");
        var lib = DerivedLib("org.example:mirrored:3.1", content);

        var plan = PlanFor(Copy(version, libraries: new[] { lib }), index);
        var file = plan.Files.Single(f => f.RelativePath == "libraries/org/example/mirrored/3.1/mirrored-3.1.jar");
        var mirror = DownloadUrlResolver.ToMirror(file.Url!);

        Assert.Equal("https://libraries.minecraft.net/org/example/mirrored/3.1/mirrored-3.1.jar", file.Url!.AbsoluteUri);
        Assert.Equal("https://bmclapi2.bangbang93.com/maven/org/example/mirrored/3.1/mirrored-3.1.jar", mirror.AbsoluteUri);
    }

    [Fact]
    public void CreatePlan_ArtifactPathThatIsOnlyLibrariesPrefix_IsRejected()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("prefix-only-content");
        var lib = DerivedLib("org.example:onlyprefix:1.0", content, path: "libraries/");

        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, libraries: new[] { lib }), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_ArtifactPathWithNestedLibrariesFolderAfterPrefix_KeepsInnerFolder()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("nested-libraries-content");
        var lib = DerivedLib("org.example:nested:1.0", content, path: "libraries/libraries/nested.jar");

        var plan = PlanFor(Copy(version, libraries: new[] { lib }), index);
        var file = plan.Files.Single(f => f.RelativePath == "libraries/libraries/nested.jar");

        Assert.Equal("https://libraries.minecraft.net/libraries/nested.jar", file.Url!.AbsoluteUri);
    }

    [Theory]
    [InlineData("org.example:foo:1.0", null, "org/example/foo/1.0/foo-1.0.jar")]
    [InlineData("org.example:foo:1.0", "natives-windows-64", "org/example/foo/1.0/foo-1.0-natives-windows-64.jar")]
    [InlineData("org.example:foo:1.0:special", null, "org/example/foo/1.0/foo-1.0-special.jar")]
    [InlineData("org.example:foo:1.0@zip", null, "org/example/foo/1.0/foo-1.0.zip")]
    [InlineData("org.example:foo:1.0@zip", "special", "org/example/foo/1.0/foo-1.0-special.zip")]
    public void MavenCoordinates_DerivesPath(string name, string? classifier, string expected)
    {
        Assert.True(MavenCoordinates.TryBuildPath(name, classifier, out var path));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("org.example:foo")]
    [InlineData("org.example:foo:1.0:a:b")]
    [InlineData("org.example:foo:1.0@")]
    [InlineData("../x:foo:1.0")]
    [InlineData("org..example:foo:1.0")]
    [InlineData("org.example:foo bar:1.0")]
    public void MavenCoordinates_RejectsInvalidNames(string name)
    {
        Assert.False(MavenCoordinates.TryBuildPath(name, null, out var path));
        Assert.Equal(string.Empty, path);
    }

    [Theory]
    [InlineData("../evil.jar")]
    [InlineData("assets/../../evil.jar")]
    [InlineData("/etc/evil.jar")]
    [InlineData("C:/evil.jar")]
    [InlineData("libraries\\..\\evil.jar")]
    [InlineData("assets/evil.jar:ads")]
    [InlineData("assets//evil.jar")]
    [InlineData("assets/./evil.jar")]
    public void CreatePlan_RejectsEscapingOrUnsafeLibraryPaths(string path)
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("evil-lib");
        var lib = Lib("org.example:evil:1.0", path, DownloadTestUtil.Sha1(content), content.Length, Fixture.LibUrl);

        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, libraries: new[] { lib }), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_RejectsEscapingLoggingFileName()
    {
        var (version, index) = LoadFixture();
        var log = new LoggingFileMetadata { Id = "../evil.xml", Sha1 = DownloadTestUtil.Sha1(Fixture.LogConfig), Size = Fixture.LogConfig.Length, Url = Fixture.LogUrl };

        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, loggingFile: log), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_SamePathWithDifferentExpectedContent_IsRejected()
    {
        var (version, index) = LoadFixture();
        var a = DownloadTestUtil.Utf8("conflict-a");
        var b = DownloadTestUtil.Utf8("conflict-b");
        var lib1 = Lib("org.example:one:1.0", "libraries/org/example/dup.jar", DownloadTestUtil.Sha1(a), a.Length, Fixture.LibUrl);
        var lib2 = Lib("org.example:two:1.0", "libraries/org/example/dup.jar", DownloadTestUtil.Sha1(b), b.Length, Fixture.LibUrl);

        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, libraries: new[] { lib1, lib2 }), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_SamePathWithSameExpectedContent_IsDeduped()
    {
        var (version, index) = LoadFixture();
        var content = DownloadTestUtil.Utf8("duplicate-same-content");
        var sha = DownloadTestUtil.Sha1(content);
        var lib1 = Lib("org.example:one:1.0", "libraries/org/example/dup.jar", sha, content.Length, Fixture.LibUrl);
        var lib2 = Lib("org.example:two:1.0", "libraries/org/example/dup.jar", sha, content.Length, Fixture.LibUrl);

        var plan = PlanFor(Copy(version, libraries: new[] { lib1, lib2 }), index);

        Assert.Single(plan.Files, f => f.RelativePath == "libraries/org/example/dup.jar");
    }

    [Fact]
    public void CreatePlan_MissingClientSha1OrSize_IsUnsupportedMetadata()
    {
        var (version, index) = LoadFixture();
        var noSha = new DownloadArtifactMetadata { Sha1 = null, Size = version.Client.Size, Url = version.Client.Url };
        var ex1 = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, client: noSha), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex1.Code);

        var noSize = new DownloadArtifactMetadata { Sha1 = version.Client.Sha1, Size = null, Url = version.Client.Url };
        var ex2 = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, client: noSize), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex2.Code);
    }

    [Fact]
    public void CreatePlan_MissingAssetIndexIntegrityFields_IsUnsupportedMetadata()
    {
        var (version, index) = LoadFixture();
        var noSha = new AssetIndexMetadata { Id = version.AssetIndex.Id, Sha1 = null, Size = version.AssetIndex.Size, Url = version.AssetIndex.Url };
        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, assetIndex: noSha), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_AssetIndexBytesNotMatchingMetadata_IsIntegrityFailure()
    {
        var (version, index) = LoadFixture();

        var ex = Assert.Throws<DownloadException>(() => DownloadPlanner.CreatePlan(version, index, Fixture.VersionJsonBytes, DownloadTestUtil.Utf8("wrong-index-bytes"), DownloadTestFixture.WindowsX64));

        Assert.Equal(DownloadErrorCodes.Integrity, ex.Code);
    }

    [Fact]
    public void CreatePlan_InvalidAssetHash_IsUnsupportedMetadata()
    {
        var (version, _) = LoadFixture();
        var badIndex = new AssetIndexMetadataFile
        {
            Objects = new Dictionary<string, AssetObjectMetadata>
            {
                ["bad"] = new AssetObjectMetadata { Hash = "not-a-sha1", Size = 1 },
            },
        };

        var ex = Assert.Throws<DownloadException>(() => DownloadPlanner.CreatePlan(version, badIndex, Fixture.VersionJsonBytes, Fixture.AssetIndexBytes, DownloadTestFixture.WindowsX64));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void CreatePlan_InvalidVersionId_IsInvalidVersion()
    {
        var (version, index) = LoadFixture();
        var bad = Copy(version, id: "../escape");

        var ex = Assert.Throws<DownloadException>(() => DownloadPlanner.CreatePlan(bad, index, Fixture.VersionJsonBytes, Fixture.AssetIndexBytes, DownloadTestFixture.WindowsX64));
        Assert.Equal(DownloadErrorCodes.InvalidVersion, ex.Code);
    }

    [Fact]
    public void CreatePlan_UnknownOfficialHostUrl_IsUnsupportedMetadata()
    {
        var (version, index) = LoadFixture();
        var client = new DownloadArtifactMetadata { Sha1 = version.Client.Sha1, Size = version.Client.Size, Url = "https://evil.example/client.jar" };

        var ex = Assert.Throws<DownloadException>(() => PlanFor(Copy(version, client: client), index));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }
}
