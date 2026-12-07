using System.Net.NetworkInformation;
using System.Security.Principal;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Extensions.Logging.Abstractions;
using NetMonitor.Capture.Etw;
using NetMonitor.Capture.Ipc;
using NetMonitor.Capture.IpHelper;
using NetMonitor.Capture.Processes;
using NetMonitor.Core.Accounting;
using NetMonitor.Core.Formatting;
using NetMonitor.Core.Monitoring;
using NetMonitor.Core.Options;
using NetMonitor.Core.Models;

namespace NetMonitor.Diag;

/// <summary>
/// 诊断命令行。<b>这不是玩具</b>——技术方案里所有标注"待实测确认"的点，
/// 都要靠这里的命令在目标机器上跑一遍才能算确认。
/// </summary>
internal static class Program
{
    private const string KernelNetworkProvider = "Microsoft-Windows-Kernel-Network";

    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch (Exception)
        {
            // 输出被重定向时可能失败，忽略
        }

        if (args.Length == 0)
        {
            PrintHelp();
            return 1;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "ifcheck" => RunInterfaceCheck(args),
                "etw" => RunEtw(args),
                "conns" => RunConnections(),
                "procs" => RunProcesses(),
                "smoke" => RunSmoke(args),
                "pipe" => RunPipe(args),
                "help" or "-h" or "--help" => PrintHelpWithExitCode(),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("执行失败：" + ex.GetType().Name + " - " + ex.Message);
            return 2;
        }
    }

    // ---------------------------------------------------------------- ifcheck

    /// <summary>
    /// L1 交叉校验：把 GetIfTable2（我们自己的读取器）和 .NET 的 NetworkInterface 统计
    /// 做<b>累计绝对值</b>比对，增量比对作为补充证据。
    /// <para>
    /// 为什么主判据用累计绝对值：结构体一旦错位，读到的字节数会差出几个数量级，
    /// 累计值的绝对值比对能立刻暴露，且不受观测窗口内流量大小的影响。
    /// </para>
    /// <para>
    /// 增量比对只在「样本 ≥ 64KB 且起点不同」时作为补充证明——短窗口低流量下
    /// 相对误差会被放大（实测 3 秒 84KB 曾放大到 6.3%，造成假 FAIL）。
    /// </para>
    /// </summary>
    private static int RunInterfaceCheck(string[] args)
    {
        int seconds = ParseSeconds(args, 5);

        Console.WriteLine("== L1 网卡计数器交叉校验 ==");
        Console.WriteLine($"MIB_IF_ROW2 托管结构体大小: {AdapterCounterReader.NativeRowStructSize} 字节（实机原生 sizeof = 1352）");
        Console.WriteLine("判定依据：累计字节的绝对值必须与 .NET NetworkInterface 统计一致（1% 容差）。");
        Console.WriteLine("理由：结构体一旦错位，读到的累计值会差出几个数量级，绝不会只差几个百分点。");
        Console.WriteLine();

        var reader = new AdapterCounterReader(NullLogger<AdapterCounterReader>.Instance);

        Dictionary<string, InterfaceReading> before = SampleOnce(reader);
        Console.WriteLine($"基线已取（{before.Count} 块非过滤接口），观察 {seconds} 秒...");
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Dictionary<string, InterfaceReading> after = SampleOnce(reader);

        Console.WriteLine();
        Console.WriteLine($"{"网卡",-18} {"ifType",6} {"L1累计接收",18} {"NET累计接收",18} {"绝对偏差",9}  结论");
        Console.WriteLine(new string('-', 100));

        int passed = 0;
        int failed = 0;
        int undecided = 0;

        foreach ((string name, InterfaceReading end) in after)
        {
            AdapterExclusion exclusion = AdapterPolicy.Evaluate(end.Sample);
            if (exclusion.IsExcluded)
            {
                Console.WriteLine($"{Trim(name),-18} {end.IfType,6} {"—",18} {"—",18} {"—",9}  已排除：{exclusion.Reason}");
                continue;
            }

            if (!before.TryGetValue(name, out InterfaceReading start))
            {
                start = end;
            }

            long l1Abs = end.InOctets;
            long netAbs = end.NetInOctets;
            long l1Delta = l1Abs - start.InOctets;
            long netDelta = netAbs - start.NetInOctets;

            if (netAbs <= 0)
            {
                Console.WriteLine($"{Trim(name),-18} {end.IfType,6} {l1Abs,18:N0} {"0",18} {"—",9}  .NET 无基准，跳过");
                undecided++;
                continue;
            }

            double absoluteDeviation = (double)(l1Abs - netAbs) / netAbs;
            string deviationText = absoluteDeviation.ToString("P2");

            bool absoluteOk = Math.Abs(absoluteDeviation) <= 0.01;
            bool enoughDelta = l1Delta >= 65_536 && netDelta >= 65_536;
            double deltaDeviation = netDelta > 0 ? (double)(l1Delta - netDelta) / netDelta : 0d;
            bool deltaOk = enoughDelta && Math.Abs(deltaDeviation) <= 0.05;

            string verdict;

            if (absoluteOk)
            {
                verdict = "PASS";
                passed++;
            }
            else if (deltaOk)
            {
                // 累计起点不同（网卡重置/驱动重载），但同一时间窗内的增量一致 → 布局仍然正确
                verdict = "PASS(增量一致，累计起点不同)";
                passed++;
            }
            else if (Math.Abs(absoluteDeviation) < 0.05 && !enoughDelta)
            {
                verdict = "存疑(样本不足，请制造流量)";
                undecided++;
            }
            else
            {
                verdict = "FAIL(结构体可能错位)";
                failed++;
            }

            Console.WriteLine($"{Trim(name),-18} {end.IfType,6} {l1Abs,18:N0} {netAbs,18:N0} {deviationText,9}  {verdict}");
        }

        Console.WriteLine();

        if (failed > 0)
        {
            Console.WriteLine($"结论：FAIL（{failed} 块网卡绝对偏差超过 1% 且增量也不一致）。请核对 NativeMethods.MIB_IF_ROW2 字段顺序。");
            return 4;
        }

        if (passed > 0)
        {
            Console.WriteLine($"结论：PASS（{passed} 块网卡与 .NET 统计一致" +
                              (undecided > 0 ? $"，{undecided} 块样本不足未判定" : string.Empty) +
                              "）。GetIfTable2 结构体布局正确。");
            return 0;
        }

        Console.WriteLine("结论：无法判定。请先制造一些流量再重跑，例如：");
        Console.WriteLine("      curl -o NUL \"https://speed.cloudflare.com/__down?bytes=50000000\"");
        return 0;
    }

    private static Dictionary<string, InterfaceReading> SampleOnce(AdapterCounterReader reader)
    {
        var result = new Dictionary<string, InterfaceReading>(StringComparer.OrdinalIgnoreCase);

        foreach (AdapterCounterSample sample in reader.Read())
        {
            // 过滤层接口与物理网卡计数器完全相同，比对时必须排除，否则同一个数字会被比 6 次
            if (sample.IsFilterInterface)
            {
                continue;
            }

            result[sample.Name] = new InterfaceReading(sample.IfType, (long)sample.InOctets, 0L, sample);
        }

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            // 名称与 GetIfTable2 的 Alias 对应（中文系统都是"以太网""WLAN"这类连接名）
            if (!result.TryGetValue(nic.Name, out InterfaceReading existing))
            {
                continue;
            }

            long netIn = 0L;
            try
            {
                IPInterfaceStatistics stats = nic.GetIPStatistics();
                netIn = stats.BytesReceived;
            }
            catch (NetworkInformationException)
            {
                netIn = 0L;
            }

            result[nic.Name] = existing with { NetInOctets = netIn };
        }

        return result;
    }

    // ---------------------------------------------------------------- etw

    private static int RunEtw(string[] args)
    {
        bool dump = args.Contains("--dump", StringComparer.OrdinalIgnoreCase);
        int seconds = ParseSeconds(args, 5);

        Console.WriteLine("== L2 ETW 事件结构诊断 ==");
        Console.WriteLine($"Provider: {KernelNetworkProvider}  时长: {seconds}s  模式: {(dump ? "dump(打印样本)" : "stats(只统计)")}");
        Console.WriteLine();

        if (!IsElevated())
        {
            Console.Error.WriteLine("当前进程不是管理员。ETW 实时会话（Kernel-Network）需要管理员权限。");
            Console.Error.WriteLine("请以管理员身份打开终端后重试。");
            return 3;
        }

        // 汇总数据（回调线程写、主线程读，用锁保护即可，诊断工具不需要极致性能）
        var gate = new object();
        var samples = new Dictionary<int, List<string>>();
        var counts = new Dictionary<int, long>();
        var names = new Dictionary<int, string>();
        long totalEvents = 0L;
        long uploadBytes = 0L;
        long downloadBytes = 0L;
        long unmapped = 0L;

        using var session = new TraceEventSession("NetMonitor-Diag-Etw", TraceEventSessionOptions.Create)
        {
            StopOnDispose = true,
            BufferSizeMB = 64,
        };

        session.EnableProvider(KernelNetworkProvider, TraceEventLevel.Verbose, ulong.MaxValue);

        session.Source.Dynamic.All += data =>
        {
            int id = (int)data.ID;
            Interlocked.Increment(ref totalEvents);

            string payload = data.PayloadNames is { Length: > 0 } pn
                ? string.Join(", ", data.PayloadNames.Select((n, i) => $"{n}={data.PayloadValue(i)}"))
                : "(无 payload)";

            TrafficDirection direction = EtwEventMapping.ResolveDirection(id, data.EventName);
            long? size = TryReadNumber(data, EtwEventMapping.SizeFieldNames);

            if (direction == TrafficDirection.None || size is null or <= 0)
            {
                Interlocked.Increment(ref unmapped);
            }
            else if (direction == TrafficDirection.Upload)
            {
                Interlocked.Add(ref uploadBytes, size.Value);
            }
            else
            {
                Interlocked.Add(ref downloadBytes, size.Value);
            }

            lock (gate)
            {
                counts.TryGetValue(id, out long count);
                counts[id] = count + 1;
                names[id] = data.EventName;

                if (dump)
                {
                    if (!samples.TryGetValue(id, out List<string>? list))
                    {
                        list = new List<string>(3);
                        samples[id] = list;
                    }

                    if (list.Count < 3)
                    {
                        list.Add($"[{direction}] {payload}");
                    }
                }
            }
        };

        var consumer = new Thread(() =>
        {
            try
            {
                session.Source.Process();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("消费线程异常：" + ex.Message);
            }
        })
        {
            IsBackground = true,
            Name = "Diag.EtwConsumer",
        };

        consumer.Start();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        session.Dispose();
        consumer.Join(TimeSpan.FromSeconds(3));

        int lostEvents;
        try
        {
            lostEvents = session.Source.EventsLost;
        }
        catch (Exception)
        {
            lostEvents = -1;
        }

        Console.WriteLine();
        Console.WriteLine($"事件总数: {totalEvents}  平均 {totalEvents / Math.Max(1, seconds)} 事件/秒");
        Console.WriteLine($"识别为上传: {uploadBytes:N0} 字节；下载: {downloadBytes:N0} 字节；无法识别: {unmapped}");
        Console.WriteLine($"丢失事件(EventsLost): {(lostEvents < 0 ? "不可读" : lostEvents.ToString())}");
        Console.WriteLine();

        if (counts.Count == 0)
        {
            Console.WriteLine("没有收到任何事件。可能原因：不是管理员、没有任何网络活动，或 Provider 名不对。");
            return 5;
        }

        Console.WriteLine($"{"EventID",-8} {"次数",-10} {"事件名",-40} 判定");
        Console.WriteLine(new string('-', 90));

        foreach ((int id, long count) in counts.OrderBy(kv => kv.Key))
        {
            string eventName = names.TryGetValue(id, out string? n) ? n : "?";
            TrafficDirection direction = EtwEventMapping.ResolveDirection(id, eventName);
            string judgement = direction == TrafficDirection.None
                ? "方向未识别"
                : $"{(direction == TrafficDirection.Upload ? "上传" : "下载")}（来源:{(EtwEventMapping.IsKnownId(id) ? "ID表" : "事件名")}）";

            Console.WriteLine($"{id,-8} {count,-10} {eventName,-40} {judgement}");

            if (dump && samples.TryGetValue(id, out List<string>? list))
            {
                foreach (string sample in list)
                {
                    Console.WriteLine("         " + sample);
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine("请核对：每条事件是否都有 PID 与字节数字段，且方向判定与实际业务方向一致。");
        Console.WriteLine("若字段名不在候选表里，改 EtwEventMapping.SizeFieldNames / PidFieldNames 即可。");
        return unmapped == 0 ? 0 : 6;
    }

    // ---------------------------------------------------------------- pipe

    /// <summary>验证 Windows Service 是否真的在通过命名管道广播快照。</summary>
    private static int RunPipe(string[] args)
    {
        int seconds = ParseSeconds(args, 8);

        Console.WriteLine($"== 连接命名管道 {PipeSnapshotSource.DefaultPipeName}（观察 {seconds} 秒）==");
        Console.WriteLine();

        var source = new PipeSnapshotSource();
        int received = 0;
        source.SnapshotReady += (_, s) =>
        {
            received++;
            Console.WriteLine(
                $"[{s.Timestamp:HH:mm:ss}] ↑{ByteSizeFormatter.FormatRate(s.UploadBytesPerSecond)} " +
                $"↓{ByteSizeFormatter.FormatRate(s.DownloadBytesPerSecond)} " +
                $"连接 {s.ConnectionCount} 进程 {s.Processes.Count} " +
                $"ETW={(s.ProcessLevelAvailable ? "正常" : "不可用")}");
        };

        source.StartAsync().GetAwaiter().GetResult();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        source.StopAsync().GetAwaiter().GetResult();

        Console.WriteLine();
        Console.WriteLine($"共收到 {received} 条快照。");
        if (received == 0)
        {
            Console.Error.WriteLine("没有收到任何快照：请确认 NetMonitor 服务已启动且为管理员权限。");
            return 7;
        }

        return 0;
    }

    // ---------------------------------------------------------------- smoke

    /// <summary>
    /// 端到端冒烟：用真实数据源（网卡 / 连接表 / 进程表）驱动完整的监控循环，
    /// 打印 N 秒后的快照。不需要管理员——ETW 不参与，所以进程级流量预期为 0，
    /// 但可以验证"网卡速率 / 今日累计 / 连接数 / 进程身份解析"整条链路是不是通的。
    /// </summary>
    private static int RunSmoke(string[] args)
    {
        int seconds = ParseSeconds(args, 4);

        Console.WriteLine("== 端到端冒烟（真实数据源，不启动 ETW）==");
        Console.WriteLine();

        var store = new TrafficStore();
        var resolver = new ProcessRegistry(NullLogger<ProcessRegistry>.Instance);
        var coordinator = new MonitorCoordinator(
            new AdapterCounterReader(NullLogger<AdapterCounterReader>.Instance),
            new IpHelperConnectionReader(NullLogger<IpHelperConnectionReader>.Instance),
            new SystemProcessScanner(NullLogger<SystemProcessScanner>.Instance),
            resolver,
            store,
            new MonitorOptions(),
            NullLogger<MonitorCoordinator>.Instance);

        MonitorSnapshot? last = null;
        coordinator.SnapshotReady += (_, snapshot) => last = snapshot;

        coordinator.StartAsync().GetAwaiter().GetResult();
        Console.WriteLine($"监控循环运行 {seconds} 秒...");
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        coordinator.StopAsync().GetAwaiter().GetResult();

        if (last is null)
        {
            Console.Error.WriteLine("没有产生任何快照，监控循环可能启动失败。");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"刷新间隔       : {last.Elapsed.TotalMilliseconds:0} ms");
        Console.WriteLine($"上传 / 下载速率: {ByteSizeFormatter.FormatRate(last.UploadBytesPerSecond)} / " +
                          $"{ByteSizeFormatter.FormatRate(last.DownloadBytesPerSecond)}");
        Console.WriteLine($"今日累计       : ↑ {ByteSizeFormatter.FormatBytes(last.UploadBytesToday)}  " +
                          $"↓ {ByteSizeFormatter.FormatBytes(last.DownloadBytesToday)}");
        Console.WriteLine($"连接总数       : {last.ConnectionCount}");
        Console.WriteLine($"活动网卡       : {last.ActiveAdapterName ?? "—"}");
        Console.WriteLine($"进程总数       : {last.Processes.Count}");

        Console.WriteLine();
        Console.WriteLine("计入总量的网卡：");
        foreach (AdapterSnapshot adapter in last.Adapters.Where(a => a.IsIncluded))
        {
            Console.WriteLine($"  {adapter.Name,-18} ↑{ByteSizeFormatter.FormatRate(adapter.UploadBytesPerSecond),-12} " +
                              $"↓{ByteSizeFormatter.FormatRate(adapter.DownloadBytesPerSecond),-12} {(adapter.IsUp ? "已连接" : "已断开")}");
        }

        Console.WriteLine();
        Console.WriteLine("进程（按累计字节前 8）：");
        Console.WriteLine($"{"PID",-8} {"连接",-5} {"累计↑",-12} {"累计↓",-12} 软件 / 路径");

        foreach (ProcessSnapshot process in last.Processes
                     .OrderByDescending(p => p.UploadBytes + p.DownloadBytes)
                     .ThenByDescending(p => p.ConnectionCount)
                     .Take(8))
        {
            Console.WriteLine(
                $"{process.Key.Pid,-8} {process.ConnectionCount,-5} " +
                $"{ByteSizeFormatter.FormatBytes(process.UploadBytes),-12} " +
                $"{ByteSizeFormatter.FormatBytes(process.DownloadBytes),-12} " +
                $"{process.DisplayName} / {process.ImagePath ?? "(无路径)"}");
        }

        Console.WriteLine();
        Console.WriteLine("说明：本次没有启动 ETW，因此进程累计流量为 0 属正常；");
        Console.WriteLine("      网卡速率/今日累计/连接数/进程名与路径是真实数据，可在任务管理器对照。");
        return 0;
    }

    // ---------------------------------------------------------------- conns

    private static int RunConnections()
    {
        Console.WriteLine("== L3 连接表 ==");

        var reader = new IpHelperConnectionReader(NullLogger<IpHelperConnectionReader>.Instance);
        IReadOnlyList<ConnectionInfo> connections = reader.Read();

        Console.WriteLine($"连接总数: {connections.Count}");
        Console.WriteLine();

        foreach (var group in connections
                     .GroupBy(c => (c.Protocol, c.IpVersion))
                     .OrderBy(g => g.Key.Protocol)
                     .ThenBy(g => g.Key.IpVersion))
        {
            Console.WriteLine($"  {group.Key.Protocol}/{group.Key.IpVersion}: {group.Count()}");
        }

        Console.WriteLine();
        Console.WriteLine("TCP 状态分布:");
        foreach (var group in connections
                     .Where(c => c.Protocol == TransportProtocol.Tcp)
                     .GroupBy(c => c.State)
                     .OrderByDescending(g => g.Count()))
        {
            Console.WriteLine($"  {group.Key,-14} {group.Count()}");
        }

        Console.WriteLine();
        var registry = new ProcessRegistry(NullLogger<ProcessRegistry>.Instance);
        Console.WriteLine("连接数最多的进程:");
        Console.WriteLine($"{"PID",-8} {"连接数",-8} 进程");

        foreach (var group in connections.GroupBy(c => c.OwningPid).OrderByDescending(g => g.Count()).Take(15))
        {
            string name = registry.Resolve(group.Key)?.Name ?? "?";
            Console.WriteLine($"{group.Key,-8} {group.Count(),-8} {name}");
        }

        return 0;
    }

    // ---------------------------------------------------------------- procs

    private static int RunProcesses()
    {
        Console.WriteLine("== 进程身份解析自检（验证 P/Invoke 链路）==");

        var scanner = new SystemProcessScanner(NullLogger<SystemProcessScanner>.Instance);
        var registry = new ProcessRegistry(NullLogger<ProcessRegistry>.Instance);

        IReadOnlyList<int> pids = scanner.EnumeratePids();
        Console.WriteLine($"枚举到 {pids.Count} 个进程");
        Console.WriteLine();

        Console.WriteLine($"{"PID",-8} {"创建时间(UTC)",-22} {"系统",-6} {"低置信",-8} 名称 / 路径");
        Console.WriteLine(new string('-', 110));

        int resolved = 0;

        foreach (int pid in pids.Take(25))
        {
            ProcessIdentity? identity = registry.Resolve(pid);
            if (identity is null)
            {
                Console.WriteLine($"{pid,-8} {"—",-22} {"—",-6} {"—",-8} (解析失败)");
                continue;
            }

            resolved++;
            string start = identity.StartTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
            string path = identity.ImagePath ?? "(无路径)";

            Console.WriteLine(
                $"{pid,-8} {start,-22} {(identity.IsSystem ? "是" : "否"),-6} {(identity.LowConfidence ? "是" : "否"),-8} {identity.Name} / {path}");
        }

        Console.WriteLine();
        Console.WriteLine($"成功解析 {resolved}/{Math.Min(25, pids.Count)}。");
        Console.WriteLine("若大量显示 (无路径) 或 (解析失败)，说明权限不足——请以管理员重试。");
        return 0;
    }

    // ---------------------------------------------------------------- 辅助

    private static long? TryReadNumber(TraceEvent data, string[] candidates)
    {
        string[] names = data.PayloadNames;
        if (names is null)
        {
            return null;
        }

        foreach (string candidate in candidates)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(names[i], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    return Convert.ToInt64(data.PayloadValue(i));
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static int ParseSeconds(string[] args, int fallback)
    {
        int index = Array.FindIndex(args, a => a.Equals("--seconds", StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int seconds) && seconds > 0)
        {
            return Math.Min(seconds, 120);
        }

        return fallback;
    }

    private static bool IsElevated()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string Trim(string value) => value.Length <= 20 ? value : value[..19] + "…";

    private static int PrintHelpWithExitCode()
    {
        PrintHelp();
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"未知子命令：{command}");
        PrintHelp();
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("NetMonitor.Diag —— 采集层诊断工具");
        Console.WriteLine();
        Console.WriteLine("  ifcheck              网卡层交叉校验（GetIfTable2 vs .NET 统计，累计比对）※ 不需要管理员");
        Console.WriteLine("  conns                打印 TCP/UDP 连接统计 ※ 不需要管理员");
        Console.WriteLine("  procs                打印前 25 个进程的身份解析结果 ※ 不需要管理员");
        Console.WriteLine("  smoke [--seconds N]  用真实数据源跑 N 秒完整监控循环并打印快照 ※ 不需要管理员");
        Console.WriteLine("  etw [--dump] [--seconds N]");
        Console.WriteLine("                       消费 Kernel-Network 事件，打印 EventID/事件名/payload ※ 需要管理员");
        Console.WriteLine("  pipe [--seconds N]   连接服务模式的命名管道，打印广播快照 ※ 需服务已启动");
        Console.WriteLine();
        Console.WriteLine("示例：");
        Console.WriteLine("  NetMonitor.Diag.exe ifcheck");
        Console.WriteLine("  NetMonitor.Diag.exe etw --dump --seconds 8");
        return;
    }

    /// <summary>同一块网卡在两个数据源上的一次读数。</summary>
    private readonly record struct InterfaceReading(
        int IfType,
        long InOctets,
        long NetInOctets,
        AdapterCounterSample Sample);
}
