// DownloadUrlResolver 纯函数测试：官方→BMCL 映射、白名单校验、候选顺序与粘性。
using DeciLauncher.Downloading;

namespace DeciLauncher.Tests;

public class DownloadUrlResolverTests
{
    [Theory]
    [InlineData("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json")]
    [InlineData("https://launchermeta.mojang.com/mc/game/version_manifest.json", "https://bmclapi2.bangbang93.com/mc/game/version_manifest.json")]
    [InlineData("https://launcher.mojang.com/v1/objects/abc/client.jar", "https://bmclapi2.bangbang93.com/v1/objects/abc/client.jar")]
    [InlineData("https://piston-data.mojang.com/v1/objects/0123456789abcdef/client.jar", "https://bmclapi2.bangbang93.com/v1/objects/0123456789abcdef/client.jar")]
    [InlineData("https://resources.download.minecraft.net/ab/abcdef", "https://bmclapi2.bangbang93.com/assets/ab/abcdef")]
    [InlineData("https://libraries.minecraft.net/com/example/foo/1.0/foo-1.0.jar", "https://bmclapi2.bangbang93.com/maven/com/example/foo/1.0/foo-1.0.jar")]
    public void ToMirror_MapsEveryOfficialHostShape(string official, string expected)
    {
        var mapped = DownloadUrlResolver.ToMirror(new Uri(official));
        Assert.Equal(expected, mapped.AbsoluteUri);
    }

    [Fact]
    public void ToMirror_PreservesQueryString()
    {
        var official = new Uri("https://piston-data.mojang.com/v1/objects/abc/client.jar?foo=1&bar=baz");
        var mapped = DownloadUrlResolver.ToMirror(official);
        Assert.Equal("https://bmclapi2.bangbang93.com/v1/objects/abc/client.jar?foo=1&bar=baz", mapped.AbsoluteUri);
    }

    [Fact]
    public void ToMirror_BmclUrlIsReturnedUnchanged_NoDoubleRewrite()
    {
        var bmcl = new Uri("https://bmclapi2.bangbang93.com/assets/ab/abcdef");
        Assert.Equal(bmcl, DownloadUrlResolver.ToMirror(bmcl));
        Assert.Equal("https://bmclapi2.bangbang93.com/assets/ab/abcdef", DownloadUrlResolver.ToMirror(bmcl).AbsoluteUri);
    }

    [Theory]
    [InlineData("http://piston-meta.mojang.com/mc/game/version_manifest_v2.json")]
    [InlineData("https://evil.example.com/mc/game/version_manifest_v2.json")]
    [InlineData("https://piston-meta.mojang.com:8443/x")]
    [InlineData("https://user:pass@piston-meta.mojang.com/x")]
    [InlineData("https://piston-meta.mojang.com/x#fragment")]
    public void Validate_RejectsNonHttpsUnknownHostPortUserInfoAndFragment(string text)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadUrlResolver.Validate(new Uri(text)));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void Validate_NullRejected()
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadUrlResolver.Validate(null));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("https://unknown.example/x")]
    public void Parse_RejectsInvalidMetadataUrls(string? text)
    {
        var ex = Assert.Throws<DownloadException>(() => DownloadUrlResolver.Parse(text));
        Assert.Equal(DownloadErrorCodes.UnsupportedMetadata, ex.Code);
    }

    [Fact]
    public void OriginOf_DistinguishesOfficialAndMirror()
    {
        Assert.Equal(DownloadOrigin.Official, DownloadUrlResolver.OriginOf(new Uri(DownloadUrlResolver.ManifestUrl)));
        Assert.Equal(DownloadOrigin.Mirror, DownloadUrlResolver.OriginOf(DownloadUrlResolver.ToMirror(new Uri(DownloadUrlResolver.ManifestUrl))));
    }

    [Fact]
    public void BuildCandidates_MirrorMode_BmclThenOfficial()
    {
        var official = new Uri(DownloadUrlResolver.ManifestUrl);
        var mirror = DownloadUrlResolver.ToMirror(official);
        var list = DownloadUrlResolver.BuildCandidates(official, DownloadSourceKind.Mirror, null);

        Assert.Equal(2, list.Count);
        Assert.Equal(DownloadOrigin.Mirror, list[0].Origin);
        Assert.Equal(mirror, list[0].Url);
        Assert.Equal(DownloadOrigin.Official, list[1].Origin);
        Assert.Equal(official, list[1].Url);
    }

    [Fact]
    public void BuildCandidates_OfficialFirstMode_OfficialThenBmcl()
    {
        var official = new Uri(DownloadUrlResolver.ManifestUrl);
        var list = DownloadUrlResolver.BuildCandidates(official, DownloadSourceKind.OfficialFirst, null);

        Assert.Equal(2, list.Count);
        Assert.Equal(DownloadOrigin.Official, list[0].Origin);
        Assert.Equal(official, list[0].Url);
        Assert.Equal(DownloadOrigin.Mirror, list[1].Origin);
        Assert.Equal(DownloadUrlResolver.ToMirror(official), list[1].Url);
    }

    [Fact]
    public void BuildCandidates_OfficialOnly_NeverIncludesMirror()
    {
        var official = new Uri(DownloadUrlResolver.ManifestUrl);
        var list = DownloadUrlResolver.BuildCandidates(official, DownloadSourceKind.Official, null);
        Assert.Single(list);
        Assert.Equal(DownloadOrigin.Official, list[0].Origin);
        Assert.Equal(official, list[0].Url);

        // sticky 也不能让 official 模式去试镜像
        var sticky = DownloadUrlResolver.BuildCandidates(official, DownloadSourceKind.Official, DownloadOrigin.Mirror);
        Assert.Single(sticky);
        Assert.Equal(DownloadOrigin.Official, sticky[0].Origin);
    }

    [Fact]
    public void BuildCandidates_StickySuccessReordersButKeepsOtherCandidate()
    {
        var official = new Uri(DownloadUrlResolver.ManifestUrl);

        var stickyMirror = DownloadUrlResolver.BuildCandidates(official, DownloadSourceKind.OfficialFirst, DownloadOrigin.Mirror);
        Assert.Equal(DownloadOrigin.Mirror, stickyMirror[0].Origin);
        Assert.Equal(DownloadOrigin.Official, stickyMirror[1].Origin);

        var stickyOfficial = DownloadUrlResolver.BuildCandidates(official, DownloadSourceKind.Mirror, DownloadOrigin.Official);
        Assert.Equal(DownloadOrigin.Official, stickyOfficial[0].Origin);
        Assert.Equal(DownloadOrigin.Mirror, stickyOfficial[1].Origin);
    }

    [Fact]
    public void BuildCandidates_BmclInputIsNeverRewrittenAgain()
    {
        var bmcl = new Uri("https://bmclapi2.bangbang93.com/maven/com/example/foo/1.0/foo-1.0.jar");
        foreach (var source in new[] { DownloadSourceKind.Mirror, DownloadSourceKind.OfficialFirst, DownloadSourceKind.Official })
        {
            var list = DownloadUrlResolver.BuildCandidates(bmcl, source, DownloadOrigin.Official);
            Assert.Single(list);
            Assert.Equal(DownloadOrigin.Mirror, list[0].Origin);
            Assert.Equal(bmcl, list[0].Url);
            Assert.Equal("https://bmclapi2.bangbang93.com/maven/com/example/foo/1.0/foo-1.0.jar", list[0].Url.AbsoluteUri);
        }
    }

    [Fact]
    public void BuildCandidates_UsesRewrittenUrlsForResourcesAndLibraries()
    {
        var hash = new string('a', 40);
        var asset = DownloadUrlResolver.AssetObjectUrl(hash);
        Assert.Equal("https://resources.download.minecraft.net/aa/" + hash, asset.AbsoluteUri);

        var assetCandidates = DownloadUrlResolver.BuildCandidates(asset, DownloadSourceKind.Mirror, null);
        Assert.Equal("https://bmclapi2.bangbang93.com/assets/aa/" + hash, assetCandidates[0].Url.AbsoluteUri);
        Assert.Equal("https://resources.download.minecraft.net/aa/" + hash, assetCandidates[1].Url.AbsoluteUri);

        var lib = DownloadUrlResolver.LibraryUrl("com/example/foo/1.0/foo-1.0.jar");
        Assert.Equal("https://libraries.minecraft.net/com/example/foo/1.0/foo-1.0.jar", lib.AbsoluteUri);
        var libCandidates = DownloadUrlResolver.BuildCandidates(lib, DownloadSourceKind.Mirror, null);
        Assert.Equal("https://bmclapi2.bangbang93.com/maven/com/example/foo/1.0/foo-1.0.jar", libCandidates[0].Url.AbsoluteUri);
    }
}
