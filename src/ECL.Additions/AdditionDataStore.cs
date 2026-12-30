// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>一个已安装且启用的数据扩展；仅描述受管的数据包，不提供可执行入口。</summary>
public sealed record InstalledDataAddition(
    AdditionId Id,
    ReleaseVersion Version,
    int DataSchemaVersion,
    string Directory);

/// <summary>
/// 数据扩展（Data Addition）的受控读取入口（ADR 0032 §3、ADR 0053）。数据包不运行代码，
/// 只通过安装记录中逐文件登记的路径、大小与 SHA-256 校验后读取；禁用、卸载或包文件被修改后
/// 读取立即失败，不回退到旧内容。
/// </summary>
public sealed class AdditionDataStore(AdditionStateStore stateStore) : IAdditionDataGateway
{
    public const long DefaultMaxBytes = 16 * 1024 * 1024;

    Task<Result<byte[]>> IAdditionDataGateway.ReadFileAsync(
        AdditionId additionId,
        string relativePath,
        CancellationToken cancellationToken) =>
        ReadFileAsync(additionId, relativePath, cancellationToken: cancellationToken);

    public Result<IReadOnlyList<InstalledDataAddition>> ListInstalled()
    {
        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<IReadOnlyList<InstalledDataAddition>>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，无法列出已安装数据扩展。",
                load.Error);
        }

        var data = load.Document.Additions
            .Where(item => item.Type == AdditionType.Data &&
                           item.Enabled &&
                           item.DataSchemaVersion is > 0)
            .OrderBy(item => item.Id.Value, StringComparer.Ordinal)
            .Select(item => new InstalledDataAddition(
                item.Id,
                item.Version,
                item.DataSchemaVersion!.Value,
                item.Directory))
            .ToArray();
        return Result<IReadOnlyList<InstalledDataAddition>>.Ok(data);
    }

    public async Task<Result<byte[]>> ReadFileAsync(
        AdditionId id,
        string relativePath,
        long maxBytes = DefaultMaxBytes,
        CancellationToken cancellationToken = default)
    {
        if (maxBytes <= 0 || maxBytes > DefaultMaxBytes)
        {
            return Result<byte[]>.Fail("additions.data_limit_invalid", "数据读取大小上限无效。");
        }

        if (!UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return Result<byte[]>.Fail("additions.data_path_invalid", "数据文件路径无效或越界。");
        }

        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<byte[]>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，拒绝读取数据扩展。",
                load.Error);
        }

        var record = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (record is null)
        {
            return Result<byte[]>.Fail("additions.not_installed", $"数据扩展 {id.Value} 未安装。");
        }

        if (record.Type != AdditionType.Data)
        {
            return Result<byte[]>.Fail("additions.not_data_addition", $"{id.Value} 不是数据扩展。");
        }

        if (!record.Enabled)
        {
            return Result<byte[]>.Fail("additions.disabled", $"数据扩展 {id.Value} 已禁用。");
        }

        if (record.DataSchemaVersion is not > 0)
        {
            return Result<byte[]>.Fail("additions.data_schema_missing", $"数据扩展 {id.Value} 未声明数据 schema。");
        }

        var file = record.Files.FirstOrDefault(item => string.Equals(
            item.Path.Replace('\\', '/'),
            normalized,
            StringComparison.OrdinalIgnoreCase));
        if (file is null)
        {
            return Result<byte[]>.Fail(
                "additions.data_file_not_listed",
                $"文件未在数据扩展 {id.Value} 的安装清单中登记：{normalized}");
        }

        if (file.Size < 0 || file.Size > maxBytes)
        {
            return Result<byte[]>.Fail("additions.data_too_large", "数据文件超出读取上限。");
        }

        string root;
        string path;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(record.Directory));
            path = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<byte[]>.Fail("additions.data_path_invalid", "数据文件路径无效。", exception.Message);
        }

        if (!UpdatePathSafety.IsContainedIn(root, path) || !File.Exists(path))
        {
            return Result<byte[]>.Fail("additions.data_file_missing", $"数据文件不存在：{normalized}");
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length != file.Size)
            {
                return Result<byte[]>.Fail("additions.data_size_mismatch", $"数据文件大小与安装清单不符：{normalized}");
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase)
                ? Result<byte[]>.Ok(bytes)
                : Result<byte[]>.Fail("additions.data_hash_mismatch", $"数据文件 SHA-256 与安装清单不符：{normalized}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Result<byte[]>.Fail("additions.data_unreadable", "读取数据文件失败。", exception.Message);
        }
    }
}
