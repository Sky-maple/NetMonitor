using System.Net;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Tests;

/// <summary>可控时钟，用来精确制造"过了 1 秒"这类场景。</summary>
internal sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan delta) => UtcNow += delta;
}

internal sealed class FakeAdapterReader : IAdapterCounterReader
{
    public List<AdapterCounterSample> Samples { get; } = new();

    public IReadOnlyList<AdapterCounterSample> Read() => Samples;
}

internal sealed class FakeConnectionReader : IConnectionReader
{
    public List<ConnectionInfo> Items { get; } = new();

    public IReadOnlyList<ConnectionInfo> Read() => Items;
}

internal sealed class FakeProcessScanner : IProcessScanner
{
    public List<int> Pids { get; } = new();

    public IReadOnlyList<int> EnumeratePids() => Pids;
}

internal sealed class FakeProcessResolver : IProcessResolver
{
    public Dictionary<ProcessKey, ProcessIdentity> Known { get; } = new();

    public ProcessIdentity? Resolve(in ProcessKey key)
        => Known.TryGetValue(key, out ProcessIdentity? identity) ? identity : null;

    public ProcessIdentity? Resolve(int pid)
    {
        foreach (KeyValuePair<ProcessKey, ProcessIdentity> pair in Known)
        {
            if (pair.Key.Pid == pid)
            {
                return pair.Value;
            }
        }

        return null;
    }

    public void Invalidate(int pid)
    {
    }

    public void Revalidate(IReadOnlyList<int> livePids)
    {
    }

    public string? GetDescription(string? imagePath) => null;
}

internal static class TestData
{
    public static ProcessIdentity Identity(int pid, string name, long creationTicks = 5_000)
        => new(
            new ProcessKey(pid, creationTicks),
            name,
            $@"C:\tmp\{name}.exe",
            null,
            null,
            false,
            false);

    public static ConnectionInfo Tcp(int owningPid, ushort remotePort = 443)
        => new(
            TransportProtocol.Tcp,
            IpVersion.V4,
            IPAddress.Parse("10.0.0.5"),
            50000,
            IPAddress.Parse("1.1.1.1"),
            remotePort,
            "Established",
            owningPid);
}
