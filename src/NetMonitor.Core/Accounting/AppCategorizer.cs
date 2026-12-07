using NetMonitor.Core.Models;

namespace NetMonitor.Core.Accounting;

/// <summary>
/// 把进程判定为"系统组件 / 用户软件 / 未知"，并识别**禁止误操作**的关键系统进程。
/// <para>
/// 判据是纯函数、不碰系统 API，方便单测。顺序：显式系统标志 → 关键进程名 →
/// 系统目录路径 → 已知系统进程名 → 用户目录路径 → 未知。
/// </para>
/// <para>
/// 为什么要有 <see cref="IsCritical"/>：把 svchost.exe / csrss.exe / System 禁网会
/// 直接让机器失去网络甚至无法登录。NetLimiter 等成熟工具会阻止这类操作，
/// 本项目同样在 UI 层禁用，且核心层提供判据供测试。
/// </para>
/// </summary>
public static class AppCategorizer
{
    private static readonly string[] SystemDirectories =
    {
        @"c:\windows\system32\",
        @"c:\windows\syswow64\",
        @"c:\windows\winsxs\",
        @"c:\windows\servicing\",
        @"c:\windows\systemapps\",
        @"c:\windows\system32\drivers\",
    };

    /// <summary>
    /// 这些进程一旦被禁网，会导致系统断网、无法登录或安全软件失效。
    /// 用文件名（小写）匹配，不看路径，因为 svchost 等只存在于系统目录。
    /// </summary>
    private static readonly HashSet<string> CriticalSystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "registry", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "svchost", "lsaiso", "fontdrvhost", "dwm", "sihost", "ctfmon",
        "searchindexer", "searchhost", "audiodg", "idle", "interrupts",
    };

    /// <summary>常见于系统目录但本身是普通工具，不划为"关键"。</summary>
    private static readonly HashSet<string> KnownSystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "taskhostw", "runtimebroker", "shellexperiencehost",
        "startmenuexperiencehost", "applicationframehost", "textinputhost",
        "spoolsv", "wuauclt", "tiworker", "trustedinstaller", "msiexec",
        "conhost", "openwith", "dllhost",
    };

    private static readonly string[] UserDirectories =
    {
        @"c:\program files\",
        @"c:\program files (x86)\",
        @"c:\users\",
    };

    /// <summary>
    /// 判定分类。
    /// </summary>
    /// <param name="name">进程名（可带 .exe）。</param>
    /// <param name="imagePath">镜像完整路径，允许为 null。</param>
    /// <param name="isSystem">采集端给出的系统进程标志（进程令牌判定）。</param>
    public static AppCategory Categorize(string? name, string? imagePath, bool isSystem)
    {
        string normalizedName = NormalizeName(name);
        string path = NormalizePath(imagePath);

        // 1) 关键系统进程优先：即使采集端没标 IsSystem，也不能当普通软件处理。
        if (CriticalSystemNames.Contains(normalizedName))
        {
            return AppCategory.System;
        }

        // 2) 采集端明确标记（进程令牌/会话 0 等）。
        if (isSystem)
        {
            return AppCategory.System;
        }

        // 3) 位于系统目录。
        if (SystemDirectories.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return AppCategory.System;
        }

        // 4) 已知系统进程名。
        if (KnownSystemNames.Contains(normalizedName))
        {
            return AppCategory.System;
        }

        // 5) 位于用户软件目录。
        if (UserDirectories.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return AppCategory.User;
        }

        return AppCategory.Unknown;
    }

    /// <summary>
    /// 是否禁止施加联网控制。关键系统进程一律禁止，UI 会把它们置灰并给出原因。
    /// </summary>
    public static bool IsCritical(string? name, string? imagePath)
    {
        string normalizedName = NormalizeName(name);
        if (CriticalSystemNames.Contains(normalizedName))
        {
            return true;
        }

        // System / Registry 等伪进程没有 ImagePath，名字本身就足够判定。
        string path = NormalizePath(imagePath);
        return path.Length == 0 && normalizedName.Length > 0
               && CriticalSystemNames.Contains(normalizedName);
    }

    /// <summary>分类的中文展示名。</summary>
    public static string ToText(AppCategory category) => category switch
    {
        AppCategory.System => "系统组件",
        AppCategory.User => "个人软件",
        _ => "未知",
    };

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string value = name.Trim();
        if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^4];
        }

        return value.ToLowerInvariant();
    }

    private static string NormalizePath(string? imagePath)
        => string.IsNullOrWhiteSpace(imagePath)
            ? string.Empty
            : imagePath.Trim().Replace('/', '\\').ToLowerInvariant();
}
