// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ecl.Additions;

public enum AdditionIsolationLevel
{
    /// <summary>独立进程 + 认证 IPC + 宿主 API 强制检查（不是 OS 沙箱）。</summary>
    ProcessBoundary,

    /// <summary>额外使用 Windows Job Object 限制子进程创建并在句柄关闭时终止宿主进程。</summary>
    WindowsJobObject,
}

/// <summary>
/// Addition 进程沙箱扩展点。当前提供 Windows Job Object 基础实现（最小权限、可扩展为 AppContainer 等更强限制）；
/// 任何实现都不得宣称等同于完整 OS 沙箱，必须与宿主 API 的能力授权配合使用。
/// </summary>
public interface IAdditionProcessSandbox
{
    AdditionIsolationLevel Level { get; }

    IDisposable? Attach(Process process);
}

public sealed class WindowsJobObjectProcessSandbox : IAdditionProcessSandbox
{
    private const int JobObjectInfoExtendedLimit = 9;
    private const uint JobObjectLimitDieOnUnhandledException = 0x00000400;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint MaxActiveProcesses = 4;

    public AdditionIsolationLevel Level => AdditionIsolationLevel.WindowsJobObject;

    public IDisposable? Attach(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        return OperatingSystem.IsWindows() ? TryAttachWindows(process) : null;
    }

    /// <summary>
    /// 为宿主进程创建并绑定 Job Object：禁止未处理异常继续存活、限制存活子进程数量，
    /// 并在 ECL 释放句柄或退出时自动终止宿主。失败时返回 null，由调用方回退到进程隔离并如实说明。
    /// </summary>
    public static IDisposable? TryAttach(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var information = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                        | JobObjectLimitDieOnUnhandledException
                        | JobObjectLimitActiveProcess,
                    ActiveProcessLimit = MaxActiveProcesses,
                },
            };
            var size = (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            if (!SetInformationJobObject(job, JobObjectInfoExtendedLimit, ref information, size))
            {
                CloseHandle(job);
                return null;
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return null;
            }

            return new JobHandle(job);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            CloseHandle(job);
            return null;
        }
    }

    private static IDisposable? TryAttachWindows(Process process) => TryAttach(process);

    private sealed class JobHandle(IntPtr handle) : IDisposable
    {
        private IntPtr _handle = handle;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (current != IntPtr.Zero)
            {
                CloseHandle(current);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoClass,
        ref JobObjectExtendedLimitInformation info,
        uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
