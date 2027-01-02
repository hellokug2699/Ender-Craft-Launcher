// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ecl.Additions;

/// <summary>
/// 稳定且全局唯一的 Addition ID，例如 <c>ecl.vanilla-toolkit</c>。只允许小写字母、数字、
/// 点与连字符；它用于目录名与依赖引用，不接受路径分隔符（ADR 0032 §6）。
/// </summary>
public readonly partial struct AdditionId : IEquatable<AdditionId>
{
    public AdditionId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !IdRegex().IsMatch(value))
        {
            throw new ArgumentException($"Addition ID 无效：{value}", nameof(value));
        }

        Value = value;
    }

    public string Value { get; }

    public static bool TryParse([NotNullWhen(true)] string? value, out AdditionId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(value) || !IdRegex().IsMatch(value))
        {
            return false;
        }

        id = new AdditionId(value);
        return true;
    }

    public static AdditionId Parse(string value) =>
        TryParse(value, out var id) ? id : throw new FormatException($"Addition ID 无效：{value}");

    public bool Equals(AdditionId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is AdditionId other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    public static bool operator ==(AdditionId left, AdditionId right) => left.Equals(right);

    public static bool operator !=(AdditionId left, AdditionId right) => !left.Equals(right);

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex("^[a-z0-9]+(?:[.-][a-z0-9]+)*$")]
    private static partial Regex IdRegex();
}

public enum AdditionType
{
    Feature,
    Data,
}

/// <summary>
/// Manifest / catalog 中声明的一项宿主能力。声明只引用宿主定义的稳定 Capability ID 和版本，
/// 不能自行定义权限语义；是否必需由扩展声明，实际是否授予由用户和宿主决定（ADR 0053）。
/// </summary>
public sealed record AdditionCapabilityDeclaration(
    string Id,
    string Version,
    bool Required,
    string? Purpose = null)
{
    /// <summary>能力所需的资源目标范围（例如 HTTPS 来源白名单）；具体合法性由宿主能力定义决定。</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];
}

/// <summary>宿主代扩展发起的 HTTPS 请求（ADR 0053 §8）。不携带或注入用户凭据。</summary>
public sealed record AdditionHostHttpRequest(
    string Method,
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    byte[]? Content = null);

public sealed record AdditionHostHttpResult(
    bool Success,
    int StatusCode = 0,
    string? ContentType = null,
    byte[]? Content = null,
    string? Location = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AdditionHostInstanceSummary(
    string Id,
    string Name,
    string GameVersion,
    string Loader,
    string? LoaderVersion = null);

public sealed record AdditionHostInstanceListResult(
    bool Success,
    IReadOnlyList<AdditionHostInstanceSummary> Instances,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AdditionHostOperationResult(
    bool Success,
    string? PayloadJson = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// 宿主提供给扩展的最低上下文。扩展不能获得启动器内部对象、ViewModel 或 UI 线程；
/// 所有受保护访问都通过宿主 API 转发到拥有权限检查与资源约束的进程。
/// </summary>
public interface IAdditionModule
{
    ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken);

    ValueTask ShutdownAsync(CancellationToken cancellationToken);
}

/// <summary>可选命令入口：用于在不绕过宿主 API 的前提下响应运行时命令。</summary>
public interface IAdditionModuleCommandHandler
{
    ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken);
}

public sealed record AdditionModuleCommandResult(
    bool Success,
    string? Payload = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AdditionHostDataResult(
    bool Success,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    byte[]? Content = null);

/// <summary>会话日志读取的归属与完整性元数据；绝不包含文件系统路径。</summary>
public sealed record AdditionLogSessionMetadata(
    string SourceKind,
    string Ownership,
    string LogIsolation,
    string CaptureMode,
    bool Truncated,
    long TotalBytes,
    string? ArtifactKind,
    string? SourceName,
    IReadOnlyList<string> Warnings);

/// <summary>宿主受控的 ECL 会话日志/证据读取结果；内容窗口与元数据均经过 Broker 边界。</summary>
public sealed record AdditionHostLogSessionResult(
    bool Success,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    byte[]? Content = null,
    AdditionLogSessionMetadata? Metadata = null);

/// <summary>分块读取（实例文件或扩展临时工作区）的元数据；绝不包含文件系统路径。</summary>
public sealed record AdditionHostFileSliceMetadata(
    long TotalBytes,
    long Offset,
    bool HasMore,
    DateTimeOffset ModifiedAtUtc);

/// <summary>只读分块读取结果：内容窗口 + 总量/偏移/修改时间等元数据。</summary>
public sealed record AdditionHostFileSliceResult(
    bool Success,
    byte[]? Content = null,
    long TotalBytes = 0,
    long Offset = 0,
    bool HasMore = false,
    DateTimeOffset ModifiedAtUtc = default,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>目录列表条目（实例目录或扩展临时工作区）：路径相对根目录，不含绝对路径。</summary>
public sealed record AdditionHostDirectoryEntry(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long? Size,
    DateTimeOffset ModifiedAtUtc,
    string TypeId,
    bool IsLink = false);

/// <summary>有界目录列表结果；超过上限时 Truncated 为 true，不静默假装完整。</summary>
public sealed record AdditionHostDirectoryListResult(
    bool Success,
    IReadOnlyList<AdditionHostDirectoryEntry> Entries,
    bool Truncated = false,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>文档会话操作请求（ADR 0055 §11）。作用域只限扩展自有数据目录或隔离临时工作区，不接受任意绝对路径。</summary>
public sealed record AdditionDocumentRequest(
    string Action,
    string? Scope = null,
    string? RelativePath = null,
    string? SessionId = null,
    int ExpectedRevision = 0,
    bool DiscardChanges = false,
    long Offset = 0,
    int Length = 0);

/// <summary>宿主 Document Service 受控结果：会话/内容元数据放在 PayloadJson，读取内容放在 Content。</summary>
public sealed record AdditionHostDocumentResult(
    bool Success,
    string? PayloadJson = null,
    byte[]? Content = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>宿主受控二进制/元数据组合结果（归档条目读取等）。</summary>
public sealed record AdditionHostPayloadResult(
    bool Success,
    string? PayloadJson = null,
    byte[]? Content = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>用户文件选择/导入请求；宿主弹窗与文件读取完全由宿主完成，扩展只收到暂存后的相对路径与元数据。</summary>
public sealed record AdditionFileImportRequest(
    string? Title = null,
    IReadOnlyList<string>? AllowedExtensions = null,
    int MaxBytes = 0);

/// <summary>受控归档操作（list / read）；来源仅限实例文件或扩展临时工作区，条目路径由宿主规范化。</summary>
public sealed record AdditionArchiveRequest(
    string Action,
    string SourceScope,
    string? InstanceId = null,
    string? RelativePath = null,
    string? EntryPath = null,
    long Offset = 0,
    int Length = 0);

/// <summary>实例受控事务写入（stage / commit）：大文件先分块暂存在隔离工作区，再经实例事务提交并提供来源哈希与并发检查。</summary>
public sealed record AdditionInstanceCommitRequest(
    string Action,
    string? InstanceId = null,
    string? RelativePath = null,
    string? StagedRelativePath = null,
    string? ExpectedStagedSha256 = null);

/// <summary>经宿主 Event Bus 投递的受控事件；不含大文件或二进制内容。</summary>
public sealed record AdditionEventMessage(
    string Topic,
    string? PayloadJson,
    string? Source,
    DateTimeOffset PublishedAt);

/// <summary>Event Bus 操作（publish / subscribe / unsubscribe）。订阅前缀必须经清单 targets 授权。</summary>
public sealed record AdditionEventRequest(
    string Action,
    string? Topic = null,
    string? TopicPrefix = null,
    string? SubscriptionId = null,
    int Capacity = 64,
    string? PayloadJson = null);

/// <summary>
/// 受控文件导出或显式确认的源文件替换请求（ADR 0068 §4）：
/// 导出为新文件与破坏性替换严格分离；替换必须显式确认并提供源文件指纹。
/// </summary>
public sealed record AdditionFileExportRequest(
    string Action,
    string WorkspaceRelativePath,
    string? SuggestedFileName = null,
    string? Title = null,
    string? ExpectedSourceSha256 = null,
    bool ConfirmDestructiveReplace = false);

/// <summary>Core 托管音频播放控制请求（ADR 0067 §2）：状态与快速暂停由 Core 权威持有。</summary>
public sealed record AdditionAudioPlaybackRequest(
    string Action,
    string? SourceScope = null,
    string? RelativePath = null,
    double? Volume = null,
    long? PositionMs = null,
    string? TrackTitle = null);

/// <summary>Minecraft Java Agent 音量桥接请求（ADR 0067 §3–§6）：仅对用户选定且授权的实例生效。</summary>
public sealed record AdditionAudioBridgeRequest(
    string Action,
    string? InstanceId = null,
    string? AgentRelativePath = null,
    string? AgentSha256 = null,
    double? MusicVolume = null,
    string? VariantId = null,
    string? MinecraftVersion = null,
    string? Loader = null,
    string? AdapterProfile = null,
    int? MinJavaMajor = null);

/// <summary>由运行时实现的最小宿主 API；隔离宿主进程只能通过 IPC 调用它。</summary>
public interface IAdditionHostOperations
{
    Task<AdditionHostDataResult> ReadSelfDataAsync(string relativePath, CancellationToken cancellationToken = default);

    Task<AdditionHostDataResult> WriteSelfDataAsync(
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default);

    Task<AdditionHostHttpResult> SendHttpAsync(AdditionHostHttpRequest request, CancellationToken cancellationToken = default);

    Task<AdditionHostInstanceListResult> ListManagedInstancesAsync(CancellationToken cancellationToken = default);

    Task<AdditionHostDataResult> ReadInstanceFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 分块读取受管理实例内的文件片段（offset + length），用于 Region/ZIP/媒体等大文件流式访问；
    /// 路径、偏移与分块大小均由宿主校验，不返回绝对路径。
    /// </summary>
    Task<AdditionHostFileSliceResult> ReadInstanceFileSliceAsync(
        string instanceId,
        string relativePath,
        long offset,
        int length,
        CancellationToken cancellationToken = default);

    /// <summary>有界列举受管理实例内某个目录的直接子项；只返回相对路径与元数据。</summary>
    Task<AdditionHostDirectoryListResult> ListInstanceDirectoryAsync(
        string instanceId,
        string relativePath,
        int maxEntries = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取 ECL 管理的游戏日志会话来源（game_log/stdout/stderr/shared_game_log/evidence）。
    /// sourceKind 与会话归属由宿主校验；只返回有界窗口、归属元数据与警告，不返回路径。
    /// </summary>
    Task<AdditionHostLogSessionResult> ReadLogSessionAsync(
        string instanceId,
        string sessionId,
        string sourceKind,
        string? artifactId,
        int maxBytes,
        CancellationToken cancellationToken = default);

    Task<AdditionHostOperationResult> WriteInstanceFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>读取清单声明且已授权的 Data Addition 中的只读数据文件（经宿主逐文件哈希校验）。</summary>
    Task<AdditionHostDataResult> ReadAdditionDataAsync(
        string additionId,
        string relativePath,
        CancellationToken cancellationToken = default);

    Task<AdditionHostOperationResult> ExecuteCredentialOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>执行宿主受控的实时 Profiler 会话操作（backends/start/stop/get）。</summary>
    Task<AdditionHostOperationResult> ExecuteProfilerOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>分块读取实时 Profiler 会话产出的归一化证据（仅限该会话输出）。</summary>
    Task<AdditionHostDataResult> ReadProfilerOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行宿主受控的 GitHub 项目操作（account/discussions/create-issue/create-comment/update-issue/close-issue）。
    /// 固定仓库、用户令牌与写入权限校验全部由宿主完成，令牌不会返回给扩展。
    /// </summary>
    Task<AdditionHostOperationResult> ExecuteGitHubOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取扩展隔离临时工作区中的文件片段；工作区位于 ECL 数据目录内，与扩展自有数据目录、其他扩展与实例隔离。
    /// </summary>
    Task<AdditionHostFileSliceResult> ReadTempWorkspaceFileAsync(
        string relativePath,
        long offset = 0,
        int length = 0,
        CancellationToken cancellationToken = default);

    /// <summary>写入扩展隔离临时工作区文件（覆盖或追加）；单次内容与文件/工作区总量均有上限。</summary>
    Task<AdditionHostOperationResult> WriteTempWorkspaceFileAsync(
        string relativePath,
        byte[] content,
        bool append = false,
        CancellationToken cancellationToken = default);

    /// <summary>删除扩展隔离临时工作区中的单个文件；不能删除目录本身或越界路径。</summary>
    Task<AdditionHostOperationResult> DeleteTempWorkspaceFileAsync(
        string relativePath,
        CancellationToken cancellationToken = default);

    /// <summary>有界列举扩展隔离临时工作区目录的直接子项。</summary>
    Task<AdditionHostDirectoryListResult> ListTempWorkspaceDirectoryAsync(
        string relativePath,
        int maxEntries = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 通过宿主 Document Service 执行可编辑文档会话操作（open/read/content/update/save/revert/close/list-recoverable/recover）。
    /// 只允许扩展自有数据目录或隔离临时工作区中的相对路径；会话修订冲突与磁盘冲突由宿主检测。
    /// </summary>
    Task<AdditionHostDocumentResult> ExecuteDocumentOperationAsync(
        AdditionDocumentRequest request,
        byte[]? content = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取当前账户（或指定账户）的只读外观摘要与皮肤 PNG；复用 Core 账户外观读取，不返回任何令牌。
    /// </summary>
    Task<AdditionHostOperationResult> ReadAccountAppearanceAsync(
        string? accountId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 用户显式选择本地文件后由宿主有界读取并暂存到扩展隔离临时工作区；扩展不获得绝对路径。
    /// </summary>
    Task<AdditionHostOperationResult> ImportUserFileAsync(
        AdditionFileImportRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>安全列举或分块读取 ZIP 归档条目（zip-slip、条目数、尺寸与压缩比均由宿主校验）。</summary>
    Task<AdditionHostPayloadResult> ExecuteArchiveOperationAsync(
        AdditionArchiveRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>大文件先 stage 到隔离工作区，再经实例事务提交（并发检查/快照/恢复由实例引擎负责）。</summary>
    Task<AdditionHostOperationResult> ExecuteInstanceCommitAsync(
        AdditionInstanceCommitRequest request,
        byte[]? stagedChunk = null,
        CancellationToken cancellationToken = default);

    /// <summary>发布自身命名空间事件、订阅获准主题前缀或取消订阅（ADR 0055 §10）。</summary>
    Task<AdditionHostOperationResult> ExecuteEventOperationAsync(
        AdditionEventRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>将扩展隔离工作区中的成品导出为新文件，或在用户显式确认与指纹校验后替换源文件（ADR 0068 §4）。</summary>
    Task<AdditionHostOperationResult> ExportWorkspaceFileAsync(
        AdditionFileExportRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new AdditionHostOperationResult(
            false,
            ErrorCode: "additions.gateway_unavailable",
            ErrorMessage: "宿主未提供文件导出网关。"));

    /// <summary>控制 Core 托管音频播放会话（load/play/pause/stop/seek/volume/status，ADR 0067 §2）。</summary>
    Task<AdditionHostOperationResult> ExecuteAudioPlaybackAsync(
        AdditionAudioPlaybackRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new AdditionHostOperationResult(
            false,
            ErrorCode: "additions.gateway_unavailable",
            ErrorMessage: "宿主未提供音频播放网关。"));

    /// <summary>控制经用户显式授权的 Minecraft Java Agent 音量桥接（configure/status/set-volume/release，ADR 0067 §3–§6）。</summary>
    Task<AdditionHostOperationResult> ExecuteAudioBridgeAsync(
        AdditionAudioBridgeRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new AdditionHostOperationResult(
            false,
            ErrorCode: "additions.gateway_unavailable",
            ErrorMessage: "宿主未提供 Minecraft Audio Bridge 网关。"));
}

/// <summary>可选事件处理器：隔离宿主接收经 ECL Event Bus 授权投递的事件，不能直连其他 Addition。</summary>
public interface IAdditionModuleEventHandler
{
    ValueTask HandleEventAsync(
        AdditionEventMessage message,
        AdditionHostContext context,
        CancellationToken cancellationToken);
}

public sealed class AdditionHostContext
{
    private readonly IAdditionHostOperations _operations;

    public AdditionHostContext(
        AdditionId id,
        string additionVersion,
        string coreApiVersion,
        string runtimeId,
        IAdditionHostOperations operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        Id = id;
        AdditionVersion = additionVersion;
        CoreApiVersion = coreApiVersion;
        RuntimeId = runtimeId;
        _operations = operations;
    }

    public AdditionId Id { get; }

    public string AdditionVersion { get; }

    public string CoreApiVersion { get; }

    public string RuntimeId { get; }

    public Task<AdditionHostDataResult> ReadSelfDataAsync(
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.ReadSelfDataAsync(relativePath, cancellationToken);

    public Task<AdditionHostDataResult> WriteSelfDataAsync(
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default) =>
        _operations.WriteSelfDataAsync(relativePath, content, cancellationToken);

    public Task<AdditionHostHttpResult> SendHttpAsync(
        AdditionHostHttpRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.SendHttpAsync(request, cancellationToken);

    public Task<AdditionHostInstanceListResult> ListManagedInstancesAsync(CancellationToken cancellationToken = default) =>
        _operations.ListManagedInstancesAsync(cancellationToken);

    public Task<AdditionHostDataResult> ReadInstanceFileAsync(
        string instanceId,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.ReadInstanceFileAsync(instanceId, relativePath, cancellationToken);

    public Task<AdditionHostLogSessionResult> ReadLogSessionAsync(
        string instanceId,
        string sessionId,
        string sourceKind,
        string? artifactId,
        int maxBytes,
        CancellationToken cancellationToken = default) =>
        _operations.ReadLogSessionAsync(instanceId, sessionId, sourceKind, artifactId, maxBytes, cancellationToken);

    public Task<AdditionHostOperationResult> WriteInstanceFileAsync(
        string instanceId,
        string relativePath,
        byte[] content,
        CancellationToken cancellationToken = default) =>
        _operations.WriteInstanceFileAsync(instanceId, relativePath, content, cancellationToken);

    public Task<AdditionHostDataResult> ReadAdditionDataAsync(
        string additionId,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.ReadAdditionDataAsync(additionId, relativePath, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteCredentialOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteCredentialOperationAsync(operation, payloadJson, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteProfilerOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteProfilerOperationAsync(operation, payloadJson, cancellationToken);

    public Task<AdditionHostDataResult> ReadProfilerOutputAsync(
        string sessionId,
        long offset,
        int length,
        CancellationToken cancellationToken = default) =>
        _operations.ReadProfilerOutputAsync(sessionId, offset, length, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteGitHubOperationAsync(
        string operation,
        string? payloadJson = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteGitHubOperationAsync(operation, payloadJson, cancellationToken);

    public Task<AdditionHostFileSliceResult> ReadInstanceFileSliceAsync(
        string instanceId,
        string relativePath,
        long offset,
        int length,
        CancellationToken cancellationToken = default) =>
        _operations.ReadInstanceFileSliceAsync(instanceId, relativePath, offset, length, cancellationToken);

    public Task<AdditionHostDirectoryListResult> ListInstanceDirectoryAsync(
        string instanceId,
        string relativePath,
        int maxEntries = 0,
        CancellationToken cancellationToken = default) =>
        _operations.ListInstanceDirectoryAsync(instanceId, relativePath, maxEntries, cancellationToken);

    public Task<AdditionHostFileSliceResult> ReadTempWorkspaceFileAsync(
        string relativePath,
        long offset = 0,
        int length = 0,
        CancellationToken cancellationToken = default) =>
        _operations.ReadTempWorkspaceFileAsync(relativePath, offset, length, cancellationToken);

    public Task<AdditionHostOperationResult> WriteTempWorkspaceFileAsync(
        string relativePath,
        byte[] content,
        bool append = false,
        CancellationToken cancellationToken = default) =>
        _operations.WriteTempWorkspaceFileAsync(relativePath, content, append, cancellationToken);

    public Task<AdditionHostOperationResult> DeleteTempWorkspaceFileAsync(
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _operations.DeleteTempWorkspaceFileAsync(relativePath, cancellationToken);

    public Task<AdditionHostDirectoryListResult> ListTempWorkspaceDirectoryAsync(
        string relativePath,
        int maxEntries = 0,
        CancellationToken cancellationToken = default) =>
        _operations.ListTempWorkspaceDirectoryAsync(relativePath, maxEntries, cancellationToken);

    public Task<AdditionHostDocumentResult> ExecuteDocumentOperationAsync(
        AdditionDocumentRequest request,
        byte[]? content = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteDocumentOperationAsync(request, content, cancellationToken);

    public Task<AdditionHostOperationResult> ReadAccountAppearanceAsync(
        string? accountId = null,
        CancellationToken cancellationToken = default) =>
        _operations.ReadAccountAppearanceAsync(accountId, cancellationToken);

    public Task<AdditionHostOperationResult> ImportUserFileAsync(
        AdditionFileImportRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.ImportUserFileAsync(request, cancellationToken);

    public Task<AdditionHostPayloadResult> ExecuteArchiveOperationAsync(
        AdditionArchiveRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteArchiveOperationAsync(request, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteInstanceCommitAsync(
        AdditionInstanceCommitRequest request,
        byte[]? stagedChunk = null,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteInstanceCommitAsync(request, stagedChunk, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteEventOperationAsync(
        AdditionEventRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteEventOperationAsync(request, cancellationToken);

    public Task<AdditionHostOperationResult> ExportWorkspaceFileAsync(
        AdditionFileExportRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.ExportWorkspaceFileAsync(request, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteAudioPlaybackAsync(
        AdditionAudioPlaybackRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteAudioPlaybackAsync(request, cancellationToken);

    public Task<AdditionHostOperationResult> ExecuteAudioBridgeAsync(
        AdditionAudioBridgeRequest request,
        CancellationToken cancellationToken = default) =>
        _operations.ExecuteAudioBridgeAsync(request, cancellationToken);
}

/// <summary>
/// 隔离 Addition 宿主进程与 ECL 主进程之间的帧协议常量与编解码。
/// 帧格式：4 字节大端长度 + UTF-8 JSON；接收方必须在分配前拒绝超限帧。
/// </summary>
public static class AdditionRuntimeProtocol
{
    public const int CurrentVersion = 1;
    public const string HandshakeMessageType = "hello";
    public const string HandshakeAckMessageType = "helloAck";
    public const string HostRequestMessageType = "hostRequest";
    public const string HostResponseMessageType = "hostResponse";
    public const string CommandMessageType = "command";
    public const string CommandResponseMessageType = "commandResponse";
    public const string EventMessageType = "event";
    public const string TokenEnvironmentVariable = "ECL_ADDITION_RUNTIME_TOKEN";

    public const int MaxFrameBytes = 8 * 1024 * 1024;
    public const int MaxDataBytes = 512 * 1024;
    public const int MaxCommandsPerSecond = 1000;
    public const int MaxConcurrentHostRequests = 16;
    public const int CommandTimeoutSeconds = 30;
    public const int LongCommandTimeoutSeconds = 300;
    public const int HandshakeTimeoutSeconds = 5;
    public const int ShutdownTimeoutSeconds = 3;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task WriteFrameAsync(Stream stream, object payload, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), JsonOptions);
        if (body.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC 帧超出上限：{body.Length} 字节。");
        }

        var length = BitConverter.GetBytes(body.Length);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(length);
        }

        await stream.WriteAsync(length, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var lengthBytes = new byte[4];
        var read = await ReadExactAsync(stream, lengthBytes, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read != 4)
        {
            throw new InvalidDataException("IPC 帧头不完整。");
        }

        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(lengthBytes);
        }

        var length = BitConverter.ToInt32(lengthBytes, 0);
        if (length <= 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"IPC 帧长度无效：{length}。");
        }

        var body = new byte[length];
        if (await ReadExactAsync(stream, body, cancellationToken).ConfigureAwait(false) != length)
        {
            throw new InvalidDataException("IPC 帧正文不完整。");
        }

        return body;
    }

    public static T Deserialize<T>(ReadOnlySpan<byte> body)
        where T : class
    {
        var value = JsonSerializer.Deserialize<T>(body, JsonOptions);
        return value ?? throw new InvalidDataException("IPC 帧内容为空。");
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return offset;
            }

            offset += read;
        }

        return offset;
    }
}
