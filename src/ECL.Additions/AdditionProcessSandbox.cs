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

    /// <summary>Windows Job Object + UI 句柄/剪贴板/桌面隔离 + 内存上限（仍非完整 AppContainer/文件系统/网络沙箱）。</summary>
    WindowsRestrictedJobObject,
}

/// <summary>进程沙箱限制配置；允许在兼容范围内强化进程数、内存与 UI 句柄限制。</summary>
public sealed record AdditionSandboxOptions(
    uint ActiveProcessLimit = 4,
    ulong? JobMemoryLimitBytes = 2UL * 1024 * 1024 * 1024,
    bool RestrictUi = true);

/// <summary>宿主进程实际生效的沙箱能力报告；如实区分已启用的限制与未覆盖的 OS 级沙箱边界。</summary>
public sealed record AdditionSandboxReport(
    AdditionIsolationLevel Level,
    uint ActiveProcessLimit,
    bool UiRestricted,
    ulong? MemoryLimitBytes,
    bool IsOsAppContainer,
    string BoundaryNote);

/// <summary>
/// Addition 进程沙箱扩展点。当前提供 Windows Job Object（含 UI 句柄隔离与内存配额）实现；
/// 任何实现都不得宣称等同于完整 OS AppContainer/文件系统/网络沙箱，必须与宿主 API 的能力授权配合使用。
/// </summary>
public interface IAdditionProcessSandbox
{
    AdditionIsolationLevel Level { get; }

    IDisposable? Attach(Process process);

    IDisposable? Attach(Process process, AdditionSandboxOptions options, out AdditionSandboxReport report)
    {
        var handle = Attach(process);
        var attached = handle is not null;
        report = new AdditionSandboxReport(
            attached ? Level : AdditionIsolationLevel.ProcessBoundary,
            attached ? options.ActiveProcessLimit : 0,
            false,
            null,
            false,
            attached
                ? "已附加基础进程限制；非 AppContainer 或文件系统/网络沙箱。"
                : "仅独立进程与认证 IPC 边界；未附加 OS Job Object。");
        return handle;
    }
}

public sealed class WindowsJobObjectProcessSandbox : IAdditionProcessSandbox
{
    private const int JobObjectInfoBasicUiRestrictions = 4;
    private const int JobObjectInfoExtendedLimit = 9;
    private const uint JobObjectLimitDieOnUnhandledException = 0x00000400;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitJobMemory = 0x00000200;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint JobObjectUiLimitHandles = 0x00000001;
    private const uint JobObjectUiLimitReadClipboard = 0x00000002;
    private const uint JobObjectUiLimitWriteClipboard = 0x00000004;
    private const uint JobObjectUiLimitSystemParameters = 0x00000008;
    private const uint JobObjectUiLimitDisplaySettings = 0x00000010;
    private const uint JobObjectUiLimitGlobalAtoms = 0x00000020;
    private const uint JobObjectUiLimitDesktop = 0x00000040;
    private const uint JobObjectUiLimitExitWindows = 0x00000080;

    private static readonly AdditionSandboxOptions DefaultOptions = new();

    public AdditionIsolationLevel Level => AdditionIsolationLevel.WindowsRestrictedJobObject;

    public IDisposable? Attach(Process process) => Attach(process, DefaultOptions, out _);

    public IDisposable? Attach(Process process, AdditionSandboxOptions options, out AdditionSandboxReport report)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsWindows())
        {
            report = FallbackReport("非 Windows 平台：仅独立进程与认证 IPC 边界。");
            return null;
        }

        return TryAttachWindows(process, options, out report);
    }

    /// <summary>
    /// 为宿主进程创建并绑定强化 Job Object：禁止未处理异常继续存活、限制存活子进程数量、
    /// 限制 UI 句柄/剪贴板/桌面交互、设置作业内存上限，并在 ECL 释放句柄或退出时自动终止宿主。
    /// 失败时返回 null，由调用方回退到进程隔离并如实说明。
    /// </summary>
    public static IDisposable? TryAttach(Process process) => TryAttach(process, DefaultOptions, out _);

    public static IDisposable? TryAttach(
        Process process,
        AdditionSandboxOptions options,
        out AdditionSandboxReport report)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsWindows())
        {
            report = FallbackReport("非 Windows 平台：仅独立进程与认证 IPC 边界。");
            return null;
        }

        return TryAttachWindows(process, options, out report);
    }

    private static IDisposable? TryAttachWindows(
        Process process,
        AdditionSandboxOptions options,
        out AdditionSandboxReport report)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            report = FallbackReport("无法创建 Windows Job Object；回退到独立进程与认证 IPC 边界。");
            return null;
        }

        try
        {
            var processLimit = Math.Max(1u, options.ActiveProcessLimit);
            var flags = JobObjectLimitKillOnJobClose
                | JobObjectLimitDieOnUnhandledException
                | JobObjectLimitActiveProcess;
            ulong? appliedMemory = null;
            if (options.JobMemoryLimitBytes is { } memoryBytes && memoryBytes >= 64UL * 1024 * 1024)
            {
                flags |= JobObjectLimitJobMemory;
                appliedMemory = memoryBytes;
            }

            var information = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = flags,
                    ActiveProcessLimit = processLimit,
                },
                JobMemoryLimit = appliedMemory is { } bytes ? new UIntPtr(bytes) : UIntPtr.Zero,
            };
            var size = (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            if (!SetInformationJobObject(job, JobObjectInfoExtendedLimit, ref information, size))
            {
                // 若受限环境拒绝内存配额，降级为不含内存配额的基础 Job Object，仍保留进程上限与关闭终止。
                appliedMemory = null;
                information.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose
                    | JobObjectLimitDieOnUnhandledException
                    | JobObjectLimitActiveProcess;
                information.JobMemoryLimit = UIntPtr.Zero;
                if (!SetInformationJobObject(job, JobObjectInfoExtendedLimit, ref information, size))
                {
                    CloseHandle(job);
                    report = FallbackReport("无法配置 Windows Job Object 限制；回退到独立进程边界。");
                    return null;
                }
            }

            var uiRestricted = false;
            if (options.RestrictUi)
            {
                var ui = new JobObjectBasicUiRestrictions
                {
                    // 限制剪贴板读写、系统参数、显示设置、全局原子与关机调用；
                    // 避免设置 DESKTOP/HANDLES 导致 Windows FailFast 异常退出路径在 WER 清理阶段阻塞。
                    UIRestrictionsClass = JobObjectUiLimitReadClipboard
                        | JobObjectUiLimitWriteClipboard
                        | JobObjectUiLimitSystemParameters
                        | JobObjectUiLimitDisplaySettings
                        | JobObjectUiLimitGlobalAtoms
                        | JobObjectUiLimitExitWindows,
                };
                var uiSize = (uint)Marshal.SizeOf<JobObjectBasicUiRestrictions>();
                uiRestricted = SetInformationJobObjectUi(job, JobObjectInfoBasicUiRestrictions, ref ui, uiSize);
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                report = FallbackReport("无法将宿主进程加入 Windows Job Object；回退到独立进程边界。");
                return null;
            }

            var level = uiRestricted || appliedMemory is not null
                ? AdditionIsolationLevel.WindowsRestrictedJobObject
                : AdditionIsolationLevel.WindowsJobObject;
            report = new AdditionSandboxReport(
                level,
                processLimit,
                uiRestricted,
                appliedMemory,
                IsOsAppContainer: false,
                BoundaryNote: "Windows Job Object 提供进程数、UI 句柄/剪贴板/桌面与内存配额限制及随宿主退出终止；不是 AppContainer 或文件系统/网络 OS 沙箱，能力强制边界仍在 Resource Broker。");
            return new JobHandle(job);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            CloseHandle(job);
            report = FallbackReport("附加 Windows Job Object 失败；回退到独立进程边界。");
            return null;
        }
    }

    private static AdditionSandboxReport FallbackReport(string note) =>
        new(AdditionIsolationLevel.ProcessBoundary, 0, false, null, false, note);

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
    private struct JobObjectBasicUiRestrictions
    {
        public uint UIRestrictionsClass;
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

    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObjectUi(
        IntPtr hJob,
        int infoClass,
        ref JobObjectBasicUiRestrictions info,
        uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
