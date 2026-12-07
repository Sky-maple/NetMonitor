using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NetMonitor.Capture.Native;
using NetMonitor.Core.Abstractions;
using NetMonitor.Core.Models;

namespace NetMonitor.Capture.IpHelper;

/// <summary>
/// 网卡层（L1）读取器：<c>GetIfTable2</c> → <c>MIB_IF_ROW2[]</c>。
/// <para>
/// 只返回原始累计计数器，不做差分、不算速率——那是 Core 的职责。
/// 这样读取器无状态、可反复调用，速率算法可以单独测试。
/// </para>
/// </summary>
public sealed class AdapterCounterReader : IAdapterCounterReader
{
    /// <summary>
    /// MIB_IF_TABLE2 = { ULONG NumEntries; MIB_IF_ROW2 Table[]; }。
    /// MIB_IF_ROW2 内含 ULONG64，对齐要求 8，所以行数组从偏移 8 开始而不是 4。
    /// </summary>
    private const int RowArrayOffset = 8;

    /// <summary>IF_OPER_STATUS_UP</summary>
    private const uint OperStatusUp = 1;

    /// <summary>InterfaceAndOperStatusFlags 的 bit1 = FilterInterface（过滤层虚拟接口）。</summary>
    private const byte FilterInterfaceFlag = 0x02;

    /// <summary>实机验证过的原生 sizeof(MIB_IF_ROW2)。作为回归哨兵，不一致就报警。</summary>
    private const int ExpectedRowSize = 1352;

    private static readonly int RowSize = Marshal.SizeOf<NativeMethods.MIB_IF_ROW2>();

    private readonly ILogger<AdapterCounterReader> _logger;
    private int _layoutWarningIssued;
    private int _sizeWarningIssued;

    public AdapterCounterReader(ILogger<AdapterCounterReader> logger)
    {
        _logger = logger;

        if (RowSize != ExpectedRowSize)
        {
            Interlocked.Exchange(ref _sizeWarningIssued, 1);
            _logger.LogError(
                "MIB_IF_ROW2 托管大小为 {Actual} 字节，与实测值 {Expected} 不一致，" +
                "字节计数将全部错位。请核对 NativeMethods.MIB_IF_ROW2 的字段顺序",
                RowSize,
                ExpectedRowSize);
        }
    }

    /// <summary>
    /// 托管侧 MIB_IF_ROW2 的大小。用于和原生 sizeof(MIB_IF_ROW2) 对照：
    /// 如果两者不一致，说明字段顺序/对齐有问题，必须先修结构体再谈数据准确性。
    /// </summary>
    public static int NativeRowStructSize => RowSize;

    public IReadOnlyList<AdapterCounterSample> Read()
    {
        uint status = NativeMethods.GetIfTable2(out IntPtr table);
        if (status != NativeMethods.ErrorSuccess)
        {
            throw new InvalidOperationException($"GetIfTable2 调用失败，Win32 错误码 {status}");
        }

        try
        {
            int count = Marshal.ReadInt32(table);
            if (count <= 0)
            {
                return Array.Empty<AdapterCounterSample>();
            }

            var list = new List<AdapterCounterSample>(count);
            IntPtr rowPointer = IntPtr.Add(table, RowArrayOffset);

            for (int i = 0; i < count; i++)
            {
                NativeMethods.MIB_IF_ROW2 row = Marshal.PtrToStructure<NativeMethods.MIB_IF_ROW2>(rowPointer);
                rowPointer = IntPtr.Add(rowPointer, RowSize);

                list.Add(new AdapterCounterSample(
                    row.InterfaceLuid,
                    row.InterfaceIndex,
                    row.Alias ?? string.Empty,
                    row.Description ?? string.Empty,
                    (int)row.Type,
                    row.OperStatus == OperStatusUp,
                    Math.Max(row.ReceiveLinkSpeed, row.TransmitLinkSpeed),
                    (row.InterfaceAndOperStatusFlags & FilterInterfaceFlag) != 0,
                    row.InOctets,
                    row.OutOctets));
            }

            ValidateLayout(list);
            return list;
        }
        finally
        {
            NativeMethods.FreeMibTable(table);
        }
    }

    /// <summary>
    /// 结构体布局的合理性自检。
    /// <para>
    /// 如果 MIB_IF_ROW2 与原生定义有任何一处字段错位，PtrToStructure <b>不会报错</b>，
    /// 只会安静地读出垃圾值。这里用"名称是否为空""ifType 是否在合理区间"当哨兵：
    /// 正常情况下 257 字符的 Alias 不可能是空串，ifType 也不会超过四位数。
    /// </para>
    /// </summary>
    private void ValidateLayout(List<AdapterCounterSample> rows)
    {
        if (Volatile.Read(ref _layoutWarningIssued) != 0)
        {
            return;
        }

        int suspicious = 0;
        foreach (AdapterCounterSample row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Name) || row.IfType <= 0 || row.IfType > 1000)
            {
                suspicious++;
            }
        }

        if (suspicious > 0)
        {
            Interlocked.Exchange(ref _layoutWarningIssued, 1);
            _logger.LogWarning(
                "MIB_IF_ROW2 解析结果可疑：{Suspicious}/{Total} 行的网卡名为空或 ifType 异常，" +
                "可能存在结构体布局不匹配。请运行 NetMonitor.Diag ifcheck 核对",
                suspicious,
                rows.Count);
        }
    }
}
