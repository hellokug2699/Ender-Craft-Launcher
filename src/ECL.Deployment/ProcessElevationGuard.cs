// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ecl.Deployment;

public enum ProcessElevationStatus
{
    Standard,
    Elevated,
    Unknown,
}

/// <summary>
/// 检查当前进程令牌，而不是用户名、账户组或启动方式。
/// 只有 Windows 实际返回的标准令牌才允许 ECL 继续；无法确认时同样停止。
/// </summary>
public static class ProcessElevationGuard
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;

    public const string ElevatedTitle = "ECL 不接受使用管理员身份启动";
    public const string ElevatedImpact = "过度授权可能会造成意外的后果";
    public const string ElevatedRecovery = "请以正常形式启动 ECL";
    public const string UnknownMessage =
        "无法确认当前启动权限。ECL 已停止，请以正常形式重新启动；若仍被拒绝，请重启 Windows 后再试。";

    public static ProcessElevationStatus InspectCurrentProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ProcessElevationStatus.Standard;
        }

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token) || token is null)
        {
            token?.Dispose();
            return ProcessElevationStatus.Unknown;
        }

        try
        {
            var elevation = new TokenElevation();
            var size = (uint)Marshal.SizeOf<TokenElevation>();
            if (!GetTokenInformation(
                    token,
                    TokenElevationClass,
                    out elevation,
                    size,
                    out var returned)
                || returned < size)
            {
                return ProcessElevationStatus.Unknown;
            }

            return elevation.TokenIsElevated == 0
                ? ProcessElevationStatus.Standard
                : ProcessElevationStatus.Elevated;
        }
        catch (Exception exception) when (exception is Win32Exception or MarshalDirectiveException)
        {
            return ProcessElevationStatus.Unknown;
        }
        finally
        {
            token.Dispose();
        }
    }

    public static string? GetRejectionMessage(ProcessElevationStatus status) => status switch
    {
        ProcessElevationStatus.Standard => null,
        ProcessElevationStatus.Elevated => ElevatedMessage,
        _ => UnknownMessage,
    };

    public static string ElevatedMessage =>
        $"{ElevatedTitle}{Environment.NewLine}{ElevatedImpact}{Environment.NewLine}{ElevatedRecovery}";

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out SafeTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeTokenHandle tokenHandle,
        int tokenInformationClass,
        out TokenElevation tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly struct TokenElevation
    {
        public readonly uint TokenIsElevated;
    }

    private sealed class SafeTokenHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeTokenHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
