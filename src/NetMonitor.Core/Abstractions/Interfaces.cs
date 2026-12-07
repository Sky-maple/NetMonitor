using NetMonitor.Core.Models;

namespace NetMonitor.Core.Abstractions;

/// <summary>可替换的时间源，单元测试用假时钟注入。</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>默认时钟。</summary>
public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>
/// 网卡层（L1）读取器。返回的是"累计字节计数器"的原始值，速率由调用方差分计算。
/// 这样读取器本身无状态，可测试、可替换。
/// </summary>
public interface IAdapterCounterReader
{
    IReadOnlyList<AdapterCounterSample> Read();
}

/// <summary>连接层（L3）读取器。返回当前所有 TCP/UDP 连接的一次性快照。</summary>
public interface IConnectionReader
{
    IReadOnlyList<ConnectionInfo> Read();
}

/// <summary>
/// 系统进程扫描器。只负责"当前有哪些 PID"，身份解析交给 <see cref="IProcessResolver"/>。
/// 分离的原因：枚举 PID 与解析身份是两个不同代价的操作，扫描频率可以更低。
/// </summary>
public interface IProcessScanner
{
    IReadOnlyList<int> EnumeratePids();
}

/// <summary>
/// PID → 进程实例身份的解析器。实现必须自己承担缓存与 PID 复用防护。
/// </summary>
public interface IProcessResolver
{
    /// <summary>
    /// 按已确认的身份解析。实现需校验缓存的创建时间与 <paramref name="key"/> 是否一致：
    /// 不一致说明 PID 被复用，必须重新解析，不能把新进程的数据挂到旧进程上。
    /// </summary>
    ProcessIdentity? Resolve(in ProcessKey key);

    /// <summary>按 PID 解析（连接表只给 PID）。不存在或无权访问时返回 null。</summary>
    ProcessIdentity? Resolve(int pid);

    /// <summary>丢弃某个 PID 的缓存（进程退出时调用）。</summary>
    void Invalidate(int pid);

    /// <summary>
    /// 周期性重校验：把缓存与当前进程表对齐。
    /// 这是 PID 复用的<b>兜底</b>防线——推送式的进程退出事件可能因为权限或事件丢失而缺席，
    /// 靠这一步保证复用最多在一个扫描周期内被发现并纠正。
    /// </summary>
    void Revalidate(IReadOnlyList<int> livePids);

    /// <summary>
    /// 取软件名称（exe 的文件描述，例如 chrome.exe → "Google Chrome"）。
    /// 按路径缓存，首次调用可能触发一次磁盘读取，因此 <b>不要</b>在 ETW 回调线程上调用。
    /// </summary>
    string? GetDescription(string? imagePath);
}

/// <summary>
/// 进程生命周期接收端。ETW 的 Kernel-Process 事件推过来，用来即时失效 PID 缓存，
/// 把"PID 复用"的误归属窗口从数秒压缩到毫秒级。
/// </summary>
public interface IProcessLifecycleSink
{
    void OnProcessStarted(int pid);

    void OnProcessStopped(int pid);
}

/// <summary>采集层的健康状态，用于向 UI 暴露降级原因而不是静默给 0。</summary>
public interface ICaptureHealth
{
    bool ProcessLevelAvailable { get; }

    string? DegradedReason { get; }

    long DroppedEvents { get; }
}

/// <summary>
/// 快照来源。第一阶段由进程内的 <c>MonitorCoordinator</c> 实现；
/// 第四阶段迁到 Windows Service 时，换成命名管道客户端实现即可，UI 代码不用改。
/// </summary>
public interface ISnapshotSource : IAsyncDisposable
{
    event EventHandler<MonitorSnapshot>? SnapshotReady;

    MonitorSnapshot? Latest { get; }

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();
}
