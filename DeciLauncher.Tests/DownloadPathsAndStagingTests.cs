// DownloadPaths / GameDownloadStaging 单元测试：默认路径语义、版本 id、相对路径逃逸、暂存清理。
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadPathsAndStagingTests
{
    private static string P(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public void ResolveGameDirectory_EmptyWhitespaceOrNull_UsesDefault()
    {
        var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DownloadPaths.DefaultGameDirectory()));
        Assert.Equal(expected, DownloadPaths.ResolveGameDirectory(null));
        Assert.Equal(expected, DownloadPaths.ResolveGameDirectory(""));
        Assert.Equal(expected, DownloadPaths.ResolveGameDirectory("   "));
        Assert.True(Path.IsPathFullyQualified(expected));
        Assert.Equal(".minecraft", Path.GetFileName(expected));
    }

    [Fact]
    public void ResolveGameDirectory_NonEmpty_TrimsAndNormalizes_WithoutCreating()
    {
        using var tmp = new TempGameRoot();
        var raw = "  " + tmp.GameDir + Path.DirectorySeparatorChar + "  ";

        var resolved = DownloadPaths.ResolveGameDirectory(raw);

        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tmp.GameDir)), resolved);
        Assert.True(Path.IsPathFullyQualified(resolved));
        Assert.False(Directory.Exists(tmp.GameDir), "resolving must not create the directory");
    }

    [Fact]
    public void ResolveGameDirectory_RelativePath_IsMadeAbsolute()
    {
        using var tmp = new TempGameRoot();
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, tmp.GameDir);
        if (Path.IsPathRooted(relative)) return; // 不同盘符时无法用相对路径表达，跳过
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tmp.GameDir)), DownloadPaths.ResolveGameDirectory(relative));
    }

    [Fact]
    public async Task ResolveGameDirectory_PathPointingAtFile_ThrowsInvalidPath()
    {
        using var tmp = new TempGameRoot();
        var file = Path.Combine(tmp.Root, "a-file.txt");
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);

        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ResolveGameDirectory(file));

        Assert.Equal(DownloadErrorCodes.InvalidPath, ex.Code);
        Assert.False(string.IsNullOrWhiteSpace(ex.LocalizedMessage));
    }

    [Fact]
    public void ResolveGameDirectory_EmbeddedNul_ThrowsInvalidPath()
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ResolveGameDirectory("bad\0path"));
        Assert.Equal(DownloadErrorCodes.InvalidPath, ex.Code);
    }

    [Theory]
    [InlineData("1.20.4")]
    [InlineData("24w03a")]
    [InlineData("1.20.4-pre1")]
    [InlineData("1.20.4-rc1")]
    [InlineData("a")]
    public void IsValidVersionId_Accepts(string id) => Assert.True(DownloadPaths.IsValidVersionId(id));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a b")]
    [InlineData(" lead")]
    [InlineData("trail ")]
    [InlineData("a\tb")]
    [InlineData("a.")]
    [InlineData(".hidden")]
    public void IsValidVersionId_Rejects(string? id) => Assert.False(DownloadPaths.IsValidVersionId(id));

    [Fact]
    public void IsValidVersionId_RejectsOverlong()
    {
        Assert.True(DownloadPaths.IsValidVersionId(new string('a', 128)));
        Assert.False(DownloadPaths.IsValidVersionId(new string('a', 129)));
    }

    [Theory]
    [InlineData("libraries/a/b.jar", "libraries/a/b.jar")]
    [InlineData("libraries\\a\\b.jar", "libraries/a/b.jar")]
    [InlineData("a", "a")]
    [InlineData("assets/indexes/5.json", "assets/indexes/5.json")]
    public void ValidateRelativePath_NormalizesSeparators(string input, string expected) =>
        Assert.Equal(expected, DownloadPaths.ValidateRelativePath(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/abs/path")]
    [InlineData("\\abs\\path")]
    [InlineData("C:/windows/x")]
    [InlineData("a/../b")]
    [InlineData("a\\..\\b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("/")]
    [InlineData("a:b")]
    [InlineData("a./b")]
    [InlineData("a /b")]
    public void ValidateRelativePath_RejectsUnsafe(string? path)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateRelativePath(path));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void ValidateRelativePath_RejectsOverlongAndLongSegments()
    {
        var longPath = string.Join('/', Enumerable.Repeat("a", 513)); // 1025 字符
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateRelativePath(longPath));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);

        ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateRelativePath("dir/" + new string('a', 201)));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("client-1.12.xml")]
    [InlineData("job-abc_123")]
    public void ValidateFileName_Accepts(string value) =>
        Assert.Equal(value, DownloadPaths.ValidateFileName(value, "id"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\"b")]
    [InlineData("trail ")]
    [InlineData("trail.")]
    public void ValidateFileName_RejectsUnsafe(string? value)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateFileName(value, "id"));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void ValidateFileName_RejectsOverlong()
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateFileName(new string('a', 201), "id"));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("Con.txt")]
    [InlineData("PRN")]
    [InlineData("aux.json")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("com9.jar")]
    [InlineData("LPT1")]
    [InlineData("lpt9.log")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    public void ValidateFileName_RejectsWindowsReservedDeviceNames(string value)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateFileName(value, "id"));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData("assets/CON/foo.txt")]
    [InlineData("libraries/com1/1.0/com1-1.0.jar")]
    [InlineData("assets/aux.json")]
    public void ValidateRelativePath_RejectsWindowsReservedDeviceNames(string path)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ValidateRelativePath(path));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData("CONSOLE")]
    [InlineData("console.json")]
    [InlineData("COM10")]
    [InlineData("lpt0")]
    [InlineData("auxiliary")]
    public void ValidateFileName_AllowsOrdinaryNamesThatOnlyShareReservedPrefix(string value) =>
        Assert.Equal(value, DownloadPaths.ValidateFileName(value, "id"));

    [Fact]
    public void ResolveUnderRoot_JoinsInsideRoot()
    {
        using var tmp = new TempGameRoot();
        var expected = Path.GetFullPath(Path.Combine(tmp.GameDir, "libraries", "a", "b.jar"));

        Assert.Equal(expected, DownloadPaths.ResolveUnderRoot(tmp.GameDir, "libraries/a/b.jar"));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("libraries/../../outside.txt")]
    [InlineData("a/../../../outside.txt")]
    [InlineData("../game2/file.txt")]
    public void ResolveUnderRoot_RejectsEscapes(string relative)
    {
        using var tmp = new TempGameRoot();

        var ex = Assert.Throws<DownloadException>(() => DownloadPaths.ResolveUnderRoot(tmp.GameDir, relative));

        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }
}

public class GameDownloadStagingTests
{
    private static string P(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public void Create_BuildsJobSubdirectoriesInsideGameRoot()
    {
        using var tmp = new TempGameRoot();
        var staging = GameDownloadStaging.Create(tmp.GameDir, "job-1");
        try
        {
            Assert.Equal(P(tmp.GameDir, ".decilauncher-downloads/job-1"), staging.JobDirectory);
            Assert.Equal(Path.Combine(staging.JobDirectory, "parts"), staging.PartsDirectory);
            Assert.Equal(Path.Combine(staging.JobDirectory, "version"), staging.VersionDirectory);
            Assert.True(Directory.Exists(staging.PartsDirectory));
            Assert.True(Directory.Exists(staging.VersionDirectory));
            Assert.Equal(Path.Combine(staging.PartsDirectory, "0.part"), staging.PartPath(0));
            Assert.Equal(Path.Combine(staging.PartsDirectory, "12.part"), staging.PartPath(12));
            Assert.StartsWith(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(tmp.GameDir)) + Path.DirectorySeparatorChar,
                staging.JobDirectory,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.DirectorySeparatorChar, staging.PartPath(3)[staging.PartsDirectory.Length]);
        }
        finally
        {
            staging.Dispose();
        }

        Assert.False(Directory.Exists(staging.JobDirectory));
        Assert.False(Directory.Exists(P(tmp.GameDir, GameDownloadStaging.DirectoryName)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void Create_RejectsUnsafeJobId(string jobId)
    {
        using var tmp = new TempGameRoot();

        var ex = Assert.Throws<DownloadException>(() => GameDownloadStaging.Create(tmp.GameDir, jobId));

        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
        Assert.False(Directory.Exists(tmp.GameDir));
    }

    [Fact]
    public async Task CleanupLeftovers_RemovesAllTaskDirsButKeepsUnrelatedFiles()
    {
        using var tmp = new TempGameRoot();
        Directory.CreateDirectory(tmp.GameDir);
        var stagingRoot = P(tmp.GameDir, ".decilauncher-downloads");
        Directory.CreateDirectory(P(stagingRoot, "job-a/parts"));
        await File.WriteAllTextAsync(P(stagingRoot, "job-a/parts/0.part"), "x", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(P(stagingRoot, "job-b"));
        await File.WriteAllTextAsync(P(stagingRoot, "job-b/file"), "y", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(P(stagingRoot, "stray.txt"), "z", TestContext.Current.CancellationToken);
        var keep = P(tmp.GameDir, "keep.txt");
        await File.WriteAllTextAsync(keep, "keep", TestContext.Current.CancellationToken);

        GameDownloadStaging.CleanupLeftovers(tmp.GameDir);

        Assert.False(Directory.Exists(stagingRoot));
        Assert.True(File.Exists(keep));
        Assert.Equal("keep", File.ReadAllText(keep));
    }

    [Fact]
    public void CleanupLeftovers_IsNoOpWhenAbsent()
    {
        using var tmp = new TempGameRoot();

        GameDownloadStaging.CleanupLeftovers(tmp.GameDir);

        Assert.False(Directory.Exists(tmp.GameDir));
    }

    [Fact]
    public async Task Dispose_RemovesOnlyOwnJob_AndKeepsOtherJob()
    {
        using var tmp = new TempGameRoot();
        var first = GameDownloadStaging.Create(tmp.GameDir, "job-a");
        var second = GameDownloadStaging.Create(tmp.GameDir, "job-b");
        await File.WriteAllTextAsync(Path.Combine(second.PartsDirectory, "x.part"), "other", TestContext.Current.CancellationToken);

        first.Dispose();

        Assert.False(Directory.Exists(first.JobDirectory));
        Assert.True(File.Exists(Path.Combine(second.PartsDirectory, "x.part")));
        Assert.True(Directory.Exists(Path.GetDirectoryName(first.JobDirectory)!));
        second.Dispose();
        Assert.False(Directory.Exists(Path.GetDirectoryName(first.JobDirectory)!));
    }
}
