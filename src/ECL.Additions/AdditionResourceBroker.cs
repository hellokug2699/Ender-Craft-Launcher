// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>
/// 受控资源访问入口（ADR 0055 §11）：隔离 Addition 宿主进程只能通过它读写自己的数据目录。
/// 每次调用都重新读取安装与授权记录，并检查调用者身份、能力授予、目标路径与大小限制；
/// 撤销授权后后续调用立即被拒绝。此入口不是操作系统沙箱，扩展仍与 ECL 以同一用户权限运行。
/// </summary>
public sealed class AdditionResourceBroker(
    AdditionStateStore stateStore,
    AdditionCapabilityManager capabilityManager,
    string additionsRoot)
{
    public const long MaxSelfDataFileBytes = AdditionRuntimeProtocol.MaxDataBytes;
    public const int MaxReadBytes = AdditionRuntimeProtocol.MaxDataBytes;

    public string AdditionsRoot { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(additionsRoot));

    public async Task<AdditionHostDataResult> ReadSelfDataAsync(
        AdditionId id,
        string? relativePath,
        CancellationToken cancellationToken = default)
    {
        var resolved = Resolve(id, relativePath, AdditionCapabilityOperations.Read);
        if (!resolved.IsSuccess)
        {
            return Fail(resolved.Error!);
        }

        var (path, _) = resolved.Value;
        try
        {
            if (!File.Exists(path))
            {
                return new AdditionHostDataResult(false, "additions.data_missing", "扩展数据文件不存在。");
            }

            if (new FileInfo(path).Length > MaxReadBytes)
            {
                return new AdditionHostDataResult(false, "additions.data_too_large", "扩展数据文件超出读取上限。");
            }

            var content = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return new AdditionHostDataResult(true, Content: content);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new AdditionHostDataResult(false, "additions.data_unreadable", $"读取扩展数据失败：{exception.Message}");
        }
    }

    public async Task<AdditionHostDataResult> WriteSelfDataAsync(
        AdditionId id,
        string? relativePath,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > MaxSelfDataFileBytes)
        {
            return new AdditionHostDataResult(false, "additions.data_too_large", "扩展数据超出写入上限。");
        }

        var resolved = Resolve(id, relativePath, AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create);
        if (!resolved.IsSuccess)
        {
            return Fail(resolved.Error!);
        }

        var (path, directory) = resolved.Value;
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            return new AdditionHostDataResult(true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temporary);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return new AdditionHostDataResult(false, "additions.data_write_failed", $"写入扩展数据失败：{exception.Message}");
        }
    }

    private Result<(string Path, string Directory)> Resolve(
        AdditionId id,
        string? relativePath,
        AdditionCapabilityOperations operation)
    {
        if (!UpdatePathSafety.TryNormalizeRelativePath(relativePath, out var normalized))
        {
            return Result<(string, string)>.Fail(
                "additions.data_path_invalid",
                "扩展数据路径无效或越界。");
        }

        var load = stateStore.Load();
        if (load.IsCorrupt)
        {
            return Result<(string, string)>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，拒绝资源访问。",
                load.Error);
        }

        var installed = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (installed is null)
        {
            return Result<(string, string)>.Fail(
                "additions.not_installed",
                $"扩展 {id.Value} 未安装。");
        }

        var capabilityId = operation == AdditionCapabilityOperations.Read
            ? AdditionCapabilityCatalog.SelfDataRead
            : AdditionCapabilityCatalog.SelfDataWrite;
        var authorized = capabilityManager.AuthorizeCapability(installed, capabilityId, operation);
        if (!authorized.IsSuccess)
        {
            return Result<(string, string)>.Fail(authorized.Error!);
        }

        var dataRoot = Path.GetFullPath(Path.Combine(AdditionsRoot, "data", id.Value));
        var path = Path.GetFullPath(Path.Combine(dataRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!UpdatePathSafety.IsContainedIn(dataRoot, path))
        {
            return Result<(string, string)>.Fail(
                "additions.data_path_invalid",
                "扩展数据路径越界。",
                normalized);
        }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) || !UpdatePathSafety.IsContainedIn(dataRoot, directory))
        {
            return Result<(string, string)>.Fail(
                "additions.data_path_invalid",
                "扩展数据目录越界。",
                normalized);
        }

        return Result<(string, string)>.Ok((path, directory));
    }

    private static AdditionHostDataResult Fail(EclError error) =>
        new(false, error.Code, error.Message);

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
