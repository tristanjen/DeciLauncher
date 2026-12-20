// DownloadRules 纯函数测试：OS / 架构 / version / features 评估与 legacy natives classifier。
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadRulesTests
{
    private static readonly DownloadEnvironment WinX64 = new("windows", "10.0.19045", "x64");
    private static readonly DownloadEnvironment WinX86 = new("windows", "10.0.19045", "x86");
    private static readonly DownloadEnvironment LinuxX64 = new("linux", "6.5.0", "x64");
    private static readonly DownloadEnvironment MacArm64 = new("osx", "14.0", "arm64");

    private static RuleMetadata Rule(string action, string? name = null, string? arch = null, string? version = null, Dictionary<string, bool>? features = null) => new()
    {
        Action = action,
        Os = name is null && arch is null && version is null ? null : new RuleOsMetadata { Name = name, Arch = arch, Version = version },
        Features = features,
    };

    [Fact]
    public void NoRules_DefaultsToAllowed()
    {
        Assert.True(DownloadRules.IsAllowed(null, WinX64));
        Assert.True(DownloadRules.IsAllowed(Array.Empty<RuleMetadata>(), LinuxX64));
    }

    [Fact]
    public void SingleAllowRule_OnlyMatchesItsPlatform()
    {
        var rules = new[] { Rule("allow", "windows") };
        Assert.True(DownloadRules.IsAllowed(rules, WinX64));
        Assert.False(DownloadRules.IsAllowed(rules, LinuxX64));
    }

    [Fact]
    public void LaterMatchingRuleOverridesEarlierResult()
    {
        var allowAllThenDenyWindows = new[] { Rule("allow"), Rule("disallow", "windows") };
        Assert.False(DownloadRules.IsAllowed(allowAllThenDenyWindows, WinX64));
        Assert.True(DownloadRules.IsAllowed(allowAllThenDenyWindows, LinuxX64));

        var denyAllThenAllowWindows = new[] { Rule("disallow"), Rule("allow", "windows") };
        Assert.True(DownloadRules.IsAllowed(denyAllThenAllowWindows, WinX64));
        Assert.False(DownloadRules.IsAllowed(denyAllThenAllowWindows, LinuxX64));
    }

    [Fact]
    public void Features_AllFeaturesAreTreatedAsDisabled()
    {
        var needsDisabledFeature = new[] { Rule("allow", features: new Dictionary<string, bool> { ["has_quick_plays_support"] = false }) };
        Assert.True(DownloadRules.IsAllowed(needsDisabledFeature, WinX64));

        var needsEnabledFeature = new[] { Rule("allow", features: new Dictionary<string, bool> { ["has_quick_plays_support"] = true }) };
        Assert.False(DownloadRules.IsAllowed(needsEnabledFeature, WinX64));

        // 混合：一旦有需要启用的 feature，该规则就不匹配（保持默认 disallow）。
        var mixed = new[] { Rule("allow", features: new Dictionary<string, bool> { ["a"] = false, ["b"] = true }) };
        Assert.False(DownloadRules.IsAllowed(mixed, WinX64));
    }

    [Fact]
    public void OsArch_MatchesOnlyTheCurrentProcessArchitecture()
    {
        var allowX86 = new[] { Rule("allow", arch: "x86") };
        Assert.True(DownloadRules.IsAllowed(allowX86, WinX86));
        Assert.False(DownloadRules.IsAllowed(allowX86, WinX64));

        var allowAmd64 = new[] { Rule("allow", arch: "amd64") };
        Assert.True(DownloadRules.IsAllowed(allowAmd64, WinX64));
        Assert.False(DownloadRules.IsAllowed(allowAmd64, WinX86));
    }

    [Fact]
    public void OsVersion_IsMatchedAsRegex()
    {
        var allowWin10 = new[] { Rule("allow", "windows", version: "^10[.]") };
        Assert.True(DownloadRules.IsAllowed(allowWin10, WinX64));

        var allowWin6 = new[] { Rule("allow", "windows", version: "^6[.]") };
        Assert.False(DownloadRules.IsAllowed(allowWin6, WinX64));
    }

    [Fact]
    public void OsNameAliases_MacosAndWin()
    {
        Assert.True(DownloadRules.OsMatches(new RuleOsMetadata { Name = "macos" }, MacArm64));
        Assert.True(DownloadRules.OsMatches(new RuleOsMetadata { Name = "osx" }, MacArm64));
        Assert.False(DownloadRules.OsMatches(new RuleOsMetadata { Name = "macos" }, WinX64));
        Assert.True(DownloadRules.OsMatches(new RuleOsMetadata { Name = "win" }, WinX64));
    }

    [Fact]
    public void InvalidRuleAction_ThrowsUnsupportedMetadata()
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadRules.IsAllowed(new[] { Rule("maybe") }, WinX64));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData("x86_64", "x64", true)]
    [InlineData("amd64", "x64", true)]
    [InlineData("i386", "x86", true)]
    [InlineData("i686", "x86", true)]
    [InlineData("aarch64", "arm64", true)]
    [InlineData("arm32", "arm", true)]
    [InlineData("x64", "x64", true)]
    [InlineData("x86", "x64", false)]
    [InlineData("arm64", "x64", false)]
    public void ArchMatches_RecognisesAliases(string ruleArch, string envArch, bool expected)
    {
        Assert.Equal(expected, DownloadRules.ArchMatches(ruleArch, envArch));
    }

    private static LibraryMetadata NativeLibrary() => new()
    {
        Name = "org.lwjgl:lwjgl:3.3.3",
        Rules = Array.Empty<RuleMetadata>(),
        Natives = new Dictionary<string, string?>
        {
            ["windows"] = "natives-windows-$" + "{arch}",
            ["linux"] = "natives-linux",
        },
    };

    [Fact]
    public void ResolveNativeClassifier_ReplacesArchPlaceholderFromEnvironment()
    {
        Assert.Equal("natives-windows-64", DownloadRules.ResolveNativeClassifier(NativeLibrary(), WinX64));
        Assert.Equal("natives-windows-32", DownloadRules.ResolveNativeClassifier(NativeLibrary(), WinX86));
        Assert.Equal("natives-linux", DownloadRules.ResolveNativeClassifier(NativeLibrary(), LinuxX64));
    }

    [Fact]
    public void ResolveNativeClassifier_NoMatchingOs_ThrowsUnsupportedMetadata()
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadRules.ResolveNativeClassifier(NativeLibrary(), MacArm64));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }
}
