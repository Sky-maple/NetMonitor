using System.Globalization;
using System.Net;
using Microsoft.Diagnostics.Tracing;
using NetMonitor.Capture.IpHelper;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.Etw;

/// <summary>
/// ETW 地址字段 → 规范化 IP 字符串的缓存。
/// <para>
/// ETW 回调是热路径，每次事件都做 IPAddress.ToString() 会产生大量小字符串。
/// 地址值的种类其实很少（本机几十个连接），缓存后命中率接近 100%。
/// </para>
/// <para>
/// 支持三种 payload 形态：IP 字符串、UInt32 数值（IPv4，需按小端转换）、UInt64 数值（仅 IPv4 可解释）。
/// IPv6 在部分 manifest 里是两个 64 位字段，单个数值无法还原成地址，此时返回空串，
/// 连接级账本会退化为"仅端口匹配"并在 UI 标注为估算。
/// </para>
/// </summary>
internal sealed class AddressCache
{
    private const int MaxEntries = 4096;

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);

    public string Resolve(TraceEvent data, string[] candidateNames, IpVersion version)
    {
        object? raw = FindRaw(data, candidateNames);
        if (raw is null)
        {
            return string.Empty;
        }

        string text = raw as string ?? Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
        if (text.Length == 0)
        {
            return string.Empty;
        }

        string cacheKey = ((int)version).ToString(CultureInfo.InvariantCulture) + ":" + text;

        lock (_gate)
        {
            if (_cache.TryGetValue(cacheKey, out string? cached))
            {
                return cached;
            }

            string parsed = Parse(text, version);

            if (_cache.Count >= MaxEntries)
            {
                _cache.Clear();
            }

            _cache[cacheKey] = parsed;
            return parsed;
        }
    }

    private static object? FindRaw(TraceEvent data, string[] candidateNames)
    {
        string[]? names = data.PayloadNames;
        if (names is null || names.Length == 0)
        {
            return null;
        }

        foreach (string candidate in candidateNames)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return data.PayloadValue(i);
                }
            }
        }

        return null;
    }

    private static string Parse(string text, IpVersion version)
    {
        if (IPAddress.TryParse(text, out IPAddress? address))
        {
            return address.ToString();
        }

        // 单个数值字段只可能是 IPv4；IPv6 的 128 位地址在多数 manifest 里拆成多个字段，
        // 猜出来的一定是错的，所以这里直接放弃，让账本退化为端口匹配。
        if (version != IpVersion.V4)
        {
            return string.Empty;
        }

        // ETW 有时把 IPv4 地址按十六进制打印，例如 "c0a80101"
        if (!ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong numeric))
        {
            ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out numeric);
        }

        if (numeric > uint.MaxValue)
        {
            return string.Empty;
        }

        return IpHelperConvert.ToIpV4((uint)numeric).ToString();
    }
}
