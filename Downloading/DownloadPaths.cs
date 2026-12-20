// 默认游戏目录解析与下载目标路径安全校验。
namespace DeciLauncher.Downloading;

internal static class DownloadPaths
{
    /// <summary>
    /// 与既有 scan-games 一致的默认游戏目录：可执行文件旁 .minecraft 已存在时优先；
    /// macOS 无便携目录时用 ~/.decilc/.minecraft；其余平台仍用便携路径。
    /// </summary>
    public static string DefaultGameDirectory()
    {
        var portable = Path.Combine(AppContext.BaseDirectory, ".minecraft");
        if (Directory.Exists(portable)) return portable;
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".decilc", ".minecraft");
        return portable;
    }

    /// <summary>把请求里的 path（可为空）解析为规范绝对路径；不创建任何东西。</summary>
    public static string ResolveGameDirectory(string? requestedPath)
    {
        var raw = string.IsNullOrWhiteSpace(requestedPath) ? DefaultGameDirectory() : requestedPath.Trim();
        try
        {
            if (raw.IndexOf('\0') >= 0)
                throw new DownloadException(DownloadErrorCodes.InvalidPath, "游戏目录路径无效。", "The game directory path is invalid.");
            var full = Path.GetFullPath(raw);
            full = Path.TrimEndingDirectorySeparator(full);
            if (full.Length == 0)
                throw new DownloadException(DownloadErrorCodes.InvalidPath, "游戏目录路径无效。", "The game directory path is invalid.");
            if (File.Exists(full))
                throw new DownloadException(DownloadErrorCodes.InvalidPath, "游戏目录路径指向一个文件。", "The game directory path points to a file.");
            return full;
        }
        catch (DownloadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DownloadException(DownloadErrorCodes.InvalidPath,
                $"游戏目录路径无效：{requestedPath}", $"Invalid game directory path: {requestedPath}", ex);
        }
    }

    public static bool IsValidVersionId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128) return false;
        if (id is "." or "..") return false;
        if (id.StartsWith('.') || id.EndsWith('.') || id.EndsWith(' ')) return false;
        foreach (var ch in id)
        {
            if (char.IsWhiteSpace(ch) || ch < 0x20) return false;
            if (ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') return false;
        }
        return true;
    }

    /// <summary>校验单段文件名（assetIndex.id、logging file.id 等），拒绝分隔符与逃逸。</summary>
    public static string ValidateFileName(string? value, string label)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 200 || !IsSafeSegment(value))
            throw DownloadException.UnsupportedMetadata(
                $"元数据中的 {label} 不是安全的文件名：{value}",
                $"Metadata {label} is not a safe file name: {value}");
        return value;
    }

    /// <summary>
    /// 校验并规范元数据给出的相对目标路径（统一为 '/' 分隔）。
    /// 拒绝绝对路径、盘符、'..'、'.'、空段及 Windows 非法字符。
    /// </summary>
    public static string ValidateRelativePath(string? path, string label = "下载目标")
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
            throw DownloadException.UnsupportedMetadata(
                $"元数据中的 {label} 路径为空或过长。",
                $"Metadata {label} path is empty or too long.");
        if (path[0] is '/' or '\\' || path.Contains(':'))
            throw DownloadException.UnsupportedMetadata(
                $"元数据中的 {label} 路径不允许为绝对路径：{path}",
                $"Metadata {label} path must be relative: {path}");

        var parts = path.Split('/', '\\');
        var cleaned = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || !IsSafeSegment(part))
                throw DownloadException.UnsupportedMetadata(
                    $"元数据中的 {label} 路径包含非法段：{path}",
                    $"Metadata {label} path contains an unsafe segment: {path}");
            cleaned.Add(part);
        }
        return string.Join('/', cleaned);
    }

    /// <summary>把已校验的相对路径解析到 root 下，并再次确认没有逃出 root。</summary>
    public static string ResolveUnderRoot(string root, string relativePath)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var relative = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(rootFull, relative));
        var prefix = Path.EndsInDirectorySeparator(rootFull) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison))
            throw DownloadException.UnsupportedMetadata(
                $"下载目标路径逃出了游戏目录：{relativePath}",
                $"Download target escapes the game directory: {relativePath}");
        return full;
    }

    private static bool IsSafeSegment(string segment)
    {
        if (segment.Length == 0 || segment.Length > 200) return false;
        if (segment is "." or "..") return false;
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
        foreach (var ch in segment)
        {
            if (ch < 0x20) return false;
            if (ch is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '/' or '\\') return false;
        }
        // Windows 保留设备名：大小写不敏感，带扩展名也仍然保留（CON.txt 等）。跨平台统一拒绝。
        var dot = segment.IndexOf('.');
        var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ');
        if (ReservedDeviceNames.Contains(stem)) return false;
        return true;
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };
}
