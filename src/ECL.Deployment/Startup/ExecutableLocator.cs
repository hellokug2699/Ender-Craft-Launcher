// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Deployment.Startup;

/// <summary>
/// 解析“登录启动时应执行的程序”。只有稳定的可执行文件才能写进 Run 项：
/// 写 <c>dotnet ECL.dll</c> 之类的宿主路径会在升级或移动目录后失效，因此明确报告不支持。
/// </summary>
public interface IExecutableLocator
{
    /// <summary>可用于登录启动的绝对路径；不支持时返回 null。</summary>
    string? ResolveStartupExecutable();

    /// <summary>当前进程由 <c>dotnet.exe</c> 承载（开发构建 / CLI），没有稳定的启动入口。</summary>
    bool IsDotnetHosted { get; }
}

/// <summary>
/// 安装布局优先直达 <c>ECL.exe</c>（<c>current.json</c> 指向的激活版本或当前运行的 <c>ECL.exe</c>），
/// 不再绕道独立控制台 Bootstrapper，避免开机自启闪黑框和二次冷启延迟；
/// 升级后由 <c>AppUpdateService</c> 同步刷新自启路径，旧版本启动时也会由主程序无缝转交到新版本。
/// 仍然拒绝 <c>dotnet.exe</c> 宿主。
/// </summary>
public sealed class InstallExecutableLocator : IExecutableLocator
{
    public const string BootstrapperFileName = "ECL.Bootstrapper.exe";

    /// <summary>安装布局中 <c>versions\&lt;version&gt;\</c> 距安装根最多两级，再向上就是用户目录，不应继续探测。</summary>
    private const int MaxParentDepth = 3;

    private readonly string _baseDirectory;
    private readonly string? _processPath;
    private readonly Func<string, bool> _fileExists;
    private readonly Lazy<string?> _resolved;

    public InstallExecutableLocator(
        string? baseDirectory = null,
        string? processPath = null,
        Func<string, bool>? fileExists = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        _processPath = string.IsNullOrWhiteSpace(processPath) ? Environment.ProcessPath : processPath;
        _fileExists = fileExists ?? File.Exists;
        IsDotnetHosted = string.Equals(
            Path.GetFileNameWithoutExtension(_processPath),
            "dotnet",
            StringComparison.OrdinalIgnoreCase);
        _resolved = new Lazy<string?>(ResolveCore);
    }

    public bool IsDotnetHosted { get; }

    public string? ResolveStartupExecutable() => IsDotnetHosted ? null : _resolved.Value;

    private string? ResolveCore()
    {
        var directory = SafeFullPath(_baseDirectory);
        for (var depth = 0; depth <= MaxParentDepth && !string.IsNullOrEmpty(directory); depth++)
        {
            var currentFile = Path.Combine(directory, "current.json");
            if (_fileExists(currentFile))
            {
                try
                {
                    var layout = new UpdateLayout(directory);
                    var current = layout.ReadCurrentAsync().GetAwaiter().GetResult();
                    if (current.IsSuccess && current.Value?.ParsedVersion is { } version)
                    {
                        var activeExe = Path.Combine(
                            layout.GetVersionDirectory(version),
                            current.Value.Executable.Replace('/', Path.DirectorySeparatorChar));
                        if (_fileExists(activeExe))
                        {
                            return SafeFullPath(activeExe);
                        }
                    }
                }
                catch (Exception)
                {
                    // current.json 不可读时回退到当前进程可执行文件。
                }
            }

            var parent = Path.GetDirectoryName(directory);
            directory = string.IsNullOrEmpty(parent) ? string.Empty : parent;
        }

        if (!string.IsNullOrWhiteSpace(_processPath))
        {
            return SafeFullPath(_processPath);
        }

        directory = SafeFullPath(_baseDirectory);
        for (var depth = 0; depth <= MaxParentDepth && !string.IsNullOrEmpty(directory); depth++)
        {
            var candidate = Path.Combine(directory, BootstrapperFileName);
            if (_fileExists(candidate))
            {
                return candidate;
            }

            var parent = Path.GetDirectoryName(directory);
            directory = string.IsNullOrEmpty(parent) ? string.Empty : parent;
        }

        return null;
    }

    private static string? SafeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
