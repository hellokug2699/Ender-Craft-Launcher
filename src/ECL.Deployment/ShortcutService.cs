// SPDX-License-Identifier: GPL-3.0-only

using System.Reflection;
using System.Runtime.InteropServices;
using Ecl.Core;

namespace Ecl.Deployment;

/// <summary>
/// Windows 桌面与开始菜单快捷方式管理。直接指向激活版本的 <c>ECL.exe</c>，
/// 不经过控制台 Bootstrapper，避免启动延迟与黑框停留。
/// </summary>
public static class ShortcutService
{
    public const string ShortcutFileName = "Ender Craft Launcher.lnk";
    public const string DefaultDescription = "Ender Craft Launcher";

    public static string GetDesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutFileName);

    public static string GetStartMenuShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutFileName);

    public static Result<string> CreateShortcut(
        string shortcutPath,
        string targetExecutable,
        string? workingDirectory = null,
        string? description = null,
        string? iconPath = null,
        string? arguments = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Result<string>.Fail("shortcut.unsupported_os", "仅 Windows 支持创建 .lnk 快捷方式。");
        }

        if (string.IsNullOrWhiteSpace(shortcutPath) || string.IsNullOrWhiteSpace(targetExecutable))
        {
            return Result<string>.Fail("shortcut.invalid_args", "快捷方式路径或目标可执行文件路径不能为空。");
        }

        try
        {
            var fullShortcut = Path.GetFullPath(shortcutPath);
            var fullTarget = Path.GetFullPath(targetExecutable);
            var fullWorkingDir = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(fullTarget) ?? string.Empty
                : Path.GetFullPath(workingDirectory);
            var fullIcon = string.IsNullOrWhiteSpace(iconPath) ? fullTarget : Path.GetFullPath(iconPath);

            var parent = Path.GetDirectoryName(fullShortcut);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return Result<string>.Fail("shortcut.shell_unavailable", "系统未提供 WScript.Shell 组件，无法创建快捷方式。");
            }

            object? shell = null;
            object? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                if (shell is null)
                {
                    return Result<string>.Fail("shortcut.shell_unavailable", "无法初始化 WScript.Shell 组件。");
                }

                shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    binder: null,
                    target: shell,
                    args: [fullShortcut]);
                if (shortcut is null)
                {
                    return Result<string>.Fail("shortcut.create_failed", "无法创建快捷方式对象。");
                }

                var shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [fullTarget]);
                if (!string.IsNullOrWhiteSpace(arguments))
                {
                    shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, [arguments]);
                }

                shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [fullWorkingDir]);
                shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, [description ?? DefaultDescription]);
                shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [$"{fullIcon},0"]);
                shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                return Result<string>.Ok(fullShortcut);
            }
            finally
            {
                if (shortcut is not null && Marshal.IsComObject(shortcut))
                {
                    Marshal.FinalReleaseComObject(shortcut);
                }

                if (shell is not null && Marshal.IsComObject(shell))
                {
                    Marshal.FinalReleaseComObject(shell);
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or COMException or TargetInvocationException or InvalidOperationException)
        {
            return Result<string>.Fail("shortcut.create_failed", $"创建快捷方式失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 在桌面创建直启指定实例的快捷方式（通过 <c>--launch-instance &lt;id&gt;</c> 启动 ECL 并立即拉起该实例）。
    /// </summary>
    public static Result<string> CreateInstanceDesktopShortcut(
        string instanceName,
        string instanceId,
        string targetExecutable,
        string? iconPath = null)
    {
        if (string.IsNullOrWhiteSpace(instanceName) || string.IsNullOrWhiteSpace(instanceId))
        {
            return Result<string>.Fail("shortcut.invalid_args", "实例名称与 ID 不能为空。");
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = new string(instanceName.Trim()
            .Select(ch => invalidChars.Contains(ch) ? '_' : ch)
            .ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = instanceId;
        }

        var shortcutPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            $"{sanitized} (ECL).lnk");
        return CreateShortcut(
            shortcutPath,
            targetExecutable,
            description: $"启动 Minecraft 实例：{instanceName}",
            iconPath: iconPath,
            arguments: $"--launch-instance \"{instanceId}\"");
    }

    /// <summary>
    /// 静默刷新已存在的桌面/开始菜单 ECL 快捷方式，使其在应用内更新后直接指向新版本 <c>ECL.exe</c>。
    /// 不会凭空新建用户未勾选的快捷方式。
    /// </summary>
    public static int RefreshExistingShortcuts(string targetExecutable)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(targetExecutable) || !File.Exists(targetExecutable))
        {
            return 0;
        }

        var updated = 0;
        foreach (var path in new[] { GetDesktopShortcutPath(), GetStartMenuShortcutPath() })
        {
            if (File.Exists(path) && CreateShortcut(path, targetExecutable).IsSuccess)
            {
                updated++;
            }
        }

        return updated;
    }

    /// <summary>删除标准桌面/开始菜单快捷方式以及安装清单记录的快捷方式。</summary>
    public static int RemoveShortcuts(IEnumerable<string>? extraPaths = null, IProgress<string>? log = null)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindows())
        {
            var desktop = GetDesktopShortcutPath();
            if (!string.IsNullOrWhiteSpace(desktop))
            {
                candidates.Add(desktop);
            }

            var startMenu = GetStartMenuShortcutPath();
            if (!string.IsNullOrWhiteSpace(startMenu))
            {
                candidates.Add(startMenu);
            }
        }

        if (extraPaths is not null)
        {
            foreach (var path in extraPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    candidates.Add(path);
                }
            }
        }

        var removed = 0;
        foreach (var path in candidates)
        {
            try
            {
                if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                {
                    continue;
                }

                File.Delete(path);
                removed++;
                log?.Report($"已删除快捷方式：{path}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                log?.Report($"删除快捷方式失败：{path}（{exception.Message}）");
            }
        }

        return removed;
    }
}
