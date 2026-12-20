// 生产 HttpMessageHandler 工厂：禁止自动重定向（3xx 按该候选失败处理，回退仍只在允许的来源内），TLS 用系统默认校验。
using System.Net;

namespace DeciLauncher.Downloading;

internal static class DownloadHttpHandler
{
    public static SocketsHttpHandler Create() => new()
    {
        AutomaticDecompression = DecompressionMethods.None,
        AllowAutoRedirect = false,
    };
}
