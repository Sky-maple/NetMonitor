# NetMonitor

Windows 10/11 全进程网络流量监控（GlassWire / NetLimiter 风格）。本地运行、无需账号、数据全部留在本机。

- **技术栈**：C# / .NET 8 / WPF / SQLite / ETW / IP Helper / Windows Firewall / LiveCharts2 / Serilog
- **当前进度**：全部五个阶段已完成（编译 0 错误 0 警告，58 个单测全绿）
- **先读**：[`docs/01-技术方案设计.md`](docs/01-技术方案设计.md) → [`docs/02-第一阶段交付说明.md`](docs/02-第一阶段交付说明.md) → [`docs/03-第二至五阶段交付说明.md`](docs/03-第二至五阶段交付说明.md)

## 三条铁律

1. **三层数据，三个来源，互不换算。**
   网卡层（NDIS 计数器）/ 进程层（ETW socket 字节）/ 连接层（IP Helper 五元组）。
2. **三层流量不能相加。** 协议头、TCP 重传、回环双计、虚拟网卡重复计数会让差值往两边跑。
3. **PID 不是身份，`(PID, 创建时间)` 才是。** Windows 会回收 PID。

## 快速开始

> 需要 .NET 8 SDK 与**管理员权限**（ETW Kernel-Network 实时会话和防火墙规则都是硬性要求）。

```powershell
dotnet build NetMonitor.sln
dotnet test                                   # 58 个用例
dotnet run --project src/NetMonitor.App       # 会弹 UAC
```

关窗等于最小化到托盘；真正退出走托盘菜单，确保 ETW 会话被停止。

## 采集层自检（不需要管理员）

```powershell
dotnet run --project src/NetMonitor.Diag -- ifcheck            # 网卡结构体交叉校验
dotnet run --project src/NetMonitor.Diag -- conns              # TCP/UDP 连接统计
dotnet run --project src/NetMonitor.Diag -- procs              # 进程身份解析
dotnet run --project src/NetMonitor.Diag -- smoke --seconds 4  # 真实数据源端到端冒烟
dotnet run --project src/NetMonitor.Diag -- help
```

需要管理员的两项：

```powershell
dotnet run --project src/NetMonitor.Diag -- etw --dump --seconds 8   # 确认 EventID/Payload 映射
dotnet run --project src/NetMonitor.Diag -- etw --stats --seconds 30 # 看 LostEvents
```

## Windows Service 模式

服务进程负责采集，UI 只连命名管道。先在设置页勾选「使用 Windows Service 采集」，然后安装服务：

```powershell
dotnet publish src/NetMonitor.Service -c Release -r win-x64 --self-contained false -o C:\NetMonitorService

sc.exe create NetMonitor binPath= "C:\NetMonitorService\NetMonitor.Service.exe" start= auto
sc.exe start NetMonitor

dotnet run --project src/NetMonitor.Diag -- pipe --seconds 8   # 验证管道确实在广播
```

`sc.exe` 的 `binPath=` 后面必须有一个空格。服务以 LocalSystem 运行，具备 ETW 与防火墙权限。

## 数据、规则与日志

`%LOCALAPPDATA%\NetMonitor\`：

- `logs\` — Serilog 日志，滚动 7 天
- `data\netmonitor.db` — SQLite（`traffic_hourly` / `adapter_hourly` / `process_catalog` / `control_rules` / `control_audit`）
- WAL 模式，每分钟批量 UPSERT，默认保留 90 天，每天 03:00 清理

防火墙规则名以 `NetMonitor-` 开头，可独立验证：

```powershell
netsh advfirewall firewall show rule name=NetMonitor-*
```

## 验证清单

| 编号 | 验证项 | 方法 |
|---|---|---|
| V1 | 网卡总量正确 | `ifcheck` 累计偏差 ≤1%，且网卡名不乱码 |
| V2 | 进程归属正确 | 下载已知大小文件，对比软件监控页增量 |
| V3 | PID 复用 | 反复启停联网小程序，观察新旧条目是否分离 |
| V4 | 连接数 | 对比 `netstat -ano` 的 ESTABLISHED 行数 |
| V5/V6 | UDP / IPv6 | DNS 风暴、`ping -6` 后看进程流量 |
| V7 | 结构体未错位 | `ifcheck` PASS |
| V8 | 事件映射正确 | `etw --dump` 核对 PayloadNames 与方向 |
| V9 | 无静默丢事件 | `etw --stats --seconds 300` 看 LostEvents |
| V10 | 历史落库 | 运行数分钟后查 `data\netmonitor.db`，历史统计页有数据 |
| V11 | 联网控制真实生效 | 禁网后 `netsh advfirewall firewall show rule name=NetMonitor-*` 能看到规则；恢复后规则消失 |
| V12 | 服务模式 | `pipe --seconds 8` 能持续收到快照 |

## 诚实的局限

- **连接级字节是估算**：Windows 没有按连接的字节计数器，用 ETW 五元组匹配，UDP 与跨采样时点会失配。
- **限速是粗粒度节流**：1 秒窗口测速 + 防火墙规则启停，流量呈锯齿；平滑整形需要 WFP callout 内核驱动。
- **虚拟网卡剔除是关键词启发式**：计划后续改 `GetBestRoute` / `GetIpForwardTable2` 做路由判定。
- **ETW Payload 映射尚未在本机实机确认**（构建环境非管理员）——请按 V8 在你机器上跑一次。
- **WPF 运行时表现未在本环境验证**（需要桌面会话与 UAC）。
