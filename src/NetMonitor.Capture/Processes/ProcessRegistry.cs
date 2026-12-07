using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using NetMonitor.Capture.Native;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Processes;

/// <summary>
/// PID → 进程实例身份的解析与缓存。
/// <para>
/// 三条路径（见设计文档 §4.2）：
/// 1) 缓存命中——热路径，纯字典查询，零系统调用；
/// 2) 惰性解析——只有新 PID 才 OpenProcess + GetProcessTimes + QueryFullProcessImageName；
/// 3) 周期重校验——<see cref="Revalidate"/> 把缓存和进程表对齐，兜住 PID 复用。
/// </para>
/// </summary>
public sealed class ProcessRegistry : IProcessResolver, IProcessLifecycleSink
{
    private static readonly string SystemRoot =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows) is { Length: > 0 } root ? root : @"C:\Windows";

    private static readonly string System32Directory = Path.Combine(SystemRoot, "System32");

    private static readonly string SysWow64Directory = Path.Combine(SystemRoot, "SysWOW64");

    private readonly ConcurrentDictionary<int, ProcessIdentity> _byPid = new();
    private readonly ConcurrentDictionary<string, string?> _descriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<ProcessRegistry> _logger;

    public ProcessRegistry(ILogger<ProcessRegistry> logger)
    {
        _logger = logger;
    }

    public ProcessIdentity? Resolve(int pid)
    {
        if (_byPid.TryGetValue(pid, out ProcessIdentity? cached))
        {
            return cached;
        }

        return Refresh(pid);
    }

    public ProcessIdentity? Resolve(in ProcessKey key)
    {
        if (_byPid.TryGetValue(key.Pid, out ProcessIdentity? cached))
        {
            // 创建时间一致 = 同一个进程实例；低置信度条目没有创建时间可比，只能按 PID 认。
            if (key.IsLowConfidence || cached.Key.CreationTimeUtcTicks == key.CreationTimeUtcTicks)
            {
                return cached;
            }

            // 不一致 → 这个 PID 已经被别的进程复用了。缓存不可信，丢弃后重解析。
        }

        ProcessIdentity? refreshed = Refresh(key.Pid);

        // 重解析出来的是"新"进程，不能拿去给"旧"进程的累计值命名，
        // 否则会出现"已退出的 A.exe 显示成 B.exe"。此时返回 null，让上层用历史名称兜底。
        if (refreshed is not null
            && !key.IsLowConfidence
            && refreshed.Key.CreationTimeUtcTicks != key.CreationTimeUtcTicks)
        {
            return null;
        }

        return refreshed;
    }

    public void Invalidate(int pid) => _byPid.TryRemove(pid, out _);

    public void OnProcessStarted(int pid) => _byPid.TryRemove(pid, out _);

    public void OnProcessStopped(int pid) => _byPid.TryRemove(pid, out _);

    public void Revalidate(IReadOnlyList<int> livePids)
    {
        var live = new HashSet<int>(livePids);

        // (1) 已不在进程表里的条目直接淘汰
        foreach (int pid in _byPid.Keys)
        {
            if (!live.Contains(pid))
            {
                _byPid.TryRemove(pid, out _);
            }
        }

        // (2) 存活 PID 逐个核对创建时间。只有不一致（复用）时才去查镜像路径，
        //     这样稳态下每轮只做 OpenProcess + GetProcessTimes 两个便宜调用。
        foreach (int pid in live)
        {
            if (pid <= 0)
            {
                continue;
            }

            IntPtr handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (!NativeMethods.GetProcessTimes(handle, out long creationTicks, out _, out _, out _))
                {
                    continue;
                }

                if (_byPid.TryGetValue(pid, out ProcessIdentity? cached)
                    && creationTicks != 0
                    && cached.Key.CreationTimeUtcTicks == creationTicks)
                {
                    continue;
                }

                ProcessIdentity? identity = BuildIdentity(handle, pid, creationTicks);
                if (identity is not null)
                {
                    _byPid[pid] = identity;
                    _logger.LogDebug("PID {Pid} 身份已更新（创建时间 {Ticks}），处理了 PID 复用", pid, creationTicks);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "重校验 PID {Pid} 失败", pid);
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }
    }

    public string? GetDescription(string? imagePath)
    {
        if (string.IsNullOrEmpty(imagePath))
        {
            return null;
        }

        if (_descriptions.TryGetValue(imagePath, out string? cached))
        {
            return cached;
        }

        string? description = null;

        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(imagePath);

            if (!string.IsNullOrWhiteSpace(info.FileDescription))
            {
                description = info.FileDescription.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(info.ProductName))
            {
                description = info.ProductName.Trim();
            }
        }
        catch (Exception ex)
        {
            // 文件被占用/无权限/损坏都很常见，不是错误，只是拿不到友好名。
            _logger.LogDebug(ex, "读取 {Path} 的版本信息失败", imagePath);
        }

        _descriptions[imagePath] = description;
        return description;
    }

    private ProcessIdentity? Refresh(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        IntPtr handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, pid);

        if (handle == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();

            if (error == 5)
            {
                // 拒绝访问：受保护进程（PPL）或更高完整性级别。缓存里已有就沿用，
                // 没有就建一个低置信度条目——总比让它的流量凭空消失好。
                if (_byPid.TryGetValue(pid, out ProcessIdentity? existing))
                {
                    return existing;
                }

                ProcessIdentity fallback = CreateFallback(pid, "拒绝访问（受保护进程）");
                _byPid[pid] = fallback;
                return fallback;
            }

            // 87 = 参数错误 / 1168 = 找不到元素：进程已退出
            _byPid.TryRemove(pid, out _);
            return null;
        }

        try
        {
            if (!NativeMethods.GetProcessTimes(handle, out long creationTicks, out _, out _, out _))
            {
                return CreateFallback(pid, null);
            }

            ProcessIdentity? identity = BuildIdentity(handle, pid, creationTicks);
            if (identity is not null)
            {
                _byPid[pid] = identity;
            }

            return identity;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "解析 PID {Pid} 失败", pid);
            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static ProcessIdentity? BuildIdentity(IntPtr handle, int pid, long creationTicks)
    {
        string? imagePath = TryQueryImagePath(handle);
        string name = string.IsNullOrEmpty(imagePath)
            ? FallbackName(pid)
            : Path.GetFileNameWithoutExtension(imagePath);

        return new ProcessIdentity(
            new ProcessKey(pid, creationTicks),
            name,
            imagePath,
            null, // 文件描述按需取（GetDescription），不在这里做磁盘 IO
            FileTimeToUtcOffset(creationTicks),
            IsSystemProcess(pid, imagePath),
            creationTicks == 0);
    }

    private static string? TryQueryImagePath(IntPtr handle)
    {
        const int initialSize = 512;

        var builder = new StringBuilder(initialSize);
        uint size = (uint)builder.Capacity;

        if (NativeMethods.QueryFullProcessImageNameW(handle, 0, builder, ref size))
        {
            return size == 0 ? null : builder.ToString();
        }

        if (Marshal.GetLastWin32Error() != NativeMethods.ErrorInsufficientBuffer)
        {
            return null;
        }

        // 极深路径会超过初始缓冲，放大一次再试。
        builder = new StringBuilder(4096);
        size = (uint)builder.Capacity;

        return NativeMethods.QueryFullProcessImageNameW(handle, 0, builder, ref size) && size > 0
            ? builder.ToString()
            : null;
    }

    private static ProcessIdentity CreateFallback(int pid, string? reason)
    {
        string name = FallbackName(pid);

        // 注意：不要把"拒绝访问"这类诊断信息塞进 Description。
        // Description 在 UI 上是"软件名称"，放诊断信息会让 PID 4 显示成"拒绝访问（受保护进程）"
        // 而不是"System"。低置信度状态由 LowConfidence 标志表达，不靠描述文本。
        _ = reason;

        return new ProcessIdentity(
            ProcessKey.FromPidOnly(pid),
            name,
            null,
            null,
            null,
            pid <= 4,
            true);
    }

    private static string FallbackName(int pid)
    {
        if (pid == 0)
        {
            return "System Idle Process";
        }

        if (pid == 4)
        {
            return "System";
        }

        try
        {
            // 兜底手段：部分受保护进程虽然拿不到句柄，但仍能从系统快照里拿到映像名。
            using Process process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return $"PID {pid}";
        }
    }

    private static DateTimeOffset? FileTimeToUtcOffset(long fileTimeTicks)
    {
        if (fileTimeTicks <= 0)
        {
            return null;
        }

        try
        {
            return new DateTimeOffset(DateTime.FromFileTimeUtc(fileTimeTicks), TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool IsSystemProcess(int pid, string? imagePath)
    {
        if (pid <= 4)
        {
            return true;
        }

        // 拿不到路径的，基本都是受保护的系统进程
        if (string.IsNullOrEmpty(imagePath))
        {
            return true;
        }

        string? directory = Path.GetDirectoryName(imagePath);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        return directory.Equals(System32Directory, StringComparison.OrdinalIgnoreCase)
            || directory.Equals(SysWow64Directory, StringComparison.OrdinalIgnoreCase);
    }
}
