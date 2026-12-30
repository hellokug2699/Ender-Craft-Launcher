// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.Diagnostics;

namespace Ecl.DiagnosticEngine;

/// <summary>
/// Minecraft Diagnostic Engine 的隔离运行时入口（ADR 0033）。分析在独立宿主进程中完成：
/// 日志/崩溃报告只通过受控实例文件读取接口、ECL 会话日志读取接口取得，或由调用方直接传入；
/// “分析”不会主动联网，也不保存原始日志副本。ECL 会话日志/证据仅在已授予
/// <c>ecl.instance.log-session.read</c> 能力时经宿主受控 API 读取；知识库 JSON 可由调用方传入；
/// 未传入时，仅在已授予 <c>ecl.additions.data.read</c> 能力且目标声明包含
/// <c>ecl.diagnostic-knowledge-base</c> 时，经宿主受控 API 读取该 Data Addition 的
/// <c>data/knowledge.json</c>，不自行扫描文件系统。
/// </summary>
public sealed class DiagnosticEngineModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int MaxTextChars = 512 * 1024;
    public const int MaxLogSessionBytes = 448 * 1024;
    public const int MaxFacts = 256;
    public const string KnowledgeBaseAdditionId = "ecl.diagnostic-knowledge-base";
    public const string KnowledgeBaseRelativePath = "data/knowledge.json";

    private static readonly JsonSerializerOptions InputJson = new(EclJson.Default)
    {
        PropertyNameCaseInsensitive = true,
    };

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        switch (command)
        {
            case "status":
                return new AdditionModuleCommandResult(
                    true,
                    JsonSerializer.Serialize(
                        new
                        {
                            id = context.Id.Value,
                            version = context.AdditionVersion,
                            coreApi = context.CoreApiVersion,
                            engineSchemaVersion = DiagnosticReport.CurrentSchemaVersion,
                            knowledgeSchemaVersion = KnowledgeBaseLoader.CurrentSchemaVersion,
                        },
                        EclJson.Default));

            case "inspect-knowledge":
                return InspectKnowledge(payload);

            case "analyze":
                return await AnalyzeAsync(payload, context, cancellationToken).ConfigureAwait(false);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static AdditionModuleCommandResult InspectKnowledge(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.knowledge_missing",
                ErrorMessage: "需要传入知识库 JSON。");
        }

        var loaded = KnowledgeBaseLoader.Load(payload, "payload");
        if (!loaded.IsSuccess)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: loaded.Error!.Code,
                ErrorMessage: loaded.Error.Message);
        }

        var knowledge = loaded.Value!;
        return new AdditionModuleCommandResult(
            true,
            JsonSerializer.Serialize(
                new
                {
                    schemaVersion = knowledge.SchemaVersion,
                    knowledgeVersion = knowledge.KnowledgeVersion,
                    publishedAtUtc = knowledge.PublishedAtUtc,
                    ruleCount = knowledge.Rules.Count,
                    enabledRuleCount = knowledge.EnabledRuleCount,
                    sourceCount = knowledge.Sources.Count,
                    warnings = knowledge.Warnings,
                },
                EclJson.Default));
    }

    private static async Task<AdditionModuleCommandResult> AnalyzeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.payload_missing",
                ErrorMessage: "需要传入分析请求 JSON。");
        }

        AnalyzePayload? request;
        try
        {
            request = JsonSerializer.Deserialize<AnalyzePayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.payload_invalid",
                ErrorMessage: $"分析请求不是有效的 JSON：{exception.Message}");
        }

        if (request is null)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.payload_invalid",
                ErrorMessage: "分析请求为空。");
        }

        var warnings = new List<string>();
        string? text = request.Text;
        string? sourceName = request.SourceName;
        var kind = request.SourceKind;

        if (!string.IsNullOrWhiteSpace(request.LogSessionId))
        {
            if (string.IsNullOrWhiteSpace(request.InstanceId))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_invalid",
                    ErrorMessage: "读取 ECL 会话日志需要同时提供 instanceId 与 logSessionId。");
            }

            if (!string.IsNullOrWhiteSpace(request.RelativePath) || !string.IsNullOrWhiteSpace(request.Text))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_conflict",
                    ErrorMessage: "logSessionId 不能与 relativePath 或 text 同时提供；请选择一种诊断输入来源。");
            }

            var logSourceKind = request.LogSourceKind?.Trim().ToLowerInvariant() ?? string.Empty;
            if (logSourceKind is not ("game_log" or "stdout" or "stderr" or "shared_game_log" or "evidence"))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_invalid",
                    ErrorMessage: "logSourceKind 必须为 game_log、stdout、stderr、shared_game_log 或 evidence。");
            }

            var hasEvidenceId = !string.IsNullOrWhiteSpace(request.LogEvidenceArtifactId);
            if (logSourceKind == "evidence" && !hasEvidenceId)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_invalid",
                    ErrorMessage: "读取会话证据需要同时提供 logEvidenceArtifactId。");
            }

            if (logSourceKind != "evidence" && hasEvidenceId)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_invalid",
                    ErrorMessage: "仅 evidence 来源可以携带 logEvidenceArtifactId。");
            }

            var sessionRead = await context
                .ReadLogSessionAsync(
                    request.InstanceId!,
                    request.LogSessionId!,
                    logSourceKind,
                    hasEvidenceId ? request.LogEvidenceArtifactId : null,
                    MaxLogSessionBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!sessionRead.Success)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: sessionRead.ErrorCode ?? "log_sessions.read_failed",
                    ErrorMessage: sessionRead.ErrorMessage ?? "读取 ECL 会话日志失败。");
            }

            if (sessionRead.Content is null || sessionRead.Content.Length == 0)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_empty",
                    ErrorMessage: "会话日志或会话证据为空。");
            }

            if (sessionRead.Content.Length > AdditionRuntimeProtocol.MaxDataBytes)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_too_large",
                    ErrorMessage: "会话日志输入超出读取上限。");
            }

            text = Encoding.UTF8.GetString(sessionRead.Content);
            var metadata = sessionRead.Metadata;
            if (metadata is not null)
            {
                sourceName ??= metadata.SourceName ?? $"session/{request.LogSessionId}/{logSourceKind}";
                if (string.IsNullOrWhiteSpace(kind))
                {
                    kind = metadata.ArtifactKind is "client_crash_report" or "server_crash_report"
                        ? "crashReport"
                        : "gameLog";
                }

                foreach (var warning in metadata.Warnings)
                {
                    if (!string.IsNullOrWhiteSpace(warning))
                    {
                        warnings.Add(warning);
                    }
                }

                if (metadata.Truncated)
                {
                    warnings.Add(logSourceKind == "evidence"
                        ? $"会话证据超过读取上限：总 {metadata.TotalBytes} 字节，仅分析前 {sessionRead.Content.Length} 字节。"
                        : $"会话日志超过读取上限：总 {metadata.TotalBytes} 字节，仅分析最近 {sessionRead.Content.Length} 字节；更早内容未纳入分析。");
                }
            }
            else
            {
                sourceName ??= $"session/{request.LogSessionId}/{logSourceKind}";
                kind ??= "gameLog";
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.InstanceId) || !string.IsNullOrWhiteSpace(request.RelativePath))
        {
            if (string.IsNullOrWhiteSpace(request.InstanceId) || string.IsNullOrWhiteSpace(request.RelativePath))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_invalid",
                    ErrorMessage: "读取实例文件需要同时提供 instanceId 与 relativePath。");
            }

            var read = await context
                .ReadInstanceFileAsync(request.InstanceId, request.RelativePath, cancellationToken)
                .ConfigureAwait(false);
            if (!read.Success)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: read.ErrorCode,
                    ErrorMessage: read.ErrorMessage);
            }

            if (read.Content is null || read.Content.Length == 0)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_empty",
                    ErrorMessage: "实例文件为空。");
            }

            if (read.Content.Length > AdditionRuntimeProtocol.MaxDataBytes)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "diagnostic_engine.input_too_large",
                    ErrorMessage: "诊断输入超出读取上限。");
            }

            text = Encoding.UTF8.GetString(read.Content);
            sourceName ??= Path.GetFileName(request.RelativePath.Replace('\\', '/'));
            kind ??= InferSourceKind(request.RelativePath);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.input_missing",
                ErrorMessage: "需要提供 text，或提供 instanceId 与 relativePath 读取实例日志/崩溃报告。");
        }

        if (text.Length > MaxTextChars)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.input_too_large",
                ErrorMessage: "诊断输入超出分析上限。");
        }

        KnowledgeBase? knowledge = null;
        if (!string.IsNullOrWhiteSpace(request.KnowledgeBaseJson))
        {
            var loaded = KnowledgeBaseLoader.Load(request.KnowledgeBaseJson, "payload");
            if (!loaded.IsSuccess)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: loaded.Error!.Code,
                    ErrorMessage: loaded.Error.Message);
            }

            knowledge = loaded.Value;
        }
        else
        {
            var knowledgeRead = await context
                .ReadAdditionDataAsync(KnowledgeBaseAdditionId, KnowledgeBaseRelativePath, cancellationToken)
                .ConfigureAwait(false);
            if (knowledgeRead.Success && knowledgeRead.Content is { Length: > 0 })
            {
                var loaded = KnowledgeBaseLoader.Load(Encoding.UTF8.GetString(knowledgeRead.Content), KnowledgeBaseRelativePath);
                if (loaded.IsSuccess)
                {
                    knowledge = loaded.Value;
                }
                else
                {
                    warnings.Add($"已安装的诊断知识库未通过校验：{loaded.Error?.Message}");
                }
            }
            else if (knowledgeRead.ErrorCode is "additions.capability_denied" or "additions.capability_target_denied")
            {
                warnings.Add("未获读取已安装诊断知识库的授权，仅完成日志解析与环境/事实整理。");
            }
            else
            {
                warnings.Add("未提供诊断知识库，且没有可用的已安装知识库；仅完成日志解析与环境/事实整理。");
            }
        }

        var events = Array.Empty<ParsedLogEvent>();
        var crashReports = Array.Empty<CrashReport>();
        if (string.Equals(kind, "crashReport", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = CrashReportParser.Parse(sourceName ?? "crash-report.txt", text);
            crashReports = [parsed];
            warnings.AddRange(parsed.Warnings);
        }
        else if (string.IsNullOrWhiteSpace(kind) || string.Equals(kind, "gameLog", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = LatestLogParser.Parse(sourceName ?? "latest.log", text);
            events = parsed.Events.ToArray();
            warnings.AddRange(parsed.Warnings);
        }
        else
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.source_kind_invalid",
                ErrorMessage: $"不支持的分析输入类型：{kind}");
        }

        var facts = BuildFacts(request.Facts);
        if (facts is null)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "diagnostic_engine.facts_invalid",
                ErrorMessage: $"事实数量超出上限（{MaxFacts}）或缺少 kind。");
        }

        var analysisRequest = new DiagnosticAnalysisRequest
        {
            Events = events,
            CrashReports = crashReports,
            KnowledgeBase = knowledge,
            Environment = MapEnvironment(request.Environment),
            Warnings = warnings,
            InstanceId = string.IsNullOrWhiteSpace(request.InstanceId) ? null : request.InstanceId,
            SessionId = string.IsNullOrWhiteSpace(request.SessionId) ? null : request.SessionId,
            Facts = facts,
        };

        var report = new Ecl.Diagnostics.DiagnosticEngine().Analyze(analysisRequest, cancellationToken);
        return new AdditionModuleCommandResult(true, JsonSerializer.Serialize(report, EclJson.Default));
    }

    private static string InferSourceKind(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        return normalized.Contains("crash-reports", StringComparison.OrdinalIgnoreCase) ||
               Path.GetFileName(normalized).StartsWith("crash-", StringComparison.OrdinalIgnoreCase)
            ? "crashReport"
            : "gameLog";
    }

    private static IReadOnlyList<DiagnosticFact>? BuildFacts(IReadOnlyList<FactPayload>? input)
    {
        if (input is null || input.Count == 0)
        {
            return [];
        }

        if (input.Count > MaxFacts)
        {
            return null;
        }

        var facts = new List<DiagnosticFact>(input.Count);
        foreach (var fact in input)
        {
            if (fact is null || string.IsNullOrWhiteSpace(fact.Kind))
            {
                return null;
            }

            facts.Add(DiagnosticFact.Create(
                fact.Kind,
                fact.Subject ?? string.Empty,
                string.IsNullOrWhiteSpace(fact.SourceId) ? "caller" : fact.SourceId,
                fact.Related,
                fact.Attributes));
        }

        return facts;
    }

    private static DiagnosticEnvironment? MapEnvironment(EnvironmentPayload? input) =>
        input is null
            ? null
            : new DiagnosticEnvironment
            {
                MinecraftVersion = input.MinecraftVersion,
                Loader = input.Loader,
                LoaderVersion = input.LoaderVersion,
                JavaVersion = input.JavaVersion,
                JavaMajorVersion = input.JavaMajorVersion,
                ModCount = input.ModCount,
                OperatingSystem = input.OperatingSystem,
                ModIds = input.ModIds ?? [],
            };

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed class AnalyzePayload
    {
        public string? InstanceId { get; init; }

        public string? RelativePath { get; init; }

        public string? LogSessionId { get; init; }

        public string? LogSourceKind { get; init; }

        public string? LogEvidenceArtifactId { get; init; }

        public string? SourceKind { get; init; }

        public string? Text { get; init; }

        public string? SourceName { get; init; }

        public string? KnowledgeBaseJson { get; init; }

        public string? SessionId { get; init; }

        public EnvironmentPayload? Environment { get; init; }

        public List<FactPayload>? Facts { get; init; }
    }

    private sealed class EnvironmentPayload
    {
        public string? MinecraftVersion { get; init; }

        public string? Loader { get; init; }

        public string? LoaderVersion { get; init; }

        public string? JavaVersion { get; init; }

        public int? JavaMajorVersion { get; init; }

        public int? ModCount { get; init; }

        public string? OperatingSystem { get; init; }

        public List<string>? ModIds { get; init; }
    }

    private sealed class FactPayload
    {
        public string? Kind { get; init; }

        public string? Subject { get; init; }

        public string? SourceId { get; init; }

        public string? Related { get; init; }

        public Dictionary<string, string>? Attributes { get; init; }
    }
}
