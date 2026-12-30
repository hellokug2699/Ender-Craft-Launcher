// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Ecl.Core;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>宿主能力允许的操作类型；不得把只读与写入合并进同一策略（ADR 0053 §2）。</summary>
[Flags]
public enum AdditionCapabilityOperations
{
    None = 0,
    Read = 1,
    Write = 2,
    Create = 4,
    Delete = 8,
    Network = 16,
    Execute = 32,
}

/// <summary>能力目标（targets）的语义类型：HTTPS 来源白名单或 Data Addition ID 白名单。</summary>
public enum AdditionCapabilityTargetKind
{
    HttpsOrigin,
    AdditionId,
    ProfilerBackend,
    EventTopic,
}

/// <summary>
/// 由宿主定义的稳定能力。名称、访问范围、允许操作、执行端点与 API 版本都由宿主给出，
/// 扩展只能在清单中声明引用，不能自定义权限语义（ADR 0053 §2）。
/// </summary>
public sealed record AdditionCapabilityDefinition(
    string Id,
    string Version,
    string Name,
    string Description,
    string Scope,
    AdditionCapabilityOperations Operations,
    string Endpoint,
    string ApiVersion,
    string Trigger,
    bool Revocable,
    bool RequiresTargets = false,
    AdditionCapabilityTargetKind TargetKind = AdditionCapabilityTargetKind.HttpsOrigin,
    bool RequiresProcessModificationWarning = false);

/// <summary>
/// v1 宿主能力目录。当前只开放隔离运行时真实强制执行的两项能力：扩展读取与写入自己的数据目录。
/// 未在此目录声明的能力一律拒绝，不静默降级为宽泛权限。
/// </summary>
public static class AdditionCapabilityCatalog
{
    public const string SelfDataRead = "ecl.additions.self-data.read";
    public const string SelfDataWrite = "ecl.additions.self-data.write";
    public const string NetworkHttpRequest = "ecl.network.http.request";
    public const string InstanceMetadataRead = "ecl.instance.metadata.read";
    public const string InstanceFilesRead = "ecl.instance.files.read";
    public const string InstanceFilesWrite = "ecl.instance.files.write";
    public const string InstanceFilesStreamRead = "ecl.instance.files.stream.read";
    public const string InstanceFilesList = "ecl.instance.files.list";
    public const string AdditionsDataRead = "ecl.additions.data.read";
    public const string TempWorkspaceRead = "ecl.additions.temp-workspace.read";
    public const string TempWorkspaceWrite = "ecl.additions.temp-workspace.write";
    public const string DocumentEdit = "ecl.documents.edit";
    public const string AccountAppearanceRead = "ecl.account.appearance.read";
    public const string FileImport = "ecl.additions.file.import";
    public const string FileExport = "ecl.additions.file.export";
    public const string ArchiveRead = "ecl.additions.archive.read";
    public const string InstanceTransactionWrite = "ecl.instance.files.transaction.write";
    public const string EventsPublish = "ecl.events.publish";
    public const string EventsSubscribe = "ecl.events.subscribe";
    public const string AudioPlayback = "ecl.audio.playback";
    public const string MinecraftAudioBridge = "ecl.minecraft.audio-bridge";
    public const string ProfilerSession = "ecl.instance.profiler.session";
    public const string InstanceLogSessionRead = "ecl.instance.log-session.read";
    public const string GitHubAuthorizedRead = "ecl.github.authorized.read";
    public const string GitHubAuthorizedWrite = "ecl.github.authorized.write";
    public const string CredentialProxyRequest = "ecl.auth.proxy.request";
    public const string CurrentVersion = "1.0.0";
    public const int MaxTargets = 16;

    /// <summary>ADR 0067 §6 规定的高显著性不可折叠进程修改警示原文（禁止删减、弱化或改写）。</summary>
    public const string ProcessModificationWarningHeadline = "此扩展会更改Minecraft进程";
    public const string ProcessModificationWarningDetail = "ECL 音乐播放器依靠Java Agent更改游戏内音量，以避免多音源冲突";

    private static readonly IReadOnlyList<AdditionCapabilityDefinition> Definitions =
    [
        new AdditionCapabilityDefinition(
            SelfDataRead,
            "1.0.0",
            "读取扩展自身数据",
            "读取该扩展专属数据目录中的文件；不能访问其他扩展、实例或任意文件系统位置。",
            "additions/data/<addition-id>/",
            AdditionCapabilityOperations.Read,
            "host.data.read",
            "1.0.0",
            "扩展在初始化或处理用户请求时读取已保存的偏好与数据。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            SelfDataWrite,
            "1.0.0",
            "写入扩展自身数据",
            "在扩展专属数据目录中创建或覆盖文件；路径越界、超限内容与非自有目录会被宿主拒绝。",
            "additions/data/<addition-id>/",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create,
            "host.data.write",
            "1.0.0",
            "扩展保存初始化标记、偏好或用户主动生成的数据。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            NetworkHttpRequest,
            "1.0.0",
            "访问声明的 HTTPS 端点",
            "由宿主代为发送 HTTPS 请求；仅限清单声明并经用户授权的来源，禁止凭据头，不自动跟随跳转。",
            "清单 targets 声明的 HTTPS 来源",
            AdditionCapabilityOperations.Network,
            "network.http.request",
            "1.0.0",
            "扩展处理用户请求时访问已声明的远程 API。",
            Revocable: true,
            RequiresTargets: true),
        new AdditionCapabilityDefinition(
            InstanceMetadataRead,
            "1.0.0",
            "读取受管理实例元数据",
            "列出 ECL 受管理实例的 ID、名称、Minecraft 版本与 Loader；不返回目录路径、日志或凭据。",
            "ecl-managed-instances/metadata",
            AdditionCapabilityOperations.Read,
            "instance.metadata.read",
            "1.0.0",
            "扩展展示或选择目标实例时读取基础元数据。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            InstanceFilesRead,
            "1.0.0",
            "读取受管理实例文件",
            "读取受管理实例游戏目录内的文件；路径由实例引擎规范化并限制在实例目录内，文件大小受限。",
            "ecl-managed-instances/game-directory/files",
            AdditionCapabilityOperations.Read,
            "instance.files.read",
            "1.0.0",
            "扩展分析用户选定实例的配置、模组清单或存档文件时读取内容。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            InstanceFilesWrite,
            "1.0.0",
            "写入受管理实例文件",
            "在受管理实例游戏目录内创建或更新文件；必须经实例引擎事务执行并遵守并发与恢复边界。",
            "ecl-managed-instances/game-directory/files",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create,
            "instance.files.write",
            "1.0.0",
            "扩展执行用户确认的配置修正或受控文件更新。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            InstanceFilesStreamRead,
            "1.0.0",
            "分块读取受管理实例文件",
            "按偏移与长度分块读取受管理实例游戏目录内的大文件（Region、归档、Schematic、媒体等）；只读、路径由实例引擎规范化、单次分块与文件大小受限，不返回文件路径。",
            "ecl-managed-instances/game-directory/files",
            AdditionCapabilityOperations.Read,
            "instance.files.slice",
            "1.0.0",
            "扩展流式解析实例中超出单次读取上限的大文件时读取文件片段。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            InstanceFilesList,
            "1.0.0",
            "列举受管理实例目录",
            "有界列举受管理实例游戏目录内某个目录的直接子项（名称、相对路径、类型、大小、修改时间）；只返回相对路径，不跟随指向实例之外的链接，不返回绝对路径。",
            "ecl-managed-instances/game-directory/files",
            AdditionCapabilityOperations.Read,
            "instance.files.list",
            "1.0.0",
            "扩展浏览实例中的世界、存档、归档或资源目录结构时使用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            AdditionsDataRead,
            "1.0.0",
            "读取已授权 Data Addition 的数据",
            "读取清单 targets 声明且已安装启用的 Data Addition 只读数据文件；由宿主按安装清单逐文件校验路径、大小与哈希，不能读取 Feature 扩展私有数据或任意文件。",
            "清单 targets 声明的 Data Addition ID",
            AdditionCapabilityOperations.Read,
            "additions.data.read",
            "1.0.0",
            "扩展需要消费独立版本化的数据扩展内容（例如诊断知识库）时读取其数据文件。",
            Revocable: true,
            RequiresTargets: true,
            TargetKind: AdditionCapabilityTargetKind.AdditionId),
        new AdditionCapabilityDefinition(
            TempWorkspaceRead,
            "1.0.0",
            "读取扩展隔离临时工作区",
            "读取或列举该扩展专属隔离临时工作区（additions/workspaces/<addition-id>/）中的文件与目录；不能访问其他扩展、扩展自有数据目录、实例或任意文件。",
            "additions/workspaces/<addition-id>/",
            AdditionCapabilityOperations.Read,
            "workspace.files.read",
            "1.0.0",
            "扩展处理用户请求时读取自己暂存的解析中间产物、缩略图或缓存。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            TempWorkspaceWrite,
            "1.0.0",
            "写入扩展隔离临时工作区",
            "在该扩展专属隔离临时工作区中创建、追加或删除文件；路径越界、单文件与工作区总量超限以及非自有目录会被宿主拒绝。",
            "additions/workspaces/<addition-id>/",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create | AdditionCapabilityOperations.Delete,
            "workspace.files.write",
            "1.0.0",
            "扩展暂存大文件解析结果、解压中间产物或临时工作文件并在完成后清理。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            DocumentEdit,
            "1.0.0",
            "编辑扩展文档会话",
            "在扩展自有数据目录或隔离临时工作区中打开可编辑文档会话，跟踪修订与脏状态，执行保存事务、磁盘冲突检测、恢复与回滚；不接受任意绝对路径，读写内容仍需对应的数据读取/写入能力，且不得用于实例文件。",
            "additions/data/<addition-id>/ + additions/workspaces/<addition-id>/",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create,
            "documents.session",
            "1.0.0",
            "扩展编辑用户数据文件（例如衣柜元数据或项目文档）并要求修订冲突保护与恢复草稿时使用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            ProfilerSession,
            "1.0.0",
            "控制实时性能分析会话",
            "启动、停止由宿主管理的 JVM 实时性能分析会话并读取会话状态与归一化证据；仅允许清单声明的 backend ID，不接受任意 JVM 参数或任意进程操作。",
            "清单 targets 声明的 Profiler backend ID",
            AdditionCapabilityOperations.Execute | AdditionCapabilityOperations.Read,
            "instance.profiler.session",
            "1.0.0",
            "用户主动发起或停止一次实时性能分析会话并查看分析结果时使用。",
            Revocable: true,
            RequiresTargets: true,
            TargetKind: AdditionCapabilityTargetKind.ProfilerBackend),
        new AdditionCapabilityDefinition(
            InstanceLogSessionRead,
            "1.0.0",
            "读取 ECL 游戏日志会话",
            "读取 ECL 管理的游戏日志会话中由该会话进程产生的会话专属 game.log、该会话捕获的 stdout/stderr，或经用户显式选择的会话证据与共享 latest.log（标注归属置信度）；只读、按 instanceId 与 sessionId 绑定且受类型/大小限制，不返回文件路径，不读取任意文件。",
            "ecl-managed-instances/log-sessions",
            AdditionCapabilityOperations.Read,
            "instance.log-session.read",
            "1.0.0",
            "用户选择 ECL 会话日志或会话证据执行诊断时，读取该会话的日志内容。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            GitHubAuthorizedRead,
            "1.0.0",
            "读取需 GitHub 授权的仓库数据",
            "由宿主使用受保护存储中的 GitHub App 用户访问令牌读取固定仓库的 Discussions 与当前授权账户摘要；令牌不返回给扩展。",
            "github-repository/hellokug2699/Ender-Craft-Launcher",
            AdditionCapabilityOperations.Read,
            "github.project.read",
            "1.0.0",
            "扩展读取需要 GitHub 用户授权的固定仓库资源时使用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            GitHubAuthorizedWrite,
            "1.0.0",
            "以 GitHub 用户身份写入固定仓库",
            "由宿主使用受保护存储中的 GitHub App 用户访问令牌在固定仓库创建 Issue、发表评论，并编辑或关闭当前用户有权操作的 Issue；令牌不返回给扩展。",
            "github-repository/hellokug2699/Ender-Craft-Launcher",
            AdditionCapabilityOperations.Create | AdditionCapabilityOperations.Write,
            "github.project.write",
            "1.0.0",
            "用户在 UI 中明确确认后提交 Issue、评论或管理自己的 Issue 时使用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            CredentialProxyRequest,
            "1.0.0",
            "使用宿主凭据代理操作",
            "由 Core 使用受保护凭据执行白名单操作并只返回脱敏结果；扩展永远不能读取登录令牌、Refresh Token、API Key 或私钥。",
            "core-credential-proxy",
            AdditionCapabilityOperations.Execute,
            "auth.proxy",
            "1.0.0",
            "扩展需要代表用户执行外部服务操作时，请求 Core 凭据代理完成。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            AccountAppearanceRead,
            "1.0.0",
            "读取账户只读外观",
            "由 Core 复用现有账户认证上下文读取当前账户（或指定账户）的外观状态、来源、模型与皮肤 PNG；不返回登录令牌、Refresh Token 或任何凭据，不提供上传、写入或第三方账户外观管理入口。",
            "current-account-appearance",
            AdditionCapabilityOperations.Read,
            "account.appearance.read",
            "1.0.0",
            "扩展在 3D 外观查看或本地衣柜展示账户当前皮肤时读取只读外观。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            FileImport,
            "1.0.0",
            "请求用户选择本地文件并受控导入",
            "由宿主显示受控文件选择对话框，按用户明确选择读取有界字节并暂存到该扩展隔离临时工作区；只向扩展返回工作区相对路径、大小与哈希，不暴露绝对路径或目录浏览权限。",
            "additions/workspaces/<addition-id>/imports",
            AdditionCapabilityOperations.Execute,
            "files.import",
            "1.0.0",
            "用户主动导入本地 PNG 皮肤、投影文件或其他扩展支持的资源时调用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            ArchiveRead,
            "1.0.0",
            "安全读取受控 ZIP 归档条目",
            "列举或分块读取受管理实例内或扩展隔离临时工作区中 ZIP 归档的条目；宿主校验 zip-slip、条目数量、解压尺寸与压缩比，不返回绝对路径。",
            "ecl-managed-instances/game-directory/files + additions/workspaces/<addition-id>/",
            AdditionCapabilityOperations.Read,
            "archive.read",
            "1.0.0",
            "扩展分析资源包、投影归档或实例内 ZIP 内容时读取经过安全校验的条目。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            InstanceTransactionWrite,
            "1.0.0",
            "经实例事务提交受控大文件",
            "将先在隔离临时工作区分块暂存的大文件经实例引擎事务提交到受管理实例内；事务提供并发前置检查、快照与恢复，不直接改写实例文件，来源哈希与文件大小均受限。",
            "ecl-managed-instances/game-directory/files",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create | AdditionCapabilityOperations.Delete,
            "instance.files.commit",
            "1.0.0",
            "用户确认后对 Region 或大型世界文件执行受控替换时使用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            EventsPublish,
            "1.0.0",
            "发布自身命名空间事件",
            "经 ECL Event Bus 发布 addition.<addition-id>.* 命名空间的受控事件；负载必须为 ≤32 KiB 的 JSON，不承载大文件或二进制，不冒充 ECL 系统事件。",
            "addition.<addition-id>.*",
            AdditionCapabilityOperations.Execute,
            "events.publish",
            "1.0.0",
            "扩展向订阅方通知自身工作区状态变化或可复用结果标识时使用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            EventsSubscribe,
            "1.0.0",
            "订阅获准的事件主题",
            "经 ECL Event Bus 订阅清单 targets 显式登记的主题前缀；每订阅者有界队列与 DropOldest 背压，不能绕过授权监听其他扩展或系统内部事件。",
            "清单 targets 声明的事件主题前缀",
            AdditionCapabilityOperations.Read,
            "events.subscribe",
            "1.0.0",
            "扩展需要响应已获准的 ECL 工作区事件或自身命名空间事件时使用。",
            Revocable: true,
            RequiresTargets: true,
            TargetKind: AdditionCapabilityTargetKind.EventTopic),
        new AdditionCapabilityDefinition(
            FileExport,
            "1.0.0",
            "将工作区产物导出为新文件或经确认替换源文件",
            "由宿主弹出保存对话框将扩展隔离工作区中的处理成品导出为新文件；仅在用户明确确认破坏性替换并通过源文件指纹冲突校验后才执行安全替换，绝不静默覆盖源文件。",
            "additions/workspaces/<addition-id>/ -> 用户指定导出目标",
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create,
            "files.export",
            "1.0.0",
            "用户主动导出媒体处理结果、材料清单或工作空间备份时调用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            AudioPlayback,
            "1.0.0",
            "控制 Core 托管音频播放服务",
            "通过 ECL Core 音频服务播放、暂停、停止和调节本地音频音量；播放权威状态与快速暂停由 Core 持有，不依赖扩展界面持续前台可见。",
            "core-audio-playback",
            AdditionCapabilityOperations.Execute | AdditionCapabilityOperations.Read,
            "audio.playback",
            "1.0.0",
            "用户在音乐播放器或媒体编辑器中播放/试听本地音频时调用。",
            Revocable: true),
        new AdditionCapabilityDefinition(
            MinecraftAudioBridge,
            "1.0.0",
            "通过 Java Agent 控制 Minecraft 游戏内音乐音量",
            "仅在用户显式授权并选择目标实例后，于启动参数中注入经完整性校验的 Audio Bridge Java Agent，仅调节游戏内 MUSIC 音量分类；Agent 运行在目标游戏 JVM 中且与游戏同权限，不属于 OS 沙箱。",
            "selected-minecraft-instance-jvm/music-volume",
            AdditionCapabilityOperations.Execute,
            "minecraft.audio-bridge",
            "1.0.0",
            "用户启用游戏内 BGM 自动静音集成并启动已选定的 Minecraft 实例时调用。",
            Revocable: true,
            RequiresProcessModificationWarning: true),
    ];

    public static IReadOnlyList<AdditionCapabilityDefinition> Supported => Definitions;

    public static bool TryGet(string? id, string? version, out AdditionCapabilityDefinition definition)
    {
        foreach (var candidate in Definitions)
        {
            if (string.Equals(candidate.Id, id, StringComparison.Ordinal) &&
                string.Equals(candidate.Version, version, StringComparison.Ordinal))
            {
                definition = candidate;
                return true;
            }
        }

        definition = null!;
        return false;
    }

    public static bool IsKnownId(string? id) =>
        Definitions.Any(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));

    /// <summary>校验声明引用宿主已知且版本匹配的能力；未知能力、缺失目标清单或越权目标不会被静默授予。</summary>
    public static Result<IReadOnlyList<AdditionCapabilityDefinition>> ResolveDeclarations(
        IReadOnlyList<AdditionCapabilityDeclaration> declarations)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        if (declarations.Count == 0)
        {
            return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Ok([]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<AdditionCapabilityDefinition>(declarations.Count);
        foreach (var declaration in declarations)
        {
            if (string.IsNullOrWhiteSpace(declaration.Id) || !seen.Add(declaration.Id))
            {
                return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Fail(
                    "additions.capability_declaration_invalid",
                    $"能力声明重复或缺少 ID：{declaration.Id}");
            }

            var validated = ResolveDeclaration(declaration);
            if (!validated.IsSuccess)
            {
                return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Fail(validated.Error!);
            }

            resolved.Add(validated.Value!);
        }

        return Result<IReadOnlyList<AdditionCapabilityDefinition>>.Ok(resolved);
    }

    /// <summary>校验单项能力声明：宿主目录匹配、版本受支持，以及目标范围规则。</summary>
    public static Result<AdditionCapabilityDefinition> ResolveDeclaration(
        AdditionCapabilityDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (!IsKnownId(declaration.Id))
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_unknown",
                $"宿主不支持能力 {declaration.Id}，拒绝静默授予。");
        }

        if (!TryGet(declaration.Id, declaration.Version, out var definition))
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_version_unsupported",
                $"宿主不支持能力 {declaration.Id} 的版本 {declaration.Version}。");
        }

        var targets = declaration.Targets ?? [];
        if (definition.RequiresTargets)
        {
            if (targets.Count == 0 || targets.Count > MaxTargets)
            {
                return Result<AdditionCapabilityDefinition>.Fail(
                    "additions.capability_scope_missing",
                    $"能力 {declaration.Id} 必须声明 1–{MaxTargets} 个目标来源。");
            }

            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                if (definition.TargetKind == AdditionCapabilityTargetKind.AdditionId)
                {
                    if (!AdditionId.TryParse(target?.Trim(), out var targetId))
                    {
                        return Result<AdditionCapabilityDefinition>.Fail(
                            "additions.capability_target_invalid",
                            $"能力 {declaration.Id} 的目标必须是有效的扩展 ID：{target}");
                    }

                    if (!seenTargets.Add(targetId.Value))
                    {
                        return Result<AdditionCapabilityDefinition>.Fail(
                            "additions.capability_target_duplicate",
                            $"能力 {declaration.Id} 声明了重复目标：{targetId.Value}");
                    }

                    continue;
                }

                if (definition.TargetKind == AdditionCapabilityTargetKind.ProfilerBackend)
                {
                    if (!TryNormalizeProfilerBackendId(target, out var backendId))
                    {
                        return Result<AdditionCapabilityDefinition>.Fail(
                            "additions.capability_target_invalid",
                            $"能力 {declaration.Id} 的目标必须是有效的 Profiler backend ID：{target}");
                    }

                    if (!seenTargets.Add(backendId))
                    {
                        return Result<AdditionCapabilityDefinition>.Fail(
                            "additions.capability_target_duplicate",
                            $"能力 {declaration.Id} 声明了重复目标：{backendId}");
                    }

                    continue;
                }

                if (definition.TargetKind == AdditionCapabilityTargetKind.EventTopic)
                {
                    var topicPrefix = target?.Trim().ToLowerInvariant() ?? string.Empty;
                    if (!AdditionEventBus.IsValidTopic(topicPrefix) || topicPrefix.Contains('*'))
                    {
                        return Result<AdditionCapabilityDefinition>.Fail(
                            "additions.capability_target_invalid",
                            $"能力 {declaration.Id} 的目标必须是有效的事件主题前缀：{target}");
                    }

                    if (!seenTargets.Add(topicPrefix))
                    {
                        return Result<AdditionCapabilityDefinition>.Fail(
                            "additions.capability_target_duplicate",
                            $"能力 {declaration.Id} 声明了重复主题：{topicPrefix}");
                    }

                    continue;
                }

                if (!TryNormalizeHttpsOrigin(target, out var origin))
                {
                    return Result<AdditionCapabilityDefinition>.Fail(
                        "additions.capability_target_invalid",
                        $"能力 {declaration.Id} 的来源必须是 HTTPS 来源（scheme://host[:port]）：{target}");
                }

                if (!seenTargets.Add(origin))
                {
                    return Result<AdditionCapabilityDefinition>.Fail(
                        "additions.capability_target_duplicate",
                        $"能力 {declaration.Id} 声明了重复来源：{origin}");
                }
            }
        }
        else if (targets.Count > 0)
        {
            return Result<AdditionCapabilityDefinition>.Fail(
                "additions.capability_target_unexpected",
                $"能力 {declaration.Id} 不接受额外目标来源声明。");
        }

        return Result<AdditionCapabilityDefinition>.Ok(definition);
    }

    /// <summary>能力授权范围标识：含目标白名单的能力把规范化来源集合绑定进授权记录。</summary>
    public static string EffectiveScope(
        AdditionCapabilityDefinition definition,
        AdditionCapabilityDeclaration declaration)
    {
        if (!definition.RequiresTargets)
        {
            return definition.Scope;
        }

        return string.Join(
            ',',
            (declaration.Targets ?? [])
                .Select(target => NormalizeTarget(definition.TargetKind, target))
                .OrderBy(target => target, StringComparer.OrdinalIgnoreCase));
    }

    public static bool IsOriginAllowed(AdditionCapabilityDeclaration declaration, Uri uri)
    {
        if (!uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var origin = NormalizeHttpsOrigin(uri);
        return (declaration.Targets ?? []).Any(target =>
            TryNormalizeHttpsOrigin(target, out var candidate) &&
            string.Equals(candidate, origin, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>检查能力声明的 targets 是否明确包含指定 Data Addition ID。</summary>
    public static bool IsAdditionTargetAllowed(AdditionCapabilityDeclaration declaration, AdditionId target)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        return (declaration.Targets ?? []).Any(item =>
            AdditionId.TryParse(item?.Trim(), out var candidate) && candidate == target);
    }

    /// <summary>检查能力声明的 targets 是否明确包含指定 Profiler backend ID。</summary>
    public static bool IsProfilerBackendAllowed(AdditionCapabilityDeclaration declaration, string? backendId)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (!TryNormalizeProfilerBackendId(backendId, out var normalized))
        {
            return false;
        }

        return (declaration.Targets ?? []).Any(item =>
            TryNormalizeProfilerBackendId(item, out var candidate) &&
            string.Equals(candidate, normalized, StringComparison.Ordinal));
    }

    /// <summary>
    /// 检查订阅事件主题是否落在声明 targets 内，且只允许自身命名空间或显式批准的 ECL 系统命名空间（ADR 0055 §10）。
    /// </summary>
    public static bool IsEventTopicAllowed(AdditionCapabilityDeclaration declaration, AdditionId caller, string? topicPrefix)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var normalized = topicPrefix?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!AdditionEventBus.IsValidTopic(normalized))
        {
            return false;
        }

        var ownNamespace = $"addition.{caller.Value}";
        var isAllowedNamespace =
            string.Equals(normalized, ownNamespace, StringComparison.Ordinal) ||
            normalized.StartsWith(ownNamespace + ".", StringComparison.Ordinal) ||
            normalized is "ecl.workspace" or "ecl.minecraft" or "ecl.resource" or "ecl.diagnostics" ||
            normalized.StartsWith("ecl.workspace.", StringComparison.Ordinal) ||
            normalized.StartsWith("ecl.minecraft.", StringComparison.Ordinal) ||
            normalized.StartsWith("ecl.resource.", StringComparison.Ordinal) ||
            normalized.StartsWith("ecl.diagnostics.", StringComparison.Ordinal);
        if (!isAllowedNamespace)
        {
            return false;
        }

        return (declaration.Targets ?? []).Any(item =>
            string.Equals(item?.Trim().ToLowerInvariant(), normalized, StringComparison.Ordinal) ||
            normalized.StartsWith((item?.Trim().ToLowerInvariant() ?? string.Empty) + ".", StringComparison.Ordinal));
    }

    private static bool TryNormalizeProfilerBackendId(string? value, out string backendId)
    {
        backendId = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (backendId.Length is < 1 or > 64)
        {
            return false;
        }

        var previousSeparator = true;
        foreach (var character in backendId)
        {
            var isAlphanumeric = character is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (isAlphanumeric)
            {
                previousSeparator = false;
                continue;
            }

            if (character is '.' or '-' && !previousSeparator)
            {
                previousSeparator = true;
                continue;
            }

            return false;
        }

        return !previousSeparator;
    }

    private static string NormalizeTarget(AdditionCapabilityTargetKind kind, string target) => kind switch
    {
        AdditionCapabilityTargetKind.AdditionId => target?.Trim() ?? string.Empty,
        AdditionCapabilityTargetKind.ProfilerBackend =>
            TryNormalizeProfilerBackendId(target, out var backendId) ? backendId : target,
        AdditionCapabilityTargetKind.EventTopic => target?.Trim().ToLowerInvariant() ?? string.Empty,
        _ => TryNormalizeHttpsOrigin(target, out var origin) ? origin : target,
    };

    public static string NormalizeHttpsOrigin(Uri uri)
    {
        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port);
        return builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    public static bool TryNormalizeHttpsOrigin(string? value, out string origin)
    {
        origin = string.Empty;
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath) && uri.AbsolutePath != string.Empty ||
            uri.HostNameType == UriHostNameType.Unknown ||
            value.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }

        origin = NormalizeHttpsOrigin(uri);
        return true;
    }

    /// <summary>
    /// 权限清单摘要：只覆盖能力 ID、版本与必需性，顺序无关。发布者、版本和摘要共同决定
    /// 旧授权是否仍覆盖新清单（ADR 0053 §5）。
    /// </summary>
    public static string ComputePermissionsDigest(IEnumerable<AdditionCapabilityDeclaration> declarations)
    {
        var lines = declarations
            .OrderBy(item => item.Id, StringComparer.Ordinal)
            .ThenBy(item => item.Version, StringComparer.Ordinal)
            .Select(item =>
            {
                var targetKind = TryGet(item.Id, item.Version, out var definition)
                    ? definition.TargetKind
                    : AdditionCapabilityTargetKind.HttpsOrigin;
                var targets = string.Join(
                    ",",
                    (item.Targets ?? [])
                        .Select(target => NormalizeTarget(targetKind, target))
                        .OrderBy(target => target, StringComparer.OrdinalIgnoreCase));
                return $"{item.Id}@{item.Version}:{(item.Required ? "required" : "optional")}:{targets}";
            });
        var canonical = string.Join('\n', lines);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

/// <summary>一条已授予的能力记录，绑定扩展、发布者、版本、权限清单摘要、范围与授权时间。</summary>
public sealed record AdditionCapabilityGrant(
    AdditionId Id,
    string PublisherKeyId,
    ReleaseVersion Version,
    string PermissionsDigest,
    string CapabilityId,
    string CapabilityVersion,
    string Scope,
    DateTimeOffset GrantedAtUtc);

/// <summary>一次完整授权确认记录，即使扩展没有声明任何能力也保存，避免无谓地重复打扰用户。</summary>
public sealed record AdditionConsentRecord(
    AdditionId Id,
    string PublisherKeyId,
    ReleaseVersion Version,
    string PermissionsDigest,
    DateTimeOffset GrantedAtUtc);

public sealed class AdditionGrantDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<AdditionGrantRecord> Consents { get; set; } = [];

    public List<AdditionCapabilityGrant> Grants { get; set; } = [];
}

/// <summary>持久化用的授权记录（主键与能力授权分开存储，便于审计与撤销）。</summary>
public sealed record AdditionGrantRecord(
    AdditionId Id,
    string PublisherKeyId,
    ReleaseVersion Version,
    string PermissionsDigest,
    DateTimeOffset GrantedAtUtc);

public sealed record AdditionGrantLoad(AdditionGrantDocument Document, bool IsCorrupt, string? Error);

/// <summary>授权记录存储：临时文件 + 原子替换；损坏时拒绝猜测并 fail-closed。</summary>
public sealed class AdditionGrantStore(string path)
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters =
        {
            new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase),
            new ReleaseVersionJsonConverter(),
            new AdditionIdJsonConverter(),
        },
    };

    public AdditionGrantLoad Load()
    {
        if (!File.Exists(Path))
        {
            return new AdditionGrantLoad(new AdditionGrantDocument(), IsCorrupt: false, null);
        }

        try
        {
            var document = System.Text.Json.JsonSerializer.Deserialize<AdditionGrantDocument>(
                File.ReadAllText(Path),
                JsonOptions);
            if (document is null || document.SchemaVersion > AdditionGrantDocument.CurrentSchemaVersion)
            {
                return new AdditionGrantLoad(
                    new AdditionGrantDocument(),
                    IsCorrupt: true,
                    "授权记录文件版本不受支持。");
            }

            document.Consents ??= [];
            document.Grants ??= [];
            return new AdditionGrantLoad(document, IsCorrupt: false, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            return new AdditionGrantLoad(
                new AdditionGrantDocument(),
                IsCorrupt: true,
                $"授权记录文件损坏：{exception.Message}");
        }
    }

    public Result Save(AdditionGrantDocument document)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(
                temporary,
                System.Text.Json.JsonSerializer.Serialize(document, JsonOptions),
                new UTF8Encoding(false));
            File.Move(temporary, Path, overwrite: true);
            return Result.Ok();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("additions.grants_write_failed", "写入授权记录失败。", exception.Message);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}

/// <summary>授权确认弹窗中展示的一项能力：宿主定义、扩展声明与已有授权状态。</summary>
public sealed record AdditionCapabilityPrompt(
    AdditionCapabilityDefinition Definition,
    AdditionCapabilityDeclaration Declaration,
    bool AlreadyGranted);

public sealed record AdditionConsentPromptEntry(
    AdditionEntry Entry,
    string PublisherKeyId,
    bool SignatureVerified,
    bool IsUpdate,
    bool RequiresAuthorization,
    IReadOnlyList<AdditionCapabilityPrompt> Capabilities);

public sealed record AdditionConsentPrompt(IReadOnlyList<AdditionConsentPromptEntry> Entries)
{
    public bool RequiresConsent => Entries.Any(entry => entry.RequiresAuthorization);

    public int DeclaredCapabilityCount => Entries.Sum(entry => entry.Capabilities.Count);

    public int RequiredCapabilityCount => Entries.Sum(entry => entry.Capabilities.Count(item => item.Declaration.Required));
}

public sealed record AdditionCapabilityApproval(
    AdditionId Id,
    string CapabilityId,
    string CapabilityVersion,
    bool Required);

/// <summary>用户对一次安装/更新计划的明确授权选择：包含完整计划内的扩展与获准能力。</summary>
public sealed record AdditionConsentDecision(
    IReadOnlyList<AdditionId> ApprovedAdditions,
    IReadOnlyList<AdditionCapabilityApproval> ApprovedCapabilities,
    DateTimeOffset DecidedAtUtc);

public sealed record AdditionCapabilityState(
    AdditionCapabilityDefinition Definition,
    AdditionCapabilityDeclaration Declaration,
    bool Granted,
    DateTimeOffset? GrantedAtUtc);

/// <summary>授权记录中引用到的权威宿主目录，供运行期检查与权限查看复用。</summary>
public static class AdditionConsentValidation
{
    public static Result ValidateDecision(AdditionConsentPrompt prompt, AdditionConsentDecision decision)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.ApprovedAdditions.Count != prompt.Entries.Count ||
            prompt.Entries.Any(entry => !decision.ApprovedAdditions.Contains(entry.Entry.Id)))
        {
            return Result.Fail(
                "additions.consent_incomplete",
                "授权确认未覆盖计划中的所有扩展，取消安装。");
        }

        var approved = decision.ApprovedCapabilities
            .GroupBy(item => (item.Id, item.CapabilityId))
            .ToDictionary(group => group.Key, group => group.ToArray());
        if (approved.Values.Any(group => group.Length != 1))
        {
            return Result.Fail("additions.consent_duplicate_capability", "授权选择包含重复能力。");
        }

        foreach (var entry in prompt.Entries)
        {
            var declared = entry.Capabilities
                .ToDictionary(item => item.Definition.Id, item => item, StringComparer.Ordinal);
            foreach (var approval in decision.ApprovedCapabilities.Where(item => item.Id == entry.Entry.Id))
            {
                if (!declared.TryGetValue(approval.CapabilityId, out var item) ||
                    !string.Equals(item.Definition.Version, approval.CapabilityVersion, StringComparison.Ordinal) ||
                    item.Declaration.Required != approval.Required)
                {
                    return Result.Fail(
                        "additions.consent_unknown_capability",
                        $"授权选择包含扩展 {entry.Entry.Id.Value} 未声明或不匹配的能力：{approval.CapabilityId}");
                }
            }

            foreach (var item in entry.Capabilities)
            {
                var accepted = decision.ApprovedCapabilities.Any(approval =>
                    approval.Id == entry.Entry.Id &&
                    string.Equals(approval.CapabilityId, item.Definition.Id, StringComparison.Ordinal));
                if (item.Declaration.Required && !accepted)
                {
                    return Result.Fail(
                        "additions.capability_required_denied",
                        $"必需能力未获授权：{item.Definition.Name}；安装已取消。");
                }
            }
        }

        return Result.Ok();
    }
}
