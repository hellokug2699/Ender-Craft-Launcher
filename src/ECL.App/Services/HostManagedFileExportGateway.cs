// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using Ecl.Additions;
using Ecl.Core;
using Microsoft.Win32;

namespace Ecl.App.Services;

/// <summary>
/// 宿主受控的文件导出与显式确认替换网关（ADR 0068 §4）：
/// 导出为新文件与替换源文件严格分离；破坏性替换必须校验预期源文件 SHA-256 指纹并在同卷原子替换前保留回退副本，
/// 绝不向扩展暴露宿主绝对路径。
/// </summary>
public sealed class HostManagedFileExportGateway(Dispatcher dispatcher) : IAdditionFileExportGateway
{
    public async Task<Result<string>> ExportAsync(
        AdditionId caller,
        string action,
        string workspaceFileAbsolutePath,
        string? suggestedFileName,
        string? title,
        string? expectedSourceSha256,
        bool confirmDestructiveReplace,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceFileAbsolutePath) || !File.Exists(workspaceFileAbsolutePath))
        {
            return Result<string>.Fail("export.source_missing", "工作区导出文件不存在。");
        }

        string? destination = null;
        var extension = Path.GetExtension(suggestedFileName ?? workspaceFileAbsolutePath);
        await dispatcher.InvokeAsync(() =>
        {
            if (action == "replace")
            {
                var open = new OpenFileDialog
                {
                    Title = string.IsNullOrWhiteSpace(title) ? "选择要确认替换的源文件" : title,
                    FileName = Path.GetFileName(suggestedFileName ?? string.Empty),
                    CheckFileExists = true,
                    Multiselect = false,
                };
                if (open.ShowDialog() == true)
                {
                    destination = open.FileName;
                }
            }
            else
            {
                var save = new SaveFileDialog
                {
                    Title = string.IsNullOrWhiteSpace(title) ? "导出为新文件" : title,
                    FileName = Path.GetFileName(suggestedFileName ?? Path.GetFileName(workspaceFileAbsolutePath)),
                    DefaultExt = extension,
                    OverwritePrompt = true,
                };
                if (save.ShowDialog() == true)
                {
                    destination = save.FileName;
                }
            }
        }, DispatcherPriority.Normal, cancellationToken).Task.ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(destination))
        {
            return Result<string>.Fail("export.cancelled", "用户已取消文件导出。");
        }

        var outputBytes = await File.ReadAllBytesAsync(workspaceFileAbsolutePath, cancellationToken).ConfigureAwait(false);
        var outputSha = Convert.ToHexStringLower(SHA256.HashData(outputBytes));

        if (action == "replace")
        {
            if (!confirmDestructiveReplace)
            {
                return Result<string>.Fail("export.replace_unconfirmed", "破坏性替换未获得用户明确确认。");
            }

            if (string.IsNullOrWhiteSpace(expectedSourceSha256) || !File.Exists(destination))
            {
                return Result<string>.Fail("export.source_fingerprint_required", "替换源文件前必须提供源文件 SHA-256 指纹以检测外部修改。");
            }

            var currentSource = await File.ReadAllBytesAsync(destination, cancellationToken).ConfigureAwait(false);
            var actualSourceSha = Convert.ToHexStringLower(SHA256.HashData(currentSource));
            if (!string.Equals(actualSourceSha, expectedSourceSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Result<string>.Fail(
                    "export.source_conflict",
                    "源文件在编辑期间已被外部修改，已中止破坏性替换；请改用“导出为新文件”。");
            }

            var backupPath = $"{destination}.ecl-backup-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            var tempTarget = $"{destination}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tempTarget, outputBytes, cancellationToken).ConfigureAwait(false);
                File.Replace(tempTarget, destination, backupPath, ignoreMetadataErrors: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TryDelete(tempTarget);
                return Result<string>.Fail("export.replace_failed", "安全替换源文件失败，源文件未丢失。", exception.Message);
            }

            return Result<string>.Ok(JsonSerializer.Serialize(
                new
                {
                    mode = "replace",
                    displayName = Path.GetFileName(destination),
                    size = outputBytes.LongLength,
                    sha256 = outputSha,
                    backupCreated = File.Exists(backupPath),
                },
                AdditionRuntimeProtocol.JsonOptions));
        }

        var stage = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(stage, outputBytes, cancellationToken).ConfigureAwait(false);
            File.Move(stage, destination, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(stage);
            return Result<string>.Fail("export.write_failed", "导出新文件失败。", exception.Message);
        }

        return Result<string>.Ok(JsonSerializer.Serialize(
            new
            {
                mode = "export",
                displayName = Path.GetFileName(destination),
                size = outputBytes.LongLength,
                sha256 = outputSha,
            },
            AdditionRuntimeProtocol.JsonOptions));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
