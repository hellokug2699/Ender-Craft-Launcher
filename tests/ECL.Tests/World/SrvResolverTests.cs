// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using Ecl.World.Servers;
using Xunit;

namespace Ecl.Tests.World;

/// <summary>
/// Windows DNS_SRV_DATA 的原生 ABI 回归：包含前置 dwReserved、目标主机指针与端口位置。
/// 2026-12-26 的 AccessViolationException 正是遗漏 dwReserved 后读取了无效指针。
/// </summary>
public sealed class SrvResolverTests
{
    [Fact]
    public void NativeSrvStructuresMatchWindowsAbiLayout()
    {
        var pointerSize = IntPtr.Size;

        Assert.Equal(pointerSize == 8 ? 24 : 16, Marshal.SizeOf<SrvResolver.DnsRecord>());
        Assert.Equal(pointerSize == 8 ? 16 : 8, (int)Marshal.OffsetOf<SrvResolver.DnsRecord>(nameof(SrvResolver.DnsRecord.Type)));
        Assert.Equal(pointerSize == 8 ? 18 : 10, (int)Marshal.OffsetOf<SrvResolver.DnsRecord>(nameof(SrvResolver.DnsRecord.DataLength)));
        Assert.Equal(pointerSize == 8 ? 24 : 16, Marshal.SizeOf<SrvResolver.DnsSrvData>());
        Assert.Equal(0, (int)Marshal.OffsetOf<SrvResolver.DnsSrvData>(nameof(SrvResolver.DnsSrvData.Reserved)));
        Assert.Equal(pointerSize, (int)Marshal.OffsetOf<SrvResolver.DnsSrvData>(nameof(SrvResolver.DnsSrvData.TargetName)));
        Assert.Equal(pointerSize * 2, (int)Marshal.OffsetOf<SrvResolver.DnsSrvData>(nameof(SrvResolver.DnsSrvData.Priority)));
    }

    [Fact]
    public void ParseRecordsReadsTargetAfterReservedFieldAndChoosesLowestPriorityThenHighestWeight()
    {
        var allocations = new List<IntPtr>();
        try
        {
            var slow = AllocateRecord(
                allocations,
                next: IntPtr.Zero,
                type: 33,
                target: "slow.example.test.",
                priority: 20,
                weight: 100,
                port: 25565,
                reserved: 0xDEADBEEF);
            var lowWeight = AllocateRecord(
                allocations,
                next: slow,
                type: 33,
                target: "low-weight.example.test.",
                priority: 10,
                weight: 5,
                port: 25570,
                reserved: 0xCAFEBABE);
            var chosen = AllocateRecord(
                allocations,
                next: lowWeight,
                type: 33,
                target: "chosen.example.test.",
                priority: 10,
                weight: 50,
                port: 25571,
                reserved: 0x12345678);

            var result = SrvResolver.ParseRecords(chosen);

            Assert.Equal(new ServerAddress("chosen.example.test", 25571), result);
        }
        finally
        {
            foreach (var allocation in allocations)
            {
                Marshal.FreeHGlobal(allocation);
            }
        }
    }

    [Fact]
    public void ParseRecordsIgnoresWrongTypeTruncatedDataAndNullTarget()
    {
        var allocations = new List<IntPtr>();
        try
        {
            var valid = AllocateRecord(
                allocations,
                next: IntPtr.Zero,
                type: 33,
                target: "valid.example.test.",
                priority: 0,
                weight: 0,
                port: 25580,
                reserved: 7);
            var nullTarget = AllocateRecord(
                allocations,
                next: valid,
                type: 33,
                target: null,
                priority: 0,
                weight: 100,
                port: 25581,
                reserved: 7);
            var truncated = AllocateRecord(
                allocations,
                next: nullTarget,
                type: 33,
                target: "truncated.example.test.",
                priority: 0,
                weight: 100,
                port: 25582,
                reserved: 7,
                dataLengthOverride: 8);
            var wrongType = AllocateRecord(
                allocations,
                next: truncated,
                type: 5,
                target: "not-srv.example.test.",
                priority: 0,
                weight: 100,
                port: 25583,
                reserved: 7);

            var result = SrvResolver.ParseRecords(wrongType);

            Assert.Equal(new ServerAddress("valid.example.test", 25580), result);
        }
        finally
        {
            foreach (var allocation in allocations)
            {
                Marshal.FreeHGlobal(allocation);
            }
        }
    }

    private static IntPtr AllocateRecord(
        List<IntPtr> allocations,
        IntPtr next,
        ushort type,
        string? target,
        ushort priority,
        ushort weight,
        ushort port,
        uint reserved,
        ushort? dataLengthOverride = null)
    {
        var recordSize = Marshal.SizeOf<SrvResolver.DnsRecord>();
        var dataSize = Marshal.SizeOf<SrvResolver.DnsSrvData>();
        var block = Marshal.AllocHGlobal(recordSize + dataSize);
        allocations.Add(block);
        var zeroes = new byte[recordSize + dataSize];
        Marshal.Copy(zeroes, 0, block, zeroes.Length);

        var record = new SrvResolver.DnsRecord
        {
            Next = next,
            Name = IntPtr.Zero,
            Type = type,
            // Windows 返回的 SRV wDataLength 固定为 16，不等于 x64 原生结构体总大小 24。
            DataLength = dataLengthOverride ?? 16,
            Flags = 0,
        };
        Marshal.StructureToPtr(record, block, fDeleteOld: false);

        var targetPointer = target is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(target);
        if (targetPointer != IntPtr.Zero)
        {
            allocations.Add(targetPointer);
        }

        var data = new SrvResolver.DnsSrvData
        {
            Reserved = reserved,
            TargetName = targetPointer,
            Priority = priority,
            Weight = weight,
            Port = port,
            Padding = 0,
        };
        Marshal.StructureToPtr(data, IntPtr.Add(block, recordSize), fDeleteOld: false);
        return block;
    }
}
