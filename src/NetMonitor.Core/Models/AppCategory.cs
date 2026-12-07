namespace NetMonitor.Core.Models;

/// <summary>
/// 应用分类。成熟的网络管理工具（NetLimiter / GlassWire）都先把进程按
/// "系统组件 / 用户软件"分开，避免用户误伤系统关键进程导致断网或蓝屏。
/// </summary>
public enum AppCategory
{
    /// <summary>无法判断（路径为空或不符合任何已知模式）。</summary>
    Unknown,

    /// <summary>Windows 系统组件或驱动。</summary>
    System,

    /// <summary>用户安装的软件（前台个人程序）。</summary>
    User,
}

/// <summary>网络方向，用于方向级限速与规则启停。</summary>
public enum NetworkDirection
{
    Outbound,
    Inbound,
}

/// <summary>单条批量操作的结果。批量必须逐条报告，不允许静默跳过。</summary>
public sealed record ControlResult(string AppPath, bool Success, string Message)
{
    public static ControlResult Ok(string appPath, string message = "已生效") => new(appPath, true, message);

    public static ControlResult Fail(string appPath, string message) => new(appPath, false, message);
}
