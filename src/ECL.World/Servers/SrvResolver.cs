// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;

namespace Ecl.World.Servers;

/// <summary>
/// Minecraft Java Edition 的 SRV 解析（<c>_minecraft._tcp.&lt;host&gt;</c>）。
/// Windows 使用系统 DNS 客户端；其他平台返回 null，由调用方回退到默认端口。
/// </summary>
internal static class SrvResolver
{
    private const ushort DnsTypeSrv = 33;
    private const int DnsFreeRecordList = 1;

    // DnsQuery 对 SRV 返回的 wDataLength 是 16（固定 SRV 字段的跨位数长度），
    // 不包含 DNS_RECORD 头与 x64 下 DNS_SRV_DATA 的对齐后总大小，不能拿 Marshal.SizeOf 比较它。
    private const int MinimumDnsSrvDataLength = 16;

    public static Task<ServerAddress?> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(host))
                {
                    return (ServerAddress?)null;
                }

                var queryName = $"_minecraft._tcp.{host.TrimEnd('.')}";
                var status = DnsQuery(queryName, DnsTypeSrv, 0, IntPtr.Zero, out var results, IntPtr.Zero);
                if (status != 0 || results == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return ParseRecords(results);
                }
                finally
                {
                    DnsFree(results, DnsFreeRecordList);
                }
            },
            cancellationToken);

    /// <summary>
    /// 读取 DnsQuery 返回的 DNS_RECORDW 单链表。DNS_SRV_DATA 的第一个字段是保留 DWORD，
    /// 之后才是目标主机指针；遗漏该字段会把保留值、填充与指针低位拼成无效地址。
    /// 该入口独立出来供结构布局与排序回归测试，不获得或释放 Windows 分配的内存。
    /// </summary>
    internal static ServerAddress? ParseRecords(IntPtr results)
    {
        var candidates = new List<(ushort Priority, ushort Weight, string Host, ushort Port)>();
        var recordSize = Marshal.SizeOf<DnsRecord>();
        var current = results;
        while (current != IntPtr.Zero)
        {
            var record = Marshal.PtrToStructure<DnsRecord>(current);
            if (record.Type == DnsTypeSrv && record.DataLength >= MinimumDnsSrvDataLength)
            {
                var dataPointer = IntPtr.Add(current, recordSize);
                var data = Marshal.PtrToStructure<DnsSrvData>(dataPointer);
                if (data.TargetName != IntPtr.Zero)
                {
                    var target = Marshal.PtrToStringUni(data.TargetName)?.TrimEnd('.');
                    if (!string.IsNullOrWhiteSpace(target))
                    {
                        candidates.Add((data.Priority, data.Weight, target, data.Port));
                    }
                }
            }

            current = record.Next;
        }

        var selected = candidates
            .OrderBy(candidate => candidate.Priority)
            .ThenByDescending(candidate => candidate.Weight)
            .FirstOrDefault();
        return selected.Host is null
            ? null
            : new ServerAddress(selected.Host, selected.Port);
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern int DnsQuery(
        string name,
        ushort type,
        uint options,
        IntPtr extra,
        out IntPtr results,
        IntPtr reserved);

    [DllImport("dnsapi.dll")]
    private static extern void DnsFree(IntPtr pointer, int freeType);

    [StructLayout(LayoutKind.Sequential)]
    internal struct DnsRecord
    {
        public IntPtr Next;
        public IntPtr Name;
        public ushort Type;
        public ushort DataLength;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DnsSrvData
    {
        /// <summary>DNS_SRV_DATA.dwReserved；必须位于指针之前才能匹配 Windows ABI。</summary>
        public uint Reserved;
        public IntPtr TargetName;
        public ushort Priority;
        public ushort Weight;
        public ushort Port;
        public ushort Padding;
    }
}
