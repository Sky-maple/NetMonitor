using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NetMonitor.Core.Abstractions;

namespace NetMonitor.Capture.Processes;

/// <summary>
/// 系统进程枚举。只负责"现在有哪些 PID"，身份解析交给 <see cref="ProcessRegistry"/>。
/// <para>
/// 这里用了 <see cref="Process.GetProcesses()"/>：它内部走的是系统快照，不需要对每个进程开句柄，
/// 也不受权限限制，因此能覆盖受保护进程的 PID（只是后续解析身份时可能拿不到路径）。
/// </para>
/// </summary>
public sealed class SystemProcessScanner : IProcessScanner
{
    private readonly ILogger<SystemProcessScanner> _logger;

    public SystemProcessScanner(ILogger<SystemProcessScanner> logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<int> EnumeratePids()
    {
        Process[] processes = Process.GetProcesses();

        try
        {
            var pids = new List<int>(processes.Length);
            var seen = new HashSet<int>(processes.Length);

            foreach (Process process in processes)
            {
                try
                {
                    int pid = process.Id;
                    if (pid > 0 && seen.Add(pid))
                    {
                        pids.Add(pid);
                    }
                }
                catch (InvalidOperationException)
                {
                    // 进程在枚举过程中退出，忽略即可
                }
            }

            return pids;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }
}
