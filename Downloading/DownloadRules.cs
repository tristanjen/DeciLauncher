// Mojang 库 rules 评估（OS / 架构 / features）以及 legacy natives classifier 选择。
using System.Text.RegularExpressions;

namespace DeciLauncher.Downloading;

internal static class DownloadRules
{
    /// <summary>按顺序评估 rules：初始 disallow；匹配的规则重设结果；无 rules 默认 allow。</summary>
    public static bool IsAllowed(IReadOnlyList<RuleMetadata>? rules, DownloadEnvironment environment)
    {
        if (rules is null || rules.Count == 0) return true;

        var allowed = false;
        foreach (var rule in rules)
        {
            if (rule is null)
                throw DownloadException.UnsupportedMetadata("library rules 含空条目。", "Library rules contain a null entry.");
            if (rule.Action is not ("allow" or "disallow"))
                throw DownloadException.UnsupportedMetadata(
                    $"library rule 的 action 无效：{rule.Action}",
                    $"Library rule has an invalid action: {rule.Action}");
            if (!Matches(rule, environment)) continue;
            allowed = rule.Action == "allow";
        }
        return allowed;
    }

    public static bool Matches(RuleMetadata rule, DownloadEnvironment environment)
    {
        if (rule.Os is not null && !OsMatches(rule.Os, environment)) return false;
        if (rule.Features is not null)
        {
            // 本启动器不启用任何 feature：规则里声明的 feature 都必须为 false 才匹配。
            foreach (var feature in rule.Features)
            {
                if (feature.Value) return false;
            }
        }
        return true;
    }

    public static bool OsMatches(RuleOsMetadata os, DownloadEnvironment environment)
    {
        if (!string.IsNullOrEmpty(os.Name) && !NameEquals(os.Name, environment.OsName)) return false;
        if (!string.IsNullOrEmpty(os.Arch) && !ArchMatches(os.Arch, environment.Arch)) return false;
        if (!string.IsNullOrEmpty(os.Version))
        {
            try
            {
                if (!Regex.IsMatch(environment.OsVersion, os.Version, RegexOptions.None, TimeSpan.FromSeconds(1)))
                    return false;
            }
            catch (ArgumentException ex)
            {
                throw DownloadException.UnsupportedMetadata(
                    $"library rule 的 OS 版本表达式无效：{os.Version}",
                    $"Library rule has an invalid OS version pattern: {os.Version}", ex);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        return true;
    }

    private static bool NameEquals(string ruleName, string envName)
    {
        if (string.Equals(ruleName, envName, StringComparison.OrdinalIgnoreCase)) return true;
        // 常见别名（官方通常使用 windows / osx / linux）
        if (string.Equals(envName, "osx", StringComparison.OrdinalIgnoreCase))
            return string.Equals(ruleName, "macos", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ruleName, "mac", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(envName, "windows", StringComparison.OrdinalIgnoreCase))
            return string.Equals(ruleName, "win", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public static bool ArchMatches(string ruleArch, string envArch)
    {
        var wanted = ruleArch.Trim().ToLowerInvariant();
        var actual = envArch.Trim().ToLowerInvariant();
        if (wanted.Length == 0 || wanted == actual) return true;
        return actual switch
        {
            "x64" => wanted is "x86_64" or "amd64" or "x86-64",
            "x86" => wanted is "i386" or "i686" or "x86-32",
            "arm64" => wanted is "aarch64",
            "arm" => wanted is "arm32",
            _ => false,
        };
    }

    /// <summary>
    /// 取 legacy natives 映射中当前 OS 的 classifier 名（并替换 ${arch}）。
    /// 有 natives 但当前平台无匹配时抛 unsupported-metadata。
    /// </summary>
    public static string ResolveNativeClassifier(LibraryMetadata library, DownloadEnvironment environment)
    {
        if (library.Natives is null) throw new InvalidOperationException("library has no natives map");

        string? template = null;
        foreach (var pair in library.Natives)
        {
            if (string.Equals(pair.Key, environment.OsName, StringComparison.OrdinalIgnoreCase))
            {
                template = pair.Value;
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(template))
            throw DownloadException.UnsupportedMetadata(
                $"该版本的 library {library.Name} 没有适用于当前平台（{environment.OsName}）的原生库。",
                $"Library {library.Name} has no native classifier for the current platform ({environment.OsName}).");

        return template.Replace("${arch}", environment.NativeBitness, StringComparison.Ordinal);
    }
}