using System.IO;

namespace NetMonitor.App.Services;

/// <summary>
/// 本地数据目录。需求要求"全部数据保存在本地、不需要账号"，所以统一放在
/// <c>%LOCALAPPDATA%\NetMonitor\</c>（用户级，不污染 Program Files，也不需要额外提权写权限）。
/// </summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetMonitor");

    public static string LogsDirectory => Path.Combine(Root, "logs");

    /// <summary>第三阶段 SQLite 数据库会放这里。</summary>
    public static string DataDirectory => Path.Combine(Root, "data");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(DataDirectory);
    }
}
