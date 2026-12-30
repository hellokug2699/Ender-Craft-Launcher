// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Threading;
using Ecl.Additions;
using Ecl.Core;
using Microsoft.Win32;

namespace Ecl.App.Services;

/// <summary>
/// 宿主受控的用户文件选择与导入网关（阶段 2 前置）：在主 UI 线程弹出原生 OpenFileDialog，
/// 按扩展声明的允许扩展名与大小上限有界读取选定字节，仅向 Broker 返回文件内容与脱敏文件名，
/// 绝不向隔离 Addition 暴露用户磁盘绝对路径或目录浏览权限。
/// </summary>
public sealed class HostManagedFileImportGateway(Dispatcher dispatcher) : IAdditionFileImportGateway
{
    public async Task<Result<AdditionImportedFile>> ImportAsync(
        AdditionId caller,
        string? title,
        IReadOnlyList<string>? allowedExtensions,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveMax = Math.Clamp(maxBytes, 1, AdditionResourceBroker.MaxImportBytes);
        var dialogTitle = string.IsNullOrWhiteSpace(title)
            ? $"选择要导入到 {caller.Value} 的本地文件"
            : title.Trim();
        var filter = BuildFilter(allowedExtensions);

        string? selectedPath;
        try
        {
            selectedPath = await dispatcher.InvokeAsync(() =>
            {
                var dialog = new OpenFileDialog
                {
                    Title = dialogTitle,
                    Filter = filter,
                    CheckFileExists = true,
                    CheckPathExists = true,
                    Multiselect = false,
                    DereferenceLinks = false,
                };
                var owner = Application.Current?.MainWindow;
                var accepted = owner is { IsLoaded: true } ? dialog.ShowDialog(owner) : dialog.ShowDialog();
                return accepted == true ? dialog.FileName : null;
            }, DispatcherPriority.Normal, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Result<AdditionImportedFile>.Fail("additions.file_import_cancelled", "用户取消了文件选择。");
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Result<AdditionImportedFile>.Fail("additions.file_import_dialog_failed", "无法打开系统文件选择对话框。", exception.Message);
        }

        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return Result<AdditionImportedFile>.Fail("additions.file_import_cancelled", "用户未选择文件。");
        }

        try
        {
            var info = new FileInfo(selectedPath);
            if (!info.Exists)
            {
                return Result<AdditionImportedFile>.Fail("additions.file_import_missing", "所选文件不存在。");
            }

            if (info.Length == 0 || info.Length > effectiveMax)
            {
                return Result<AdditionImportedFile>.Fail(
                    "additions.file_import_too_large",
                    $"所选文件大小为 {info.Length} 字节，超出 1–{effectiveMax} 字节允许范围。");
            }

            var buffer = new byte[info.Length];
            await using var stream = new FileStream(
                info.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            var content = offset == buffer.Length ? buffer : buffer[..offset];
            var fileName = Path.GetFileName(info.Name);
            var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
            return Result<AdditionImportedFile>.Ok(new AdditionImportedFile(content, fileName, extension));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionImportedFile>.Fail("additions.file_import_read_failed", "无法读取所选本地文件。", exception.Message);
        }
    }

    private static string BuildFilter(IReadOnlyList<string>? allowedExtensions)
    {
        if (allowedExtensions is null || allowedExtensions.Count == 0)
        {
            return "All Files (*.*)|*.*";
        }

        var patterns = allowedExtensions
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => $"*.{item.Trim().TrimStart('.').ToLowerInvariant()}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return patterns.Length == 0
            ? "All Files (*.*)|*.*"
            : $"Allowed Files ({string.Join(", ", patterns)})|{string.Join(';', patterns)}";
    }
}
