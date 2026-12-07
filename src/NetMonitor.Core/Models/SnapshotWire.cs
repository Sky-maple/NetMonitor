using System.Net;
using System.Text.Json;

namespace NetMonitor.Core.Models;

/// <summary>
/// 跨进程传输用的扁平快照 DTO。
/// <para>
/// 直接用 MonitorSnapshot 序列化会把 IReadOnlyList 接口、IPAddress 等运行时类型带进去，
/// 客户端反序列化很容易炸。这里显式定义可序列化结构，字段含义与 MonitorSnapshot 一一对应。
/// </para>
/// </summary>
public sealed class SnapshotWire
{
    public long TimestampUnixMs { get; set; }

    public double ElapsedMs { get; set; }

    public double UploadBytesPerSecond { get; set; }

    public double DownloadBytesPerSecond { get; set; }

    public long UploadBytesToday { get; set; }

    public long DownloadBytesToday { get; set; }

    public int ConnectionCount { get; set; }

    public string? ActiveAdapterName { get; set; }

    public bool ProcessLevelAvailable { get; set; }

    public string? DegradedReason { get; set; }

    public long DroppedEvents { get; set; }

    public List<AdapterWire> Adapters { get; set; } = new();

    public List<ProcessWire> Processes { get; set; } = new();

    public List<ConnectionWire> Connections { get; set; } = new();

    public static string Serialize(MonitorSnapshot snapshot)
        => JsonSerializer.Serialize(FromSnapshot(snapshot), JsonOptions);

    public static MonitorSnapshot? Deserialize(string json)
    {
        try
        {
            SnapshotWire? wire = JsonSerializer.Deserialize<SnapshotWire>(json, JsonOptions);
            return wire?.ToSnapshot();
        }
        catch (Exception)
        {
            // 管道里可能读到半行或损坏数据；客户端必须能跳过，不能因为一条坏数据断开连接。
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static SnapshotWire FromSnapshot(MonitorSnapshot s) => new()
    {
        TimestampUnixMs = s.Timestamp.ToUnixTimeMilliseconds(),
        ElapsedMs = s.Elapsed.TotalMilliseconds,
        UploadBytesPerSecond = s.UploadBytesPerSecond,
        DownloadBytesPerSecond = s.DownloadBytesPerSecond,
        UploadBytesToday = s.UploadBytesToday,
        DownloadBytesToday = s.DownloadBytesToday,
        ConnectionCount = s.ConnectionCount,
        ActiveAdapterName = s.ActiveAdapterName,
        ProcessLevelAvailable = s.ProcessLevelAvailable,
        DegradedReason = s.DegradedReason,
        DroppedEvents = s.DroppedEvents,
        Adapters = s.Adapters.Select(a => new AdapterWire
        {
            Luid = a.Luid,
            Index = a.Index,
            Name = a.Name,
            Description = a.Description,
            IfType = a.IfType,
            IsUp = a.IsUp,
            LinkSpeed = a.LinkSpeed,
            UploadBytesPerSecond = a.UploadBytesPerSecond,
            DownloadBytesPerSecond = a.DownloadBytesPerSecond,
            IsIncluded = a.IsIncluded,
        }).ToList(),
        Processes = s.Processes.Select(p => new ProcessWire
        {
            Pid = p.Key.Pid,
            CreationTicks = p.Key.CreationTimeUtcTicks,
            Name = p.Name,
            ImagePath = p.ImagePath,
            Description = p.Description,
            StartUnixMs = p.StartTime?.ToUnixTimeMilliseconds(),
            FirstOnlineUnixMs = p.FirstOnlineAt?.ToUnixTimeMilliseconds(),
            UploadBytes = p.UploadBytes,
            DownloadBytes = p.DownloadBytes,
            UploadBytesPerSecond = p.UploadBytesPerSecond,
            DownloadBytesPerSecond = p.DownloadBytesPerSecond,
            ConnectionCount = p.ConnectionCount,
            IsSystem = p.IsSystem,
            LowConfidence = p.LowConfidence,
        }).ToList(),
        Connections = s.Connections.Select(c => new ConnectionWire
        {
            Protocol = c.Protocol.ToString(),
            IpVersion = c.IpVersion.ToString(),
            LocalAddress = c.LocalAddress.ToString(),
            LocalPort = c.LocalPort,
            RemoteAddress = c.RemoteAddress.ToString(),
            RemotePort = c.RemotePort,
            State = c.State,
            OwningPid = c.OwningPid,
            ProcessName = c.ProcessName,
            ProcessDisplayName = c.ProcessDisplayName,
            ImagePath = c.ImagePath,
            UploadBytesEstimated = c.UploadBytesEstimated,
            DownloadBytesEstimated = c.DownloadBytesEstimated,
            FirstSeenUnixMs = c.FirstSeenUtc?.ToUnixTimeMilliseconds(),
            LastSeenUnixMs = c.LastSeenUtc?.ToUnixTimeMilliseconds(),
            HasByteEstimate = c.HasByteEstimate,
        }).ToList(),
    };

    private MonitorSnapshot ToSnapshot()
        => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(TimestampUnixMs),
            Elapsed = TimeSpan.FromMilliseconds(ElapsedMs),
            UploadBytesPerSecond = UploadBytesPerSecond,
            DownloadBytesPerSecond = DownloadBytesPerSecond,
            UploadBytesToday = UploadBytesToday,
            DownloadBytesToday = DownloadBytesToday,
            ConnectionCount = ConnectionCount,
            ActiveAdapterName = ActiveAdapterName,
            ProcessLevelAvailable = ProcessLevelAvailable,
            DegradedReason = DegradedReason,
            DroppedEvents = DroppedEvents,
            Adapters = Adapters.Select(a => new AdapterSnapshot(
                a.Luid, a.Index, a.Name, a.Description, a.IfType, a.IsUp, a.LinkSpeed,
                a.UploadBytesPerSecond, a.DownloadBytesPerSecond, a.IsIncluded)).ToArray(),
            Processes = Processes.Select(p => new ProcessSnapshot(
                new ProcessKey(p.Pid, p.CreationTicks),
                p.Name,
                p.ImagePath,
                p.Description,
                p.StartUnixMs is { } start ? DateTimeOffset.FromUnixTimeMilliseconds(start) : null,
                p.FirstOnlineUnixMs is { } first ? DateTimeOffset.FromUnixTimeMilliseconds(first) : null,
                p.UploadBytes,
                p.DownloadBytes,
                p.UploadBytesPerSecond,
                p.DownloadBytesPerSecond,
                p.ConnectionCount,
                p.IsSystem,
                p.LowConfidence)).ToArray(),
            Connections = Connections.Select(c => new ConnectionSnapshot(
                Enum.Parse<TransportProtocol>(c.Protocol),
                Enum.Parse<IpVersion>(c.IpVersion),
                IPAddress.Parse(c.LocalAddress),
                c.LocalPort,
                IPAddress.Parse(c.RemoteAddress),
                c.RemotePort,
                c.State,
                c.OwningPid,
                c.ProcessName,
                c.ProcessDisplayName,
                c.ImagePath,
                c.UploadBytesEstimated,
                c.DownloadBytesEstimated,
                c.FirstSeenUnixMs is { } first ? DateTimeOffset.FromUnixTimeMilliseconds(first) : null,
                c.LastSeenUnixMs is { } last ? DateTimeOffset.FromUnixTimeMilliseconds(last) : null,
                c.HasByteEstimate)).ToArray(),
        };
}

public sealed class AdapterWire
{
    public ulong Luid { get; set; }
    public uint Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int IfType { get; set; }
    public bool IsUp { get; set; }
    public ulong LinkSpeed { get; set; }
    public double UploadBytesPerSecond { get; set; }
    public double DownloadBytesPerSecond { get; set; }
    public bool IsIncluded { get; set; }
}

public sealed class ProcessWire
{
    public int Pid { get; set; }
    public long CreationTicks { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? ImagePath { get; set; }
    public string? Description { get; set; }
    public long? StartUnixMs { get; set; }
    public long? FirstOnlineUnixMs { get; set; }
    public long UploadBytes { get; set; }
    public long DownloadBytes { get; set; }
    public double UploadBytesPerSecond { get; set; }
    public double DownloadBytesPerSecond { get; set; }
    public int ConnectionCount { get; set; }
    public bool IsSystem { get; set; }
    public bool LowConfidence { get; set; }
}

public sealed class ConnectionWire
{
    public string Protocol { get; set; } = "Tcp";
    public string IpVersion { get; set; } = "V4";
    public string LocalAddress { get; set; } = string.Empty;
    public ushort LocalPort { get; set; }
    public string RemoteAddress { get; set; } = string.Empty;
    public ushort RemotePort { get; set; }
    public string State { get; set; } = string.Empty;
    public int OwningPid { get; set; }
    public string? ProcessName { get; set; }
    public string? ProcessDisplayName { get; set; }
    public string? ImagePath { get; set; }
    public long UploadBytesEstimated { get; set; }
    public long DownloadBytesEstimated { get; set; }
    public long? FirstSeenUnixMs { get; set; }
    public long? LastSeenUnixMs { get; set; }
    public bool HasByteEstimate { get; set; }
}
