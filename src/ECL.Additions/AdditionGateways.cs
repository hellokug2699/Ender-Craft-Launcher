// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Ecl.Auth;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Download;
using Ecl.Minecraft.Engine.Files;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.GitHub;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Performance;
using Ecl.Sessions;

namespace Ecl.Additions;

/// <summary>宿主代扩展发起网络请求时的可验证策略；Broker 与具体网关都会执行同一限制。</summary>
public static class AdditionNetworkPolicy
{
    public const int MaxRequestContentBytes = 64 * 1024;
    public const int MaxResponseBytes = 512 * 1024;
    public const int MaxHeaderCount = 16;
    public const int MaxHeaderValueLength = 1024;
    public const int RequestTimeoutSeconds = 15;

    public static readonly IReadOnlySet<string> AllowedMethods =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "POST" };

    public static readonly IReadOnlySet<string> AllowedRequestHeaders =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Accept",
            "Accept-Language",
            "Content-Type",
            "User-Agent",
            "Cache-Control",
            "If-None-Match",
            "If-Modified-Since",
        };

    public static bool IsAllowedHeader(string name, string value) =>
        AllowedRequestHeaders.Contains(name) &&
        value.Length <= MaxHeaderValueLength &&
        value.IndexOfAny(['\r', '\n', '\0']) < 0;
}

public sealed record AdditionHttpRequest(
    string Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    byte[]? Content);

public sealed record AdditionHttpResponse(
    bool Success,
    int StatusCode,
    string? ContentType,
    byte[]? Content,
    string? Location,
    string? ErrorCode,
    string? ErrorMessage);

public interface IAdditionNetworkGateway
{
    Task<AdditionHttpResponse> SendAsync(AdditionHttpRequest request, CancellationToken cancellationToken = default);
}

public sealed record AdditionInstanceSummary(
    string Id,
    string Name,
    string GameVersion,
    string Loader,
    string? LoaderVersion);

/// <summary>实例文件分块读取结果：内容窗口、文件总量与修改时间；不携带文件系统路径。</summary>
public sealed record AdditionInstanceFileRange(
    byte[] Content,
    long TotalBytes,
    long Offset,
    DateTimeOffset ModifiedAtUtc);

public sealed record AdditionInstanceDirectoryEntry(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long? Size,
    DateTimeOffset ModifiedAtUtc,
    string TypeId,
    bool IsLink);

public sealed record AdditionInstanceDirectoryListing(
    IReadOnlyList<AdditionInstanceDirectoryEntry> Entries,
    bool Truncated);

public sealed record AdditionInstanceCommitResult(
    string TransactionId,
    string Sha256,
    long Size);

public sealed record AdditionImportedFile(
    byte[] Content,
    string? SuggestedFileName,
    string? Extension);

public sealed record AdditionArchiveEntryInfo(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long Size,
    long CompressedSize,
    DateTimeOffset ModifiedAtUtc);

public sealed record AdditionArchiveEntrySlice(
    byte[] Content,
    long TotalBytes,
    long Offset);

public interface IAdditionInstanceGateway
{
    Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default);

    Task<Result<byte[]>> ReadFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default);

    Task<Result<AdditionInstanceFileRange>> ReadFileRangeAsync(
        string instanceId,
        string relativePath,
        long offset,
        int length,
        CancellationToken cancellationToken = default);

    Task<Result<AdditionInstanceDirectoryListing>> ListDirectoryAsync(
        string instanceId,
        string relativePath,
        int maxEntries,
        CancellationToken cancellationToken = default);

    /// <summary>仅宿主侧解析实例文件的绝对路径供归档网关使用；绝不向扩展返回路径。</summary>
    Task<Result<string>> ResolveFilePathAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Fail("additions.gateway_unavailable", "实例网关不支持路径解析。"));

    /// <summary>经实例事务提交已暂存的大文件；来源哈希与实例前置并发检查由事务服务执行。</summary>
    Task<Result<AdditionInstanceCommitResult>> CommitStagedFileAsync(
        string instanceId,
        string relativePath,
        string stagedAbsolutePath,
        string expectedStagedSha256,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<AdditionInstanceCommitResult>.Fail("additions.gateway_unavailable", "实例网关不支持大文件事务提交。"));

    /// <summary>经实例事务删除受管理实例内的单个文件（支持并发前置检查与恢复）。</summary>
    Task<Result<string>> DeleteFileByTransactionAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<string>.Fail("additions.gateway_unavailable", "实例网关不支持事务删除。"));

    Task<Result> WriteFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default);
}

/// <summary>宿主受控的实时 Profiler 网关：只允许清单声明的 backend、宿主管理会话与只读输出。</summary>
public interface IAdditionProfilerGateway
{
    Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        AdditionCapabilityDeclaration declaration,
        CancellationToken cancellationToken = default);

    Task<Result<byte[]>> ReadOutputAsync(
        AdditionId caller,
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default);
}

/// <summary>Data Addition 数据读取网关：只返回经安装清单逐文件哈希校验的只读数据。</summary>
public interface IAdditionDataGateway
{
    Task<Result<byte[]>> ReadFileAsync(
        AdditionId additionId,
        string relativePath,
        CancellationToken cancellationToken = default);
}

/// <summary>受控凭据代理：只接受白名单操作并返回脱敏结果，绝不返回原始凭据。</summary>
public interface IAdditionCredentialGateway
{
    Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        CancellationToken cancellationToken = default);
}

/// <summary>凭据代理操作白名单条目。新增操作必须显式登记描述并只返回脱敏结果（ADR 0053 §8/§5）。</summary>
public sealed record AdditionCredentialOperationInfo(string Id, string Description, bool AcceptsPayload = false);

public static class AdditionCredentialOperations
{
    public const string AccountSummary = "account.summary";
    public const string AccountList = "account.list";
    public const string AccountCapabilities = "account.capabilities";

    /// <summary>完整白名单；未列出的操作一律由宿主拒绝，不回退、不探测。</summary>
    public static IReadOnlyDictionary<string, AdditionCredentialOperationInfo> Supported { get; } =
        new Dictionary<string, AdditionCredentialOperationInfo>(StringComparer.Ordinal)
        {
            [AccountSummary] = new(AccountSummary, "读取默认账户的脱敏摘要（ID、名称、类型、UUID）；不返回任何令牌。"),
            [AccountList] = new(AccountList, "列出本机账户的脱敏摘要（ID、名称、类型、UUID）；不返回任何令牌。"),
            [AccountCapabilities] = new(AccountCapabilities, "读取默认账户按 ADR 0070 界定的脱敏能力边界（只读/写入支持状态）；不返回任何令牌或认证地址。"),
        };
}

/// <summary>宿主向隔离 Addition 进程投递授权事件的接口；由 AdditionRuntime 实现。</summary>
public interface IAdditionEventDelivery
{
    Task DeliverAsync(AdditionId additionId, AdditionEvent message, CancellationToken cancellationToken = default);
}

/// <summary>宿主受控的用户文件选择网关：由宿主弹窗、用户明确选择并读取有界字节，不向扩展暴露绝对路径。</summary>
public interface IAdditionFileImportGateway
{
    Task<Result<AdditionImportedFile>> ImportAsync(
        AdditionId caller,
        string? title,
        IReadOnlyList<string>? allowedExtensions,
        int maxBytes,
        CancellationToken cancellationToken = default);
}

/// <summary>受控 ZIP 归档读取网关：宿主解析路径并实施 zip-slip、条目数、尺寸与压缩比限制。</summary>
public interface IAdditionArchiveGateway
{
    Task<Result<string>> ListAsync(string sourceAbsolutePath, CancellationToken cancellationToken = default);

    Task<Result<AdditionArchiveEntrySlice>> ReadEntryAsync(
        string sourceAbsolutePath,
        string normalizedEntryPath,
        long offset,
        int length,
        CancellationToken cancellationToken = default);
}

/// <summary>只读账户外观网关：复用 Core 账户认证上下文与外观读取服务，只返回状态、来源、模型与皮肤 PNG。</summary>
public interface IAdditionAppearanceGateway
{
    Task<Result<string>> ReadAsync(
        AdditionId caller,
        string? accountId,
        CancellationToken cancellationToken = default);
}

/// <summary>宿主受控的 GitHub 项目网关：固定仓库、令牌与对象级权限校验由宿主完成。</summary>
public interface IAdditionGitHubGateway
{
    Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        CancellationToken cancellationToken = default);
}

/// <summary>隔离运行时父进程可注入的受控领域网关集合；缺失网关的能力请求一律 fail-closed。</summary>
/// <summary>
/// 宿主受控的 ECL 游戏日志会话网关：只按 sessionId 与来源类型提供有界只读内容，
/// 由宿主执行会话/实例归属、来源可用性与归属置信度校验。返回值不含文件系统路径。
/// </summary>
public interface IAdditionLogSessionGateway
{
    Task<Result<AdditionLogSessionReadResult>> ReadAsync(
        AdditionId caller,
        string instanceId,
        string sessionId,
        string sourceKind,
        string? artifactId,
        int maxBytes,
        CancellationToken cancellationToken = default);
}

public sealed record AdditionLogSessionReadResult(
    byte[] Content,
    string SourceKind,
    string Ownership,
    string LogIsolation,
    string CaptureMode,
    bool Truncated,
    long TotalBytes,
    string? ArtifactKind,
    string SourceName,
    IReadOnlyList<string> Warnings);

public sealed record AdditionRuntimeGateways(
    IAdditionNetworkGateway? Network = null,
    IAdditionInstanceGateway? Instances = null,
    IAdditionCredentialGateway? Credentials = null,
    IAdditionDataGateway? Data = null,
    IAdditionProfilerGateway? Profiler = null,
    IAdditionGitHubGateway? GitHub = null,
    IAdditionLogSessionGateway? LogSessions = null,
    IAdditionDocumentService? Documents = null,
    IAdditionAppearanceGateway? Appearance = null,
    IAdditionFileImportGateway? FileImport = null,
    IAdditionArchiveGateway? Archive = null,
    IAdditionEventBus? EventBus = null,
    IAdditionEventDelivery? EventDelivery = null,
    IAdditionFileExportGateway? FileExport = null,
    IAdditionAudioPlaybackGateway? AudioPlayback = null,
    IAdditionAudioBridgeGateway? AudioBridge = null);

/// <summary>
/// 使用既有下载代理配置的 HTTPS 网关。不跟随跳转（避免静默跳到未声明来源），
/// 不附带任何用户凭据；响应体与时长都有上限。
/// </summary>
public sealed class HostManagedNetworkGateway(IHttpClientProvider httpClientProvider) : IAdditionNetworkGateway
{
    public async Task<AdditionHttpResponse> SendAsync(
        AdditionHttpRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var client = httpClientProvider.CreateUpdateClient();
        using var message = new HttpRequestMessage(new HttpMethod(request.Method.ToUpperInvariant()), request.Url);
        if (request.Content is not null)
        {
            message.Content = new ByteArrayContent(request.Content);
        }

        foreach (var (name, value) in request.Headers)
        {
            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase) && message.Content is not null)
            {
                message.Content.Headers.TryAddWithoutValidation(name, value);
            }
            else
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(AdditionNetworkPolicy.RequestTimeoutSeconds));
        try
        {
            using var response = await client
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > AdditionNetworkPolicy.MaxResponseBytes)
            {
                return new AdditionHttpResponse(
                    false,
                    0,
                    null,
                    null,
                    null,
                    "additions.network_response_too_large",
                    "远程响应超出大小上限。");
            }

            var content = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            if (content is null)
            {
                return new AdditionHttpResponse(
                    false,
                    0,
                    null,
                    null,
                    null,
                    "additions.network_response_too_large",
                    "远程响应超出大小上限。");
            }

            return new AdditionHttpResponse(
                true,
                (int)response.StatusCode,
                response.Content.Headers.ContentType?.ToString(),
                content,
                response.Headers.Location?.OriginalString,
                null,
                null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AdditionHttpResponse(
                false,
                0,
                null,
                null,
                null,
                "additions.network_timeout",
                "远程请求超时。");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return new AdditionHttpResponse(
                false,
                0,
                null,
                null,
                null,
                "additions.network_request_failed",
                $"远程请求失败：{exception.Message}");
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > AdditionNetworkPolicy.MaxResponseBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }
}

/// <summary>
/// 实例访问网关：读取经实例文件引擎规范化并限制在实例目录；写入必须通过实例事务服务，
/// 由既有并发锁、快照与恢复机制负责，不直接写实例文件（ADR 0045/0047/0048/0055）。
/// </summary>
public sealed class HostManagedInstanceGateway(
    IInstanceService instances,
    InstanceFileAccessService fileAccess,
    IInstanceTransactionService transactions,
    IAppPaths? paths = null) : IAdditionInstanceGateway
{
    public const string VanillaClientJarVirtualPath = ".ecl-vanilla-client.jar";
    public async Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var records = await instances.GetInstancesAsync(cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<AdditionInstanceSummary>>.Ok(records
                .Select(record => new AdditionInstanceSummary(
                    record.Id,
                    record.Name,
                    record.GameVersion,
                    record.Loader,
                    record.LoaderVersion))
                .ToArray());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result<IReadOnlyList<AdditionInstanceSummary>>.Fail(
                "additions.instance_list_failed",
                "读取受管理实例列表失败。",
                exception.Message);
        }
    }

    public async Task<Result<byte[]>> ReadFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<byte[]>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        var opened = await fileAccess.OpenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            return Result<byte[]>.Fail(opened.Error!);
        }

        try
        {
            return await opened.Value!
                .ReadBytesAsync(relativePath, AdditionRuntimeProtocol.MaxDataBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InstancePathException exception)
        {
            return Result<byte[]>.Fail("additions.instance_path_invalid", exception.Message);
        }
    }

    public async Task<Result<AdditionInstanceFileRange>> ReadFileRangeAsync(
        string instanceId,
        string relativePath,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<AdditionInstanceFileRange>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        if (offset < 0 || length < 1 || length > AdditionResourceBroker.MaxInstanceStreamChunkBytes)
        {
            return Result<AdditionInstanceFileRange>.Fail("additions.instance_stream_invalid", "实例文件分块读取参数无效。");
        }

        var opened = await fileAccess.OpenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            return Result<AdditionInstanceFileRange>.Fail(opened.Error!);
        }

        try
        {
            var workspace = opened.Value!;
            var full = workspace.Resolve(relativePath);
            if (!File.Exists(full))
            {
                return Result<AdditionInstanceFileRange>.Fail("files.not_found", "文件不存在。");
            }

            var info = new FileInfo(full);
            if (info.Length > AdditionResourceBroker.MaxInstanceStreamFileBytes)
            {
                return Result<AdditionInstanceFileRange>.Fail(
                    "additions.instance_stream_too_large",
                    "实例文件超出流式读取的文件大小上限。");
            }

            if (offset > info.Length)
            {
                return Result<AdditionInstanceFileRange>.Fail(
                    "additions.instance_stream_invalid",
                    "读取偏移超出文件范围。");
            }

            var toRead = (int)Math.Min(length, info.Length - offset);
            var buffer = new byte[toRead];
            var read = 0;
            if (toRead > 0)
            {
                await using var stream = new FileStream(
                    full,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true);
                stream.Seek(offset, SeekOrigin.Begin);
                while (read < toRead)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), cancellationToken)
                        .ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    read += count;
                }
            }

            var content = read == buffer.Length ? buffer : buffer[..read];
            return Result<AdditionInstanceFileRange>.Ok(new AdditionInstanceFileRange(
                content,
                info.Length,
                offset,
                new DateTimeOffset(info.LastWriteTimeUtc)));
        }
        catch (InstancePathException exception)
        {
            return Result<AdditionInstanceFileRange>.Fail("additions.instance_path_invalid", exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionInstanceFileRange>.Fail(
                "additions.instance_stream_read_failed",
                "分块读取实例文件失败。",
                exception.Message);
        }
    }

    public async Task<Result<AdditionInstanceDirectoryListing>> ListDirectoryAsync(
        string instanceId,
        string relativePath,
        int maxEntries,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<AdditionInstanceDirectoryListing>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        var opened = await fileAccess.OpenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            return Result<AdditionInstanceDirectoryListing>.Fail(opened.Error!);
        }

        try
        {
            var workspace = opened.Value!;
            var full = workspace.Resolve(relativePath);
            if (!Directory.Exists(full))
            {
                return Result<AdditionInstanceDirectoryListing>.Fail("files.not_found", "目录不存在或不是目录。");
            }

            var limit = maxEntries <= 0
                ? AdditionResourceBroker.MaxDirectoryEntries
                : Math.Clamp(maxEntries, 1, AdditionResourceBroker.MaxDirectoryEntries);
            var entries = new List<AdditionInstanceDirectoryEntry>();
            var truncated = false;
            foreach (var path in Directory.EnumerateFileSystemEntries(full))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    var attributes = File.GetAttributes(path);
                    var isDirectory = (attributes & FileAttributes.Directory) != 0;
                    var isLink = (attributes & FileAttributes.ReparsePoint) != 0;
                    var relative = Path.GetRelativePath(workspace.RootPath, path).Replace('\\', '/');
                    var name = Path.GetFileName(path);
                    long? size = isDirectory ? null : new FileInfo(path).Length;
                    var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                    var typeId = isDirectory
                        ? "inode/directory"
                        : FileTypeRegistry.Detect(name, ReadOnlySpan<byte>.Empty).Id;
                    entries.Add(new AdditionInstanceDirectoryEntry(
                        name,
                        relative,
                        isDirectory,
                        size,
                        modified,
                        typeId,
                        isLink));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 单个不可访问条目不应让整个目录列举失败；不把它当成 0 字节条目。
                }
            }

            entries.Sort((left, right) =>
            {
                var byDirectory = right.IsDirectory.CompareTo(left.IsDirectory);
                return byDirectory != 0
                    ? byDirectory
                    : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            });
            return Result<AdditionInstanceDirectoryListing>.Ok(new AdditionInstanceDirectoryListing(entries, truncated));
        }
        catch (InstancePathException exception)
        {
            return Result<AdditionInstanceDirectoryListing>.Fail("additions.instance_path_invalid", exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<AdditionInstanceDirectoryListing>.Fail(
                "files.list_failed",
                "列举实例目录失败。",
                exception.Message);
        }
    }

    public async Task<Result<string>> ResolveFilePathAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<string>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        if (string.Equals(relativePath, VanillaClientJarVirtualPath, StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveVanillaClientJarPathAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        var opened = await fileAccess.OpenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            return Result<string>.Fail(opened.Error!);
        }

        try
        {
            return Result<string>.Ok(opened.Value!.Resolve(relativePath));
        }
        catch (InstancePathException exception)
        {
            return Result<string>.Fail("additions.instance_path_invalid", exception.Message);
        }
    }

    private async Task<Result<string>> ResolveVanillaClientJarPathAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        var instance = await instances.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return Result<string>.Fail("files.not_found", "未找到目标实例。");
        }

        var gameVersion = instance.GameVersion?.Trim();
        var candidates = new List<string>();
        var opened = await fileAccess.OpenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (opened.IsSuccess)
        {
            var root = opened.Value!.RootPath;
            if (!string.IsNullOrWhiteSpace(gameVersion))
            {
                candidates.Add(Path.Combine(root, $"{gameVersion}.jar"));
            }

            var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            if (!string.IsNullOrWhiteSpace(folderName))
            {
                candidates.Add(Path.Combine(root, $"{folderName}.jar"));
            }

            if (!string.IsNullOrWhiteSpace(instance.VersionId))
            {
                candidates.Add(Path.Combine(root, $"{instance.VersionId.Trim()}.jar"));
            }
        }

        if (paths is not null && !string.IsNullOrWhiteSpace(gameVersion))
        {
            candidates.Add(Path.Combine(paths.VersionsDirectory, gameVersion, $"{gameVersion}.jar"));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return Result<string>.Ok(Path.GetFullPath(candidate));
                }
            }
            catch (Exception)
            {
            }
        }

        return Result<string>.Fail("files.not_found", "未找到该实例对应的原版客户端 JAR。");
    }

    public async Task<Result<AdditionInstanceCommitResult>> CommitStagedFileAsync(
        string instanceId,
        string relativePath,
        string stagedAbsolutePath,
        string expectedStagedSha256,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<AdditionInstanceCommitResult>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        if (!string.IsNullOrWhiteSpace(expectedStagedSha256) &&
            !Ecl.Deployment.UpdateHash.IsSha256(expectedStagedSha256))
        {
            return Result<AdditionInstanceCommitResult>.Fail("additions.commit_hash_invalid", "暂存文件期望哈希无效。");
        }

        try
        {
            if (!File.Exists(stagedAbsolutePath))
            {
                return Result<AdditionInstanceCommitResult>.Fail("additions.commit_stage_missing", "暂存文件不存在。");
            }

            var stagedBytes = await File.ReadAllBytesAsync(stagedAbsolutePath, cancellationToken).ConfigureAwait(false);
            var actualSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stagedBytes));
            if (!string.IsNullOrWhiteSpace(expectedStagedSha256) &&
                !string.Equals(actualSha, expectedStagedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Result<AdditionInstanceCommitResult>.Fail("additions.commit_hash_mismatch", "暂存文件内容与期望哈希不一致。");
            }

            var plan = new InstanceChangePlan(
                [InstanceChangeOperation.CopyFrom(relativePath, stagedAbsolutePath, actualSha)],
                "Addition 受控事务提交");
            var committed = await transactions.ExecuteAsync(instanceId, plan, cancellationToken).ConfigureAwait(false);
            if (!committed.IsSuccess)
            {
                return Result<AdditionInstanceCommitResult>.Fail(committed.Error!);
            }

            return Result<AdditionInstanceCommitResult>.Ok(new AdditionInstanceCommitResult(
                committed.Value!.TransactionId,
                actualSha,
                stagedBytes.LongLength));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InstancePathException)
        {
            return Result<AdditionInstanceCommitResult>.Fail(
                "additions.commit_failed",
                "经实例事务提交暂存文件失败。",
                exception.Message);
        }
    }

    public async Task<Result<string>> DeleteFileByTransactionAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<string>.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        try
        {
            var plan = new InstanceChangePlan(
                [InstanceChangeOperation.Delete(relativePath)],
                "Addition 受控事务删除");
            var deleted = await transactions.ExecuteAsync(instanceId, plan, cancellationToken).ConfigureAwait(false);
            return deleted.IsSuccess
                ? Result<string>.Ok(deleted.Value!.TransactionId)
                : Result<string>.Fail(deleted.Error!);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InstancePathException)
        {
            return Result<string>.Fail("additions.commit_failed", "经实例事务删除文件失败。", exception.Message);
        }
    }

    public async Task<Result> WriteFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result.Fail("additions.instance_id_invalid", "实例 ID 无效。");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Result.Fail("additions.instance_path_invalid", "实例文件相对路径不能为空。");
        }

        if (content.Length > AdditionRuntimeProtocol.MaxDataBytes)
        {
            return Result.Fail("additions.instance_content_too_large", "实例文件内容超出写入上限。");
        }

        var plan = new InstanceChangePlan(
            [InstanceChangeOperation.WriteBytes(relativePath, content)],
            "Addition 受控写入");
        var result = await transactions.ExecuteAsync(instanceId, plan, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? Result.Ok()
            : Result.Fail(result.Error!.Code, result.Error.Message, result.Error.Detail);
    }
}

/// <summary>
/// 受控凭据代理：只接受 <see cref="AdditionCredentialOperations.Supported"/> 白名单中的操作，
/// 且只显式序列化脱敏字段；任何 Access Token、Refresh Token、Client Token 或密码都不会进入结果。
/// 新增操作必须先在白名单登记说明并实现只返回脱敏结果的处理分支。
/// </summary>
public sealed class HostManagedCredentialGateway(IAccountService accounts) : IAdditionCredentialGateway
{
    public async Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        var normalized = operation?.Trim() ?? string.Empty;
        if (!AdditionCredentialOperations.Supported.TryGetValue(normalized, out var info))
        {
            return Result<string>.Fail(
                "additions.credential_operation_denied",
                $"凭据代理不支持操作：{operation}");
        }

        if (!info.AcceptsPayload && !IsEmptyPayload(payloadJson))
        {
            return Result<string>.Fail(
                "additions.credential_payload_invalid",
                "该凭据代理操作不接受参数。");
        }

        try
        {
            return normalized switch
            {
                AdditionCredentialOperations.AccountSummary => await GetAccountSummaryAsync(cancellationToken).ConfigureAwait(false),
                AdditionCredentialOperations.AccountList => await GetAccountListAsync(cancellationToken).ConfigureAwait(false),
                AdditionCredentialOperations.AccountCapabilities => await GetAccountCapabilitiesAsync(cancellationToken).ConfigureAwait(false),
                _ => Result<string>.Fail("additions.credential_operation_denied", $"凭据代理不支持操作：{operation}"),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result<string>.Fail("additions.credential_proxy_failed", "凭据代理操作失败。", exception.Message);
        }
    }

    private async Task<Result<string>> GetAccountSummaryAsync(CancellationToken cancellationToken)
    {
        var account = await accounts.GetDefaultAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return Result<string>.Fail("additions.credential_no_account", "当前没有默认账户。");
        }

        return Result<string>.Ok(JsonSerializer.Serialize(Sanitize(account)));
    }

    private async Task<Result<string>> GetAccountListAsync(CancellationToken cancellationToken)
    {
        var list = await accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        return Result<string>.Ok(JsonSerializer.Serialize(new
        {
            accounts = list.Select(Sanitize).ToArray(),
            count = list.Count,
        }));
    }

    private async Task<Result<string>> GetAccountCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var account = await accounts.GetDefaultAccountAsync(cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return Result<string>.Fail("additions.credential_no_account", "当前没有默认账户。");
        }

        // ADR 0070：第三方账户始终仅只读，忽略 uploadableTextures；Microsoft 写入在逐项验证前一律关闭。
        var (canReadAppearance, canAssociateWardrobe, note) = account.Type switch
        {
            AccountType.Microsoft => (true, false, "Microsoft 账户仅开放只读外观查看；写入与披风需逐项实机验证后另行开放。"),
            AccountType.ThirdParty => (true, false, "第三方账户仅支持只读当前外观，禁止衣柜关联与任何写入操作。"),
            _ => (false, true, "离线账户无上游外观，可使用本地衣柜整理自有皮肤资源。"),
        };
        return Result<string>.Ok(JsonSerializer.Serialize(new
        {
            id = account.Id,
            name = account.Name,
            type = account.Type.ToString(),
            canReadAppearance,
            canWriteAppearance = false,
            canManageCapes = false,
            canAssociateWardrobe,
            note,
        }));
    }

    // 只显式序列化脱敏字段；即使 Account 记录携带临时令牌，也绝不进入结果。
    private static object Sanitize(Account account) => new
    {
        id = account.Id,
        name = account.Name,
        type = account.Type.ToString(),
        uuid = account.Uuid,
    };

    private static bool IsEmptyPayload(string? payloadJson) =>
        string.IsNullOrWhiteSpace(payloadJson) ||
        string.Equals(payloadJson.Trim(), "{}", StringComparison.Ordinal);
}

/// <summary>
/// 只读账户外观网关的宿主实现（ADR 0070）：复用 Core 的账户服务与当前外观读取服务，
/// 只输出状态、来源、模型、原因码与皮肤 PNG；不复制认证流程，也不输出任何令牌或凭据字段。
/// </summary>
public sealed class HostManagedAppearanceGateway(
    IAccountService accounts,
    IAccountAppearanceService appearance) : IAdditionAppearanceGateway
{
    public const int MaxSkinBytes = 512 * 1024;

    public async Task<Result<string>> ReadAsync(
        AdditionId caller,
        string? accountId,
        CancellationToken cancellationToken = default)
    {
        Account? account;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            account = await accounts.GetDefaultAccountAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var trimmed = accountId.Trim();
            account = trimmed.Length <= 128
                ? await accounts.GetAccountAsync(trimmed, cancellationToken).ConfigureAwait(false)
                : null;
        }

        if (account is null)
        {
            return Result<string>.Fail("appearance.account_missing", "找不到指定账户或当前没有默认账户。");
        }

        var current = await appearance.GetCurrentAsync(account, cancellationToken).ConfigureAwait(false);
        if (current.SkinPng is { Length: > MaxSkinBytes })
        {
            return Result<string>.Fail("appearance.skin_too_large", "账户皮肤超出扩展外观读取上限。");
        }

        var payload = new
        {
            accountId = account.Id,
            accountName = account.Name,
            accountType = account.Type switch
            {
                AccountType.Microsoft => "microsoft",
                AccountType.ThirdParty => "third-party",
                _ => "offline",
            },
            state = current.State switch
            {
                AccountAppearanceState.Available => "available",
                AccountAppearanceState.Unavailable => "unavailable",
                AccountAppearanceState.Failed => "failed",
                _ => "loading",
            },
            source = current.Source switch
            {
                AccountAppearanceSource.Microsoft => "microsoft",
                AccountAppearanceSource.ThirdParty => "third-party",
                _ => "offline",
            },
            model = current.Model switch
            {
                AccountSkinModel.Classic => "classic",
                AccountSkinModel.Slim => "slim",
                _ => "unknown",
            },
            reasonCode = current.ReasonCode,
            skinPngBase64 = current.SkinPng is { Length: > 0 } ? Convert.ToBase64String(current.SkinPng) : null,
        };
        return Result<string>.Ok(JsonSerializer.Serialize(payload, AdditionRuntimeProtocol.JsonOptions));
    }
}

/// <summary>
/// 实时 Profiler 网关的宿主实现：把受控的会话操作委托给 <see cref="ProfilerSessionCoordinator"/>。
/// 只暴露会话元数据与分块证据，不暴露宿主路径；按调用扩展记录会话归属，防止跨扩展读取/停止。
/// </summary>
public sealed class HostManagedProfilerGateway(
    ProfilerSessionCoordinator coordinator,
    IPerformanceMonitorService performanceMonitor) : IAdditionProfilerGateway
{
    private static readonly HashSet<string> AllowedOperations =
        new(StringComparer.Ordinal) { "backends", "start", "stop", "get" };

    private readonly ConcurrentDictionary<string, AdditionId> _owners = new(StringComparer.Ordinal);

    public async Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        AdditionCapabilityDeclaration declaration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var op = operation?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!AllowedOperations.Contains(op))
        {
            return Result<string>.Fail("profiler.unknown_operation", $"不支持的 Profiler 会话操作：{operation}");
        }

        try
        {
            switch (op)
            {
                case "backends":
                    return Result<string>.Ok(SerializeBackends(declaration));

                case "start":
                    return await StartAsync(caller, payloadJson, declaration, cancellationToken).ConfigureAwait(false);

                case "stop":
                    {
                        if (TryReadSessionId(payloadJson, out var sessionId) is { } sessionError)
                        {
                            return sessionError;
                        }

                        var owner = CheckOwner(caller, sessionId!);
                        if (!owner.IsSuccess)
                        {
                            return Result<string>.Fail(owner.Error!);
                        }

                        var stopped = await coordinator.StopAsync(sessionId!, cancellationToken).ConfigureAwait(false);
                        return stopped.IsSuccess
                            ? Result<string>.Ok(SerializeSnapshot(stopped.Value!))
                            : Result<string>.Fail(stopped.Error!);
                    }

                case "get":
                    {
                        if (TryReadSessionId(payloadJson, out var sessionId) is { } sessionError)
                        {
                            return sessionError;
                        }

                        var owner = CheckOwner(caller, sessionId!);
                        if (!owner.IsSuccess)
                        {
                            return Result<string>.Fail(owner.Error!);
                        }

                        var snapshot = await coordinator.GetAsync(sessionId!, cancellationToken).ConfigureAwait(false);
                        return snapshot.IsSuccess
                            ? Result<string>.Ok(SerializeSnapshot(snapshot.Value!))
                            : Result<string>.Fail(snapshot.Error!);
                    }

                default:
                    return Result<string>.Fail("profiler.unknown_operation", $"不支持的 Profiler 会话操作：{operation}");
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            return Result<string>.Fail("profiler.gateway_failed", $"Profiler 会话操作失败：{exception.Message}");
        }
    }

    public async Task<Result<byte[]>> ReadOutputAsync(
        AdditionId caller,
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        var owner = CheckOwner(caller, sessionId);
        if (!owner.IsSuccess)
        {
            return Result<byte[]>.Fail(owner.Error!);
        }

        return await coordinator.ReadOutputAsync(sessionId, offset, length, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<string>> StartAsync(
        AdditionId caller,
        string? payloadJson,
        AdditionCapabilityDeclaration declaration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return Result<string>.Fail("profiler.payload_missing", "开始实时分析需要提供 backendId 与 instanceId。");
        }

        string? backendId;
        string? instanceId;
        int? durationSeconds = null;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Result<string>.Fail("profiler.payload_invalid", "实时分析请求必须是 JSON 对象。");
            }

            backendId = ReadOptionalString(root, "backendId");
            instanceId = ReadOptionalString(root, "instanceId");
            if (root.TryGetProperty("durationSeconds", out var durationElement) &&
                durationElement.ValueKind is JsonValueKind.Number &&
                durationElement.TryGetInt32(out var durationValue))
            {
                durationSeconds = durationValue;
            }
        }
        catch (JsonException exception)
        {
            return Result<string>.Fail("profiler.payload_invalid", $"实时分析请求无法解析：{exception.Message}");
        }

        if (string.IsNullOrWhiteSpace(backendId) || string.IsNullOrWhiteSpace(instanceId))
        {
            return Result<string>.Fail("profiler.input_invalid", "需要提供 backendId 与 instanceId。");
        }

        if (!AdditionCapabilityCatalog.IsProfilerBackendAllowed(declaration, backendId))
        {
            return Result<string>.Fail(
                "additions.capability_target_denied",
                $"Profiler backend 未在授权目标清单中：{backendId}");
        }

        if (!AppPaths.IsValidInstanceId(instanceId))
        {
            return Result<string>.Fail("profiler.instance_invalid", "实例 ID 无效。");
        }

        var backend = coordinator.DescribeBackends()
            .FirstOrDefault(item => string.Equals(item.Id, backendId, StringComparison.OrdinalIgnoreCase));
        if (backend is null)
        {
            return Result<string>.Fail("profiler.unknown_backend", $"未知的 profiler backend：{backendId}");
        }

        if (!backend.Available)
        {
            return Result<string>.Fail("profiler.unavailable", $"Profiler backend {backend.DisplayName} 当前不可用。");
        }

        var monitor = performanceMonitor.GetSnapshot(instanceId);
        if (monitor is null || monitor.ProcessId <= 0)
        {
            return Result<string>.Fail(
                "profiler.instance_not_running",
                "目标实例当前没有受监控的运行中进程；请先启动游戏实例，再开始实时性能分析。");
        }

        var options = new ProfilerStartOptions(string.Empty, monitor.ProcessId)
        {
            DurationSeconds = durationSeconds ?? JfrProfilerBackend.DefaultDurationSeconds,
        };
        var started = await coordinator
            .StartAsync(backend.Id, instanceId, options, cancellationToken)
            .ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            return Result<string>.Fail(started.Error!);
        }

        _owners[started.Value!.SessionId] = caller;
        return Result<string>.Ok(SerializeSnapshot(started.Value));
    }

    private string SerializeBackends(AdditionCapabilityDeclaration declaration)
    {
        var backends = coordinator.DescribeBackends()
            .Where(item => AdditionCapabilityCatalog.IsProfilerBackendAllowed(declaration, item.Id))
            .Select(item => new
            {
                id = item.Id,
                displayName = item.DisplayName,
                available = item.Available,
                liveCapture = item.LiveCapture,
                note = item.Note,
            })
            .ToArray();
        return JsonSerializer.Serialize(new { backends }, EclJson.Default);
    }

    private Result CheckOwner(AdditionId caller, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            sessionId.Length > 80 ||
            !sessionId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return Result.Fail("profiler.session_invalid", "会话 ID 无效。");
        }

        if (_owners.TryGetValue(sessionId, out var owner) && owner != caller)
        {
            return Result.Fail("profiler.session_forbidden", "该性能分析会话不属于当前扩展。");
        }

        return Result.Ok();
    }

    private static Result<string>? TryReadSessionId(string? payloadJson, out string? sessionId)
    {
        sessionId = null;
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return Result<string>.Fail("profiler.payload_missing", "需要提供 sessionId。");
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Result<string>.Fail("profiler.payload_invalid", "会话请求必须是 JSON 对象。");
            }

            sessionId = ReadOptionalString(document.RootElement, "sessionId");
        }
        catch (JsonException exception)
        {
            return Result<string>.Fail("profiler.payload_invalid", $"会话请求无法解析：{exception.Message}");
        }

        return string.IsNullOrWhiteSpace(sessionId)
            ? Result<string>.Fail("profiler.input_invalid", "需要提供 sessionId。")
            : null;
    }

    private static string? ReadOptionalString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static string SerializeSnapshot(ProfilerSessionSnapshot snapshot) =>
        JsonSerializer.Serialize(
            new
            {
                sessionId = snapshot.SessionId,
                backendId = snapshot.BackendId,
                instanceId = snapshot.InstanceId,
                state = snapshot.State,
                startedAt = snapshot.StartedAt,
                completedAt = snapshot.CompletedAt,
                outputBytes = snapshot.OutputBytes,
                outputSha256 = snapshot.OutputSha256,
                errorCode = snapshot.ErrorCode,
                errorMessage = snapshot.ErrorMessage,
                note = snapshot.Note,
                durationSeconds = snapshot.DurationSeconds,
            },
            EclJson.Default);
}

/// <summary>
/// GitHub 项目网关的宿主实现：所有请求都经由固定仓库的 <see cref="GitHubApiClient"/> 执行，
/// 只返回结构化摘要；用户令牌只存在于宿主与请求头中，不进入返回载荷或错误消息。
/// 写入操作只开放固定仓库的创建 Issue/评论与作者/维护者可执行的编辑、关闭；不修改其他仓库。
/// </summary>

/// <summary>
/// GitHub 项目网关的宿主实现：所有请求都经由固定仓库的 <see cref="GitHubApiClient"/> 执行，
/// 只返回结构化摘要；用户令牌只存在于宿主与请求头中，不进入返回载荷或错误消息。
/// 写入操作只开放固定仓库的创建 Issue/评论与作者/维护者可执行的编辑、关闭；不修改其他仓库。
/// </summary>
public sealed class HostManagedGitHubGateway(GitHubApiClient client) : IAdditionGitHubGateway
{
    public const int MaxPayloadBytes = 32 * 1024;
    private const int MaxPreviewChars = 240;

    private static readonly HashSet<string> AllowedOperations =
        new(StringComparer.Ordinal) { "account", "discussions", "create-issue", "create-comment", "update-issue", "close-issue" };

    private static readonly JsonSerializerOptions InputJson = new(EclJson.Default)
    {
        PropertyNameCaseInsensitive = true,
    };

    public async Task<Result<string>> ExecuteAsync(
        AdditionId caller,
        string operation,
        string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        var op = operation?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!AllowedOperations.Contains(op))
        {
            return Result<string>.Fail("github.unknown_operation", $"不支持的 GitHub 项目操作：{operation}");
        }

        if (payloadJson is not null && Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
        {
            return Result<string>.Fail("github.payload_too_large", "GitHub 项目操作请求超出大小上限。");
        }

        try
        {
            switch (op)
            {
                case "account":
                    {
                        var viewer = await client.GetViewerAsync(cancellationToken).ConfigureAwait(false);
                        if (!viewer.IsSuccess)
                        {
                            return Result<string>.Fail(viewer.Error!);
                        }

                        return Result<string>.Ok(JsonSerializer.Serialize(
                            new { connected = true, login = viewer.Value!.Login },
                            EclJson.Default));
                    }

                case "discussions":
                    {
                        var discussions = await client.GetDiscussionsAsync(cancellationToken).ConfigureAwait(false);
                        if (!discussions.IsSuccess)
                        {
                            return Result<string>.Fail(discussions.Error!);
                        }

                        return Result<string>.Ok(JsonSerializer.Serialize(
                            new
                            {
                                repository = GitHubRepositoryPolicy.Target.Slug,
                                discussions = discussions.Value!.Value!.Select(item => new
                                {
                                    id = item.Id,
                                    number = item.Number,
                                    title = item.Title,
                                    bodyPreview = Preview(item.Body),
                                    category = item.Category,
                                    author = item.AuthorLogin,
                                    url = item.HtmlUrl,
                                }),
                            },
                            EclJson.Default));
                    }

                case "create-issue":
                    {
                        var request = ParsePayload<CreateIssuePayload>(payloadJson);
                        if (request is null)
                        {
                            return Result<string>.Fail("github.payload_invalid", "创建 Issue 请求无效。");
                        }

                        var created = await client
                            .CreateIssueAsync(request.Title ?? string.Empty, request.Body ?? string.Empty, cancellationToken)
                            .ConfigureAwait(false);
                        if (!created.IsSuccess)
                        {
                            return Result<string>.Fail(created.Error!);
                        }

                        return Result<string>.Ok(JsonSerializer.Serialize(
                            new { repository = GitHubRepositoryPolicy.Target.Slug, issue = IssueSummary(created.Value!) },
                            EclJson.Default));
                    }

                case "create-comment":
                    {
                        var request = ParsePayload<CreateCommentPayload>(payloadJson);
                        if (request is null)
                        {
                            return Result<string>.Fail("github.payload_invalid", "发表评论请求无效。");
                        }

                        var created = await client
                            .CreateIssueCommentAsync(request.IssueNumber, request.Body ?? string.Empty, cancellationToken)
                            .ConfigureAwait(false);
                        if (!created.IsSuccess)
                        {
                            return Result<string>.Fail(created.Error!);
                        }

                        return Result<string>.Ok(JsonSerializer.Serialize(
                            new
                            {
                                repository = GitHubRepositoryPolicy.Target.Slug,
                                issueNumber = request.IssueNumber,
                                comment = new
                                {
                                    id = created.Value!.Id,
                                    author = created.Value.AuthorLogin,
                                    createdAt = created.Value.CreatedAt,
                                    htmlUrl = created.Value.HtmlUrl,
                                },
                            },
                            EclJson.Default));
                    }

                case "update-issue":
                    {
                        var request = ParsePayload<UpdateIssuePayload>(payloadJson);
                        if (request is null)
                        {
                            return Result<string>.Fail("github.payload_invalid", "编辑 Issue 请求无效。");
                        }

                        var updated = await client
                            .UpdateIssueAsync(request.IssueNumber, request.Title, request.Body, cancellationToken)
                            .ConfigureAwait(false);
                        if (!updated.IsSuccess)
                        {
                            return Result<string>.Fail(updated.Error!);
                        }

                        return Result<string>.Ok(JsonSerializer.Serialize(
                            new { repository = GitHubRepositoryPolicy.Target.Slug, issue = IssueSummary(updated.Value!) },
                            EclJson.Default));
                    }

                case "close-issue":
                    {
                        var request = ParsePayload<CloseIssuePayload>(payloadJson);
                        if (request is null)
                        {
                            return Result<string>.Fail("github.payload_invalid", "关闭 Issue 请求无效。");
                        }

                        var closed = await client.CloseIssueAsync(request.IssueNumber, cancellationToken).ConfigureAwait(false);
                        if (!closed.IsSuccess)
                        {
                            return Result<string>.Fail(closed.Error!);
                        }

                        return Result<string>.Ok(JsonSerializer.Serialize(
                            new { repository = GitHubRepositoryPolicy.Target.Slug, issue = IssueSummary(closed.Value!) },
                            EclJson.Default));
                    }

                default:
                    return Result<string>.Fail("github.unknown_operation", $"不支持的 GitHub 项目操作：{operation}");
            }
        }
        catch (JsonException exception)
        {
            return Result<string>.Fail("github.payload_invalid", "GitHub 项目操作请求不是有效的 JSON。", exception.Message);
        }
    }

    private static object IssueSummary(GitHubIssue issue) => new
    {
        number = issue.Number,
        title = issue.Title,
        state = issue.State,
        author = issue.AuthorLogin,
        htmlUrl = issue.HtmlUrl,
        updatedAt = issue.UpdatedAt,
    };

    private static T? ParsePayload<T>(string? payloadJson)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<T>(payloadJson, InputJson);
    }

    private static string Preview(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim();
        return normalized.Length <= MaxPreviewChars
            ? normalized
            : normalized[..MaxPreviewChars] + "…";
    }

    private sealed class CreateIssuePayload
    {
        public string? Title { get; init; }

        public string? Body { get; init; }
    }

    private sealed class CreateCommentPayload
    {
        public int IssueNumber { get; init; }

        public string? Body { get; init; }
    }

    private sealed class UpdateIssuePayload
    {
        public int IssueNumber { get; init; }

        public string? Title { get; init; }

        public string? Body { get; init; }
    }

    private sealed class CloseIssuePayload
    {
        public int IssueNumber { get; init; }
    }
}

/// <summary>
/// ECL 会话日志网关的宿主实现。底层只使用 <see cref="IGameSessionService"/> 与
/// <see cref="ISessionLogReader"/>，不扫描任意目录、不拼接用户输入路径；
/// game_log/stdout/stderr 只接受会话目录内的 Direct 来源，shared_game_log 只在
/// ISessionLogReader 判定为 SharedOrAmbiguous 且用户显式请求时提供，evidence 只接受
/// 会话登记且可安全归属的崩溃报告/JVM 致命错误证据。
/// </summary>
public sealed class HostManagedLogSessionGateway(
    IGameSessionService sessions,
    ISessionLogReader reader) : IAdditionLogSessionGateway
{
    public const int MaxBytes = 448 * 1024;
    public const int MaxArtifactIdLength = 128;

    private static readonly HashSet<string> SupportedEvidenceKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        SessionArtifactKinds.ClientCrashReport,
        SessionArtifactKinds.ServerCrashReport,
        SessionArtifactKinds.JvmFatalError,
    };

    public async Task<Result<AdditionLogSessionReadResult>> ReadAsync(
        AdditionId caller,
        string instanceId,
        string sessionId,
        string sourceKind,
        string? artifactId,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.IsValidInstanceId(instanceId) || !GameSessionStore.IsSafeSessionId(sessionId))
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.session_not_found", "找不到指定日志会话。");
        }

        var session = sessions.Get(sessionId);
        if (session is null)
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.session_not_found", "找不到指定日志会话。");
        }

        if (string.IsNullOrWhiteSpace(session.Manifest.InstanceId) ||
            !string.Equals(session.Manifest.InstanceId, instanceId, StringComparison.Ordinal))
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.session_instance_mismatch",
                "该日志会话不属于指定实例。");
        }

        var normalized = sourceKind?.Trim().ToLowerInvariant() ?? string.Empty;
        var limit = Math.Clamp(maxBytes <= 0 ? MaxBytes : maxBytes, 1, MaxBytes);
        var warnings = BuildSessionWarnings(session.Manifest);
        try
        {
            return normalized switch
            {
                "game_log" or "stdout" or "stderr" or "shared_game_log" =>
                    await ReadLogAsync(session, normalized, limit, warnings, cancellationToken).ConfigureAwait(false),
                "evidence" =>
                    await ReadEvidenceAsync(session, artifactId, limit, warnings, cancellationToken).ConfigureAwait(false),
                _ => Result<AdditionLogSessionReadResult>.Fail(
                    "log_sessions.source_invalid",
                    $"不支持的会话日志来源：{sourceKind}"),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.read_failed",
                "读取会话日志失败。",
                exception.Message);
        }
    }

    private async Task<Result<AdditionLogSessionReadResult>> ReadLogAsync(
        GameLogSession session,
        string normalized,
        int limit,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var kind = normalized switch
        {
            "stdout" => SessionLogSourceKind.Stdout,
            "stderr" => SessionLogSourceKind.Stderr,
            _ => SessionLogSourceKind.GameLog,
        };
        var source = reader
            .DescribeSources(session)
            .FirstOrDefault(item => item.Kind == kind);
        if (source is null)
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.source_unavailable",
                "该会话没有可读取的对应日志来源。");
        }

        if (source.Availability is not (SessionSourceAvailability.Available or SessionSourceAvailability.Partial))
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.source_unavailable",
                string.IsNullOrWhiteSpace(source.Warning)
                    ? $"会话日志来源当前不可用（{source.Availability}）。"
                    : source.Warning);
        }

        if (source.Path is null)
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.source_unavailable", "会话日志来源路径不可用。");
        }

        if (normalized == "shared_game_log")
        {
            if (source.Ownership != ArtifactOwnership.SharedOrAmbiguous)
            {
                return Result<AdditionLogSessionReadResult>.Fail(
                    "log_sessions.source_unavailable",
                    "该会话没有可用的共享 latest.log 歧义来源。");
            }

            warnings.Add(string.IsNullOrWhiteSpace(source.Warning)
                ? "来源为实例共享的 latest.log，可能包含其他启动会话的内容。"
                : source.Warning);
        }
        else
        {
            if (source.Ownership != ArtifactOwnership.Direct)
            {
                return Result<AdditionLogSessionReadResult>.Fail(
                    "log_sessions.source_unavailable",
                    $"来源归属为 {source.Ownership}，不是会话专属来源。");
            }

            if (!IsInsideDirectory(source.Path, session.DirectoryPath))
            {
                return Result<AdditionLogSessionReadResult>.Fail(
                    "log_sessions.source_invalid",
                    "会话日志来源不在会话目录内。");
            }
        }

        var chunk = await reader.ReadLatestAsync(session, kind, limit, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(chunk.Error) && chunk.Lines.Count == 0)
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.read_failed", "读取会话日志失败。", chunk.Error);
        }

        if (!string.IsNullOrWhiteSpace(chunk.Error))
        {
            warnings.Add(chunk.Error!);
        }

        var text = string.Join('\n', chunk.Lines);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length == 0)
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.source_unavailable",
                "会话日志来源为空或尚未产生内容。");
        }

        var total = source.Size is { } size && size >= 0 ? Math.Max(size, bytes.Length) : bytes.Length;
        var truncated = chunk.StartOffset > 0 || chunk.HasMoreBefore;
        if (!string.IsNullOrWhiteSpace(source.Warning) && !warnings.Contains(source.Warning))
        {
            warnings.Add(source.Warning);
        }

        return Result<AdditionLogSessionReadResult>.Ok(new AdditionLogSessionReadResult(
            bytes,
            normalized,
            source.Ownership?.ToString() ?? "Unknown",
            session.Manifest.LogIsolation,
            session.Manifest.CaptureMode,
            truncated,
            total,
            ArtifactKind: null,
            SourceName: $"session/{session.SessionId}/{normalized}",
            warnings));
    }

    private async Task<Result<AdditionLogSessionReadResult>> ReadEvidenceAsync(
        GameLogSession session,
        string? artifactId,
        int limit,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artifactId) ||
            artifactId.Length > MaxArtifactIdLength ||
            artifactId.Any(character => !(char.IsLetterOrDigit(character) || character is '-' or '_' or '.')))
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.source_invalid", "会话证据标识无效。");
        }

        var artifact = session.Manifest.Artifacts.FirstOrDefault(item =>
            string.Equals(item.Id, artifactId, StringComparison.Ordinal));
        if (artifact is null)
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.source_unavailable", "找不到指定会话证据。");
        }

        if (!SupportedEvidenceKinds.Contains(artifact.Kind))
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.source_invalid",
                $"该会话证据类型不支持诊断读取：{artifact.Kind}");
        }

        var item = reader.DescribeEvidence(session).FirstOrDefault(evidence =>
            string.Equals(evidence.Artifact.Id, artifactId, StringComparison.Ordinal));
        if (item is null ||
            item.Availability is not (SessionSourceAvailability.Available or SessionSourceAvailability.Partial))
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.source_unavailable",
                item?.Detail ?? "会话证据当前不可读取。");
        }

        if (artifact.Ownership == ArtifactOwnership.Unassociated)
        {
            return Result<AdditionLogSessionReadResult>.Fail(
                "log_sessions.source_unavailable",
                "会话证据无法安全归属，不能用于诊断。");
        }

        if (!string.IsNullOrWhiteSpace(artifact.Warning))
        {
            warnings.Add(artifact.Warning);
        }

        if (artifact.Ownership != ArtifactOwnership.Direct)
        {
            warnings.Add($"该文件的会话关联度为 {artifact.Ownership}，可能来自其他启动会话。");
        }

        var chunk = await reader
            .ReadEvidenceAsync(session, artifact, limit, SessionEvidenceAnchor.Head, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(chunk.Error) && chunk.Lines.Count == 0)
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.read_failed", "读取会话证据失败。", chunk.Error);
        }

        if (!string.IsNullOrWhiteSpace(chunk.Error))
        {
            warnings.Add(chunk.Error!);
        }

        var text = string.Join('\n', chunk.Lines);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length == 0)
        {
            return Result<AdditionLogSessionReadResult>.Fail("log_sessions.source_unavailable", "会话证据为空。");
        }

        var total = item.Size is { } size && size >= 0 ? Math.Max(size, bytes.Length) : bytes.Length;
        var truncated = chunk.StartOffset > 0 || chunk.HasMoreAfter;
        var fileName = Path.GetFileName(item.Path ?? artifact.CapturedPath ?? artifact.SourcePath ?? artifact.Id);
        return Result<AdditionLogSessionReadResult>.Ok(new AdditionLogSessionReadResult(
            bytes,
            "evidence",
            artifact.Ownership.ToString(),
            session.Manifest.LogIsolation,
            session.Manifest.CaptureMode,
            truncated,
            total,
            artifact.Kind,
            $"session/{session.SessionId}/evidence/{fileName}",
            warnings));
    }

    private static List<string> BuildSessionWarnings(SessionManifest manifest)
    {
        var warnings = new List<string>();
        if (manifest.CaptureDroppedBytes > 0)
        {
            warnings.Add($"会话采集队列丢弃 {manifest.CaptureDroppedBytes} 字节，日志可能不完整。");
        }

        if (!string.IsNullOrWhiteSpace(manifest.CaptureFault))
        {
            warnings.Add($"会话采集故障：{manifest.CaptureFault}");
        }

        if (!string.IsNullOrWhiteSpace(manifest.CaptureDegraded))
        {
            warnings.Add("本次会话采集为降级模式（ECL 退出后可能中断采集）。");
        }

        if (manifest.State == GameSessionState.Interrupted || manifest.State == GameSessionState.CaptureIncomplete)
        {
            warnings.Add($"会话未正常完成（{manifest.State}），日志可能不完整。");
        }

        return warnings;
    }

    private static bool IsInsideDirectory(string path, string directory)
    {
        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 受控 ZIP 归档读取网关（ADR 0055 §11）：宿主解析归档绝对路径，强制校验 zip-slip、条目数、
/// 单条目/总解压尺寸与压缩比；只返回相对条目路径和有界内容分块，不向扩展暴露宿主路径。
/// 内置短生命周期只读 <see cref="ZipArchive"/> LRU 缓存（最多 8 个归档，空闲 20 秒回收），
/// 避免大型整合包扫描与贴图按需加载时反复重解析 ZIP 中央目录。
/// </summary>
public sealed class HostManagedArchiveGateway : IAdditionArchiveGateway, IDisposable
{
    public const int MaxEntries = 32_768;
    public const int MaxListReturnedEntries = 3_500;
    public const int MaxEntryBytes = 16 * 1024 * 1024;
    public const long MaxTotalUncompressedBytes = 512L * 1024 * 1024;
    public const int MaxCompressionRatio = 100;
    public const long CompressionRatioCheckMinBytes = 64 * 1024;
    public const int MaxCachedArchives = 8;
    public static readonly TimeSpan CacheIdleTtl = TimeSpan.FromSeconds(20);

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CachedArchive> _cache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public async Task<Result<string>> ListAsync(string sourceAbsolutePath, CancellationToken cancellationToken = default)
    {
        var acquired = AcquireArchive(sourceAbsolutePath, cancellationToken);
        if (!acquired.IsSuccess)
        {
            return Result<string>.Fail(acquired.Error!);
        }

        var cached = acquired.Value!;
        try
        {
            await cached.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return Result<string>.Ok(cached.SerializedListJson);
            }
            finally
            {
                cached.Gate.Release();
            }
        }
        finally
        {
            ReleaseArchive(cached);
        }
    }

    public async Task<Result<AdditionArchiveEntrySlice>> ReadEntryAsync(
        string sourceAbsolutePath,
        string normalizedEntryPath,
        long offset,
        int length,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length is < 1 or > AdditionResourceBroker.MaxInstanceStreamChunkBytes ||
            !TryNormalizeEntryPath(normalizedEntryPath, out var entryPath))
        {
            return Result<AdditionArchiveEntrySlice>.Fail("archive.slice_invalid", "归档条目读取参数无效。");
        }

        var acquired = AcquireArchive(sourceAbsolutePath, cancellationToken);
        if (!acquired.IsSuccess)
        {
            return Result<AdditionArchiveEntrySlice>.Fail(acquired.Error!);
        }

        var cached = acquired.Value!;
        try
        {
            await cached.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!cached.EntriesByNormalizedPath.TryGetValue(entryPath, out var entry))
                {
                    return Result<AdditionArchiveEntrySlice>.Fail("archive.entry_missing", "归档条目不存在。");
                }

                if (entry.Length > MaxEntryBytes)
                {
                    return Result<AdditionArchiveEntrySlice>.Fail("archive.entry_too_large", "归档条目超出大小上限。");
                }

                if (offset > entry.Length)
                {
                    return Result<AdditionArchiveEntrySlice>.Fail("archive.slice_invalid", "读取偏移超出条目长度。");
                }

                var toRead = (int)Math.Min(length, entry.Length - offset);
                var buffer = new byte[toRead];
                var read = 0;
                long actualDecompressed = 0;
                await using (var content = entry.Open())
                {
                    if (offset > 0)
                    {
                        var skipped = 0L;
                        var skipBuffer = new byte[8192];
                        while (skipped < offset)
                        {
                            var skip = await content.ReadAsync(skipBuffer.AsMemory(0, (int)Math.Min(skipBuffer.Length, offset - skipped)), cancellationToken)
                                .ConfigureAwait(false);
                            if (skip == 0)
                            {
                                break;
                            }

                            skipped += skip;
                            actualDecompressed += skip;
                            if (actualDecompressed > MaxEntryBytes)
                            {
                                return Result<AdditionArchiveEntrySlice>.Fail("archive.entry_too_large", "归档条目实际解压长度超出上限。");
                            }
                        }
                    }

                    while (read < toRead)
                    {
                        var count = await content.ReadAsync(buffer.AsMemory(read, toRead - read), cancellationToken).ConfigureAwait(false);
                        if (count == 0)
                        {
                            break;
                        }

                        read += count;
                        actualDecompressed += count;
                        if (actualDecompressed > MaxEntryBytes)
                        {
                            return Result<AdditionArchiveEntrySlice>.Fail("archive.entry_too_large", "归档条目实际解压长度超出上限。");
                        }
                    }
                }

                return Result<AdditionArchiveEntrySlice>.Ok(new AdditionArchiveEntrySlice(
                    read == buffer.Length ? buffer : buffer[..read],
                    entry.Length,
                    offset));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                InvalidateCached(cached);
                return Result<AdditionArchiveEntrySlice>.Fail(
                    "archive.corrupt",
                    "归档条目无法安全读取。",
                    exception.Message);
            }
            finally
            {
                cached.Gate.Release();
            }
        }
        finally
        {
            ReleaseArchive(cached);
        }
    }

    public void Dispose()
    {
        List<CachedArchive> toDispose;
        lock (_cacheLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toDispose = [];
            foreach (var entry in _cache.Values)
            {
                entry.Evicted = true;
                if (entry.ActiveUsers == 0)
                {
                    toDispose.Add(entry);
                }
            }

            _cache.Clear();
        }

        foreach (var entry in toDispose)
        {
            entry.DisposeUnderlying();
        }
    }

    private Result<CachedArchive> AcquireArchive(string sourceAbsolutePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceAbsolutePath) || !Path.IsPathFullyQualified(sourceAbsolutePath))
        {
            return Result<CachedArchive>.Fail("archive.corrupt", "归档无法安全读取。", "归档路径无效。");
        }

        var fullPath = Path.GetFullPath(sourceAbsolutePath);
        DateTime lastWriteUtc;
        long fileLength;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return Result<CachedArchive>.Fail("archive.corrupt", "归档无法安全读取。", "归档文件不存在。");
            }

            lastWriteUtc = info.LastWriteTimeUtc;
            fileLength = info.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<CachedArchive>.Fail("archive.corrupt", "归档无法安全读取。", exception.Message);
        }

        var now = DateTimeOffset.UtcNow;
        List<CachedArchive> toDispose = [];
        lock (_cacheLock)
        {
            if (_disposed)
            {
                return Result<CachedArchive>.Fail("archive.corrupt", "归档网关已释放。");
            }

            EvictExpiredLocked(now, toDispose);

            if (_cache.TryGetValue(fullPath, out var existing))
            {
                if (!existing.Evicted &&
                    existing.LastWriteUtc == lastWriteUtc &&
                    existing.FileLength == fileLength)
                {
                    existing.LastAccessUtc = now;
                    existing.ActiveUsers++;
                    DisposeOutsideLock(toDispose);
                    return Result<CachedArchive>.Ok(existing);
                }

                _cache.Remove(fullPath);
                existing.Evicted = true;
                if (existing.ActiveUsers == 0)
                {
                    toDispose.Add(existing);
                }
            }
        }

        DisposeOutsideLock(toDispose);

        var built = OpenAndIndexArchive(fullPath, lastWriteUtc, fileLength, now, cancellationToken);
        if (!built.IsSuccess)
        {
            return built;
        }

        var created = built.Value!;
        List<CachedArchive> evicted = [];
        lock (_cacheLock)
        {
            if (_disposed)
            {
                created.DisposeUnderlying();
                return Result<CachedArchive>.Fail("archive.corrupt", "归档网关已释放。");
            }

            if (_cache.TryGetValue(fullPath, out var raced))
            {
                if (!raced.Evicted && raced.LastWriteUtc == lastWriteUtc && raced.FileLength == fileLength)
                {
                    raced.LastAccessUtc = now;
                    raced.ActiveUsers++;
                    created.DisposeUnderlying();
                    return Result<CachedArchive>.Ok(raced);
                }

                _cache.Remove(fullPath);
                raced.Evicted = true;
                if (raced.ActiveUsers == 0)
                {
                    evicted.Add(raced);
                }
            }

            created.ActiveUsers = 1;
            _cache[fullPath] = created;
            TrimToCapacityLocked(evicted);
        }

        DisposeOutsideLock(evicted);
        return Result<CachedArchive>.Ok(created);
    }

    private void ReleaseArchive(CachedArchive cached)
    {
        var shouldDispose = false;
        lock (_cacheLock)
        {
            cached.ActiveUsers--;
            cached.LastAccessUtc = DateTimeOffset.UtcNow;
            if (cached.Evicted && cached.ActiveUsers == 0)
            {
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            cached.DisposeUnderlying();
        }
    }

    private void InvalidateCached(CachedArchive cached)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cached.FullPath, out var current) && ReferenceEquals(current, cached))
            {
                _cache.Remove(cached.FullPath);
            }

            cached.Evicted = true;
        }
    }

    private void EvictExpiredLocked(DateTimeOffset now, List<CachedArchive> toDispose)
    {
        List<string>? expiredKeys = null;
        foreach (var pair in _cache)
        {
            if (pair.Value.ActiveUsers == 0 && now - pair.Value.LastAccessUtc > CacheIdleTtl)
            {
                expiredKeys ??= [];
                expiredKeys.Add(pair.Key);
            }
        }

        if (expiredKeys is null)
        {
            return;
        }

        foreach (var key in expiredKeys)
        {
            var entry = _cache[key];
            _cache.Remove(key);
            entry.Evicted = true;
            toDispose.Add(entry);
        }
    }

    private void TrimToCapacityLocked(List<CachedArchive> toDispose)
    {
        while (_cache.Count > MaxCachedArchives)
        {
            var victim = _cache
                .Where(pair => pair.Value.ActiveUsers == 0)
                .OrderBy(pair => pair.Value.LastAccessUtc)
                .Select(pair => pair.Key)
                .FirstOrDefault();
            if (victim is null)
            {
                break;
            }

            var entry = _cache[victim];
            _cache.Remove(victim);
            entry.Evicted = true;
            toDispose.Add(entry);
        }
    }

    private static void DisposeOutsideLock(List<CachedArchive> items)
    {
        foreach (var item in items)
        {
            item.DisposeUnderlying();
        }
    }

    private static Result<CachedArchive> OpenAndIndexArchive(
        string fullPath,
        DateTime lastWriteUtc,
        long fileLength,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        FileStream? stream = null;
        ZipArchive? archive = null;
        try
        {
            stream = OpenArchive(fullPath);
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaxEntries)
            {
                archive.Dispose();
                return Result<CachedArchive>.Fail("archive.too_many_entries", $"归档条目超过 {MaxEntries} 个上限。");
            }

            long total = 0;
            var entries = new List<AdditionArchiveEntryInfo>(archive.Entries.Count);
            var lookup = new Dictionary<string, ZipArchiveEntry>(archive.Entries.Count, StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryNormalizeEntryPath(entry.FullName, out var normalized))
                {
                    archive.Dispose();
                    return Result<CachedArchive>.Fail("archive.unsafe_entry", $"归档包含不安全条目路径：{entry.FullName}");
                }

                if (entry.Length > MaxEntryBytes)
                {
                    archive.Dispose();
                    return Result<CachedArchive>.Fail("archive.entry_too_large", $"归档条目超出 {MaxEntryBytes} 字节上限：{normalized}");
                }

                total += entry.Length;
                if (total > MaxTotalUncompressedBytes)
                {
                    archive.Dispose();
                    return Result<CachedArchive>.Fail("archive.total_too_large", $"归档解压总量超出 {MaxTotalUncompressedBytes} 字节上限。");
                }

                if (entry.Length > CompressionRatioCheckMinBytes && entry.CompressedLength > 0 &&
                    entry.Length / entry.CompressedLength > MaxCompressionRatio)
                {
                    archive.Dispose();
                    return Result<CachedArchive>.Fail("archive.ratio_exceeded", $"归档条目压缩比异常：{normalized}");
                }

                lookup.TryAdd(normalized, entry);
                entries.Add(new AdditionArchiveEntryInfo(
                    Path.GetFileName(normalized),
                    normalized,
                    entry.Length == 0 && entry.FullName.EndsWith('/'),
                    entry.Length,
                    entry.CompressedLength,
                    new DateTimeOffset(entry.LastWriteTime.UtcDateTime)));
            }

            var truncated = false;
            if (entries.Count > MaxListReturnedEntries)
            {
                // 大型模组/client.jar（上万个 .class）优先保留 data/、assets/、shaders/、META-INF/ 资源条目，避免超出 2MB IPC 帧上限
                entries = entries
                    .OrderByDescending(e => IsHighPriorityResourcePath(e.RelativePath))
                    .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxListReturnedEntries)
                    .ToList();
                truncated = true;
            }

            entries.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.RelativePath, right.RelativePath));
            var listJson = JsonSerializer.Serialize(
                new { entries, truncated },
                AdditionRuntimeProtocol.JsonOptions);
            return Result<CachedArchive>.Ok(new CachedArchive(
                fullPath,
                lastWriteUtc,
                fileLength,
                stream,
                archive,
                lookup,
                listJson,
                now));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            archive?.Dispose();
            if (archive is null)
            {
                stream?.Dispose();
            }

            return Result<CachedArchive>.Fail(
                "archive.corrupt",
                "归档无法安全读取。",
                exception.Message);
        }
    }

    private sealed class CachedArchive(
        string fullPath,
        DateTime lastWriteUtc,
        long fileLength,
        FileStream stream,
        ZipArchive archive,
        Dictionary<string, ZipArchiveEntry> entriesByNormalizedPath,
        string serializedListJson,
        DateTimeOffset lastAccessUtc)
    {
        public string FullPath { get; } = fullPath;
        public DateTime LastWriteUtc { get; } = lastWriteUtc;
        public long FileLength { get; } = fileLength;
        public Dictionary<string, ZipArchiveEntry> EntriesByNormalizedPath { get; } = entriesByNormalizedPath;
        public string SerializedListJson { get; } = serializedListJson;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset LastAccessUtc { get; set; } = lastAccessUtc;
        public int ActiveUsers { get; set; }
        public bool Evicted { get; set; }

        public void DisposeUnderlying()
        {
            archive.Dispose();
            stream.Dispose();
            Gate.Dispose();
        }
    }

    private static bool IsHighPriorityResourcePath(string relativePath) =>
        relativePath.StartsWith("data/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("mcmod.info", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("fabric.mod.json", StringComparison.OrdinalIgnoreCase);

    private static FileStream OpenArchive(string absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathFullyQualified(absolutePath))
        {
            throw new InvalidDataException("归档路径无效。");
        }

        return new FileStream(
            Path.GetFullPath(absolutePath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            useAsync: true);
    }

    private static bool TryNormalizeEntryPath(string? entryName, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(entryName) || entryName.Length > 1024)
        {
            return false;
        }

        var candidate = entryName.Replace('\\', '/').TrimEnd('/');
        if (candidate.Length == 0 || candidate.StartsWith('/') || candidate.Contains(':') || candidate.Contains('\0') ||
            candidate.Split('/').Any(segment => segment is "" or "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')))
        {
            return false;
        }

        foreach (var character in candidate)
        {
            if (character < 0x20)
            {
                return false;
            }
        }

        normalized = candidate;
        return true;
    }
}
