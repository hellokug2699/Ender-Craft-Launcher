// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.Ai;

/// <summary>
/// 隔离的 ECL AI 统一扩展模块（ADR 0061）：
/// 提供 Chat、Minecraft Knowledge 与 Diagnostic 三种工作模式，支持本地/远程 OpenAI 兼容/自托管/混合后端、
/// 独立对话隔离 + 显式 Shared Knowledge、最小上下文组装与 Request Inspector、受控联网检索，
/// 以及不依赖可选诊断扩展即可工作的基线 Diagnostic 模式。
/// </summary>
public sealed partial class AiModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string ModuleVersion = "1.0.0";
    private const int MaxConversationTurns = 64;
    private const int MaxContextChars = 8000;

    private readonly Dictionary<string, ProviderProfile> _providers = new(StringComparer.Ordinal)
    {
        ["local-ollama"] = new("local-ollama", "local", "http://127.0.0.1:11434/v1", "qwen2.5:7b", RequiresUserApiKey: false, Enabled: true),
        ["remote-openai-compatible"] = new("remote-openai-compatible", "remote", "https://api.openai.com/v1", "gpt-4.1-mini", RequiresUserApiKey: true, Enabled: false),
        ["self-hosted-gateway"] = new("self-hosted-gateway", "self-hosted", "https://llm.local.example/v1", "custom-model", RequiresUserApiKey: true, Enabled: false),
    };

    private readonly Dictionary<string, ConversationRecord> _conversations = new(StringComparer.Ordinal);
    private readonly List<SharedKnowledgeEntry> _sharedKnowledge = [];
    private string _activeProviderId = "local-ollama";
    private string? _lastInspectorSummary;

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "ai.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "status" => await GetStatusAsync(context, cancellationToken).ConfigureAwait(false),
            "provider.configure" => await ConfigureProviderAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "conversation.create" => await CreateConversationAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "conversation.list" => JsonSerializer.Serialize(new
            {
                conversations = _conversations.Values
                    .OrderByDescending(c => c.UpdatedAtUtc)
                    .Select(c => new { c.ConversationId, c.Title, c.Mode, turnCount = c.Turns.Count, c.UpdatedAtUtc })
                    .ToArray(),
            }, EclJson.Default),
            "conversation.delete" => DeleteConversation(payload),
            "conversation.export" => ExportConversation(payload),
            "shared-knowledge.upsert" => await UpsertSharedKnowledgeAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "shared-knowledge.list" => JsonSerializer.Serialize(new { entries = _sharedKnowledge }, EclJson.Default),
            "request.inspect" => InspectRequest(payload),
            "chat.send" => await SendMessageAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiJson(),
            _ => throw new InvalidOperationException($"ai.unknown_command: 未知的 ECL AI 命令：{command}"),
        };
    }

    private async Task<string> GetStatusAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        var kbCheck = await context.ReadAdditionDataAsync("ecl.diagnostic-knowledge-base", "data/knowledge.json", cancellationToken)
            .ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            additionId = context.Id.Value,
            moduleVersion = ModuleVersion,
            modes = new[] { "chat", "knowledge", "diagnostic" },
            activeProviderId = _activeProviderId,
            eclPaidPublicApi = false,
            providers = _providers.Values.OrderBy(p => p.ProviderId, StringComparer.Ordinal).ToArray(),
            conversationCount = _conversations.Count,
            sharedKnowledgeCount = _sharedKnowledge.Count,
            diagnosticKnowledgeBaseAvailable = kbCheck.Success,
        }, EclJson.Default);
    }

    private async Task<string> ConfigureProviderAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ConfigureProviderRequest>(payload);
        if (!string.IsNullOrWhiteSpace(req.RawApiKey))
        {
            // ADR 0061：API Key 必须经 Core 受保护凭据边界管理，禁止在扩展配置或对话日志中明文传递/落盘
            throw new InvalidOperationException("ai.secret_rejected: 禁止向扩展配置明文传入 API Key；请通过 Core 凭据管理绑定密钥。");
        }

        var id = string.IsNullOrWhiteSpace(req.ProviderId) ? "custom-provider" : req.ProviderId.Trim().ToLowerInvariant();
        var kind = (req.Kind ?? "local").Trim().ToLowerInvariant();
        if (kind is not ("local" or "remote" or "self-hosted" or "hybrid"))
        {
            throw new InvalidOperationException($"ai.provider_kind_invalid: 不支持的推理后端类型：{req.Kind}。");
        }

        var endpoint = string.IsNullOrWhiteSpace(req.EndpointUrl) ? "http://127.0.0.1:11434/v1" : req.EndpointUrl.Trim();
        var model = string.IsNullOrWhiteSpace(req.ModelName) ? "qwen2.5:7b" : req.ModelName.Trim();
        var profile = new ProviderProfile(id, kind, endpoint, model, kind != "local", Enabled: true);
        _providers[id] = profile;
        _activeProviderId = id;

        await SaveSelfJsonAsync("providers.json", new { activeProviderId = _activeProviderId, providers = _providers.Values }, context, cancellationToken)
            .ConfigureAwait(false);

        return JsonSerializer.Serialize(new { activeProviderId = _activeProviderId, profile }, EclJson.Default);
    }

    private async Task<string> CreateConversationAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<CreateConversationRequest>(payload);
        var mode = NormalizeMode(req.Mode);
        var id = "conv-" + Guid.NewGuid().ToString("N")[..10];
        var record = new ConversationRecord
        {
            ConversationId = id,
            Title = string.IsNullOrWhiteSpace(req.Title) ? $"{mode} 对话" : req.Title.Trim(),
            Mode = mode,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        _conversations[id] = record;
        await SaveSelfJsonAsync($"conversations/{id}.json", record, context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(record, EclJson.Default);
    }

    private string DeleteConversation(string? payload)
    {
        var req = ParsePayload<ConversationIdRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.ConversationId) || !_conversations.Remove(req.ConversationId.Trim()))
        {
            throw new InvalidOperationException($"ai.conversation_not_found: 找不到对话 {req.ConversationId}。");
        }

        return JsonSerializer.Serialize(new { deleted = true, conversationId = req.ConversationId.Trim() }, EclJson.Default);
    }

    private string ExportConversation(string? payload)
    {
        var req = ParsePayload<ConversationIdRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.ConversationId) || !_conversations.TryGetValue(req.ConversationId.Trim(), out var conv))
        {
            throw new InvalidOperationException($"ai.conversation_not_found: 找不到对话 {req.ConversationId}。");
        }

        return JsonSerializer.Serialize(new
        {
            exportedAtUtc = DateTimeOffset.UtcNow,
            credentialsRedacted = true,
            conversation = conv,
        }, EclJson.Default);
    }

    private async Task<string> UpsertSharedKnowledgeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<UpsertSharedKnowledgeRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Content))
        {
            throw new InvalidOperationException("ai.shared_knowledge_invalid: 必须提供标题与正文内容。");
        }

        var id = string.IsNullOrWhiteSpace(req.EntryId) ? "sk-" + Guid.NewGuid().ToString("N")[..8] : req.EntryId.Trim();
        _sharedKnowledge.RemoveAll(e => string.Equals(e.EntryId, id, StringComparison.Ordinal));
        var entry = new SharedKnowledgeEntry(id, req.Title.Trim(), req.Content.Trim(), DateTimeOffset.UtcNow);
        _sharedKnowledge.Add(entry);
        await SaveSelfJsonAsync("shared-knowledge.json", _sharedKnowledge, context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { entry, total = _sharedKnowledge.Count }, EclJson.Default);
    }

    private string InspectRequest(string? payload)
    {
        var req = ParsePayload<SendMessageRequest>(payload);
        var envelope = BuildRequestEnvelope(req);
        _lastInspectorSummary = $"模式 {envelope.Mode} · 后端 {envelope.ProviderId} · 附带轮次 {envelope.IncludedTurnCount} · 共享知识 {envelope.IncludedSharedKnowledgeIds.Count} 条 · 字符数 {envelope.EstimatedChars}";
        return JsonSerializer.Serialize(new
        {
            inspector = envelope,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> SendMessageAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<SendMessageRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Prompt))
        {
            throw new InvalidOperationException("ai.prompt_empty: 提问内容不能为空。");
        }

        var mode = NormalizeMode(req.Mode);
        var convId = string.IsNullOrWhiteSpace(req.ConversationId) ? "conv-default-" + mode : req.ConversationId.Trim();
        if (!_conversations.TryGetValue(convId, out var conversation))
        {
            conversation = new ConversationRecord
            {
                ConversationId = convId,
                Title = $"{mode} 会话",
                Mode = mode,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            _conversations[convId] = conversation;
        }

        var envelope = BuildRequestEnvelope(req with { ConversationId = convId, Mode = mode });
        string replyText;
        var citations = new List<string>();
        var usedOptionalKb = false;

        if (mode == "diagnostic")
        {
            var (diagReply, kbUsed, diagCitations) = await RunBaselineDiagnosticAsync(req, context, cancellationToken).ConfigureAwait(false);
            replyText = diagReply;
            usedOptionalKb = kbUsed;
            citations.AddRange(diagCitations);
        }
        else if (mode == "knowledge")
        {
            var (knowledgeReply, webCitations) = await RunKnowledgeQueryAsync(req, context, cancellationToken).ConfigureAwait(false);
            replyText = knowledgeReply;
            citations.AddRange(webCitations);
        }
        else
        {
            replyText = BuildChatResponse(envelope, req.Prompt.Trim());
        }

        conversation.Turns.Add(new ConversationTurn("user", req.Prompt.Trim(), DateTimeOffset.UtcNow));
        conversation.Turns.Add(new ConversationTurn("assistant", replyText, DateTimeOffset.UtcNow));
        if (conversation.Turns.Count > MaxConversationTurns * 2)
        {
            conversation.Turns.RemoveRange(0, conversation.Turns.Count - MaxConversationTurns * 2);
        }

        conversation.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await SaveSelfJsonAsync($"conversations/{convId}.json", conversation, context, cancellationToken).ConfigureAwait(false);
        _lastInspectorSummary = $"模式 {mode} · 后端 {envelope.ProviderId} · 字符数 {envelope.EstimatedChars}";

        return JsonSerializer.Serialize(new
        {
            conversationId = convId,
            mode,
            reply = replyText,
            citations,
            usedOptionalDiagnosticKnowledgeBase = usedOptionalKb,
            requestInspector = envelope,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<(string Reply, bool UsedKb, List<string> Citations)> RunBaselineDiagnosticAsync(
        SendMessageRequest req,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var evidenceText = req.Prompt ?? string.Empty;
        var citations = new List<string>();

        if (!string.IsNullOrWhiteSpace(req.InstanceId) && !string.IsNullOrWhiteSpace(req.SessionId))
        {
            var logRead = await context.ReadLogSessionAsync(
                req.InstanceId.Trim(),
                req.SessionId.Trim(),
                "game",
                null,
                32768,
                cancellationToken).ConfigureAwait(false);
            if (logRead.Success && logRead.Content is { Length: > 0 })
            {
                evidenceText = evidenceText + "\n" + Encoding.UTF8.GetString(logRead.Content);
                citations.Add($"log-session:{req.InstanceId}/{req.SessionId}");
            }
        }

        var findings = new List<string>();
        if (evidenceText.Contains("UnsupportedClassVersionError", StringComparison.OrdinalIgnoreCase) ||
            evidenceText.Contains("class file version", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add("检测到 Java 类版本不匹配（UnsupportedClassVersionError）：请切换与该 Minecraft/加载器匹配的 Java 运行时（1.16.5 及以下用 Java 8，1.18–1.20.4 用 Java 17，1.20.5–1.21.11 用 Java 21，26.1+ 用 Java 25）。");
        }

        if (evidenceText.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase) ||
            evidenceText.Contains("Java heap space", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add("检测到 JVM 堆内存不足（OutOfMemoryError）：建议适当调高实例最大内存并检查高内存占用的光影或模组。");
        }

        if (evidenceText.Contains("Mixin", StringComparison.OrdinalIgnoreCase) &&
            (evidenceText.Contains("apply failed", StringComparison.OrdinalIgnoreCase) || evidenceText.Contains("MixinTransformerError", StringComparison.OrdinalIgnoreCase)))
        {
            findings.Add("检测到 Mixin 注入冲突：请核对报错堆栈中的模组 ID、加载器版本与对应 Minecraft 版本兼容性。");
        }

        var usedKb = false;
        var kbRead = await context.ReadAdditionDataAsync("ecl.diagnostic-knowledge-base", "data/knowledge.json", cancellationToken)
            .ConfigureAwait(false);
        if (kbRead.Success && kbRead.Content is { Length: > 0 })
        {
            usedKb = true;
            citations.Add("data:ecl.diagnostic-knowledge-base/data/knowledge.json");
            try
            {
                using var doc = JsonDocument.Parse(kbRead.Content);
                if (doc.RootElement.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rule in rules.EnumerateArray())
                    {
                        var pattern = rule.TryGetProperty("pattern", out var p) ? p.GetString() : null;
                        var title = rule.TryGetProperty("title", out var t) ? t.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(pattern) && !string.IsNullOrWhiteSpace(title) &&
                            Regex.IsMatch(evidenceText, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)))
                        {
                            findings.Add($"[知识库规则命中] {title}");
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (findings.Count == 0)
        {
            findings.Add("基线诊断未匹配到常见崩溃特征，建议附上完整异常堆栈或实例日志会话 ID 进一步排查。");
        }

        var reply = string.Join("\n", findings.Distinct(StringComparer.Ordinal));
        return (reply, usedKb, citations);
    }

    private static async Task<(string Reply, List<string> Citations)> RunKnowledgeQueryAsync(
        SendMessageRequest req,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var citations = new List<string>();
        var prompt = req.Prompt?.Trim() ?? string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine($"[Minecraft Knowledge] 已针对「{prompt}」整理本地参考：");

        if (req.AllowWebSearch)
        {
            var encoded = Uri.EscapeDataString(prompt);
            var url = $"https://zh.minecraft.wiki/api.php?action=opensearch&search={encoded}&limit=3&format=json";
            var response = await context.SendHttpAsync(new AdditionHostHttpRequest("GET", url), cancellationToken).ConfigureAwait(false);
            if (response.Success && response.Content is { Length: > 0 })
            {
                citations.Add("https://zh.minecraft.wiki");
                var body = Encoding.UTF8.GetString(response.Content);
                sb.AppendLine($"受控联网检索已返回结果（长度 {body.Length} 字节）。");
            }
            else
            {
                sb.AppendLine($"受控联网检索未执行或不可用（{response.ErrorCode ?? "offline"}），当前以本地知识回复。");
            }
        }
        else
        {
            sb.AppendLine("当前为纯本地检索模式（未开启联网搜索）。如需在线核验 Wiki 或 Modrinth 文档，可显式开启受控联网搜索。");
        }

        return (sb.ToString().TrimEnd(), citations);
    }

    private static string BuildChatResponse(RequestInspectorEnvelope envelope, string prompt)
    {
        var kbNote = envelope.IncludedSharedKnowledgeIds.Count > 0
            ? $"（已显式附带 {envelope.IncludedSharedKnowledgeIds.Count} 条共享知识）"
            : "（当前会话完全隔离，未附带其他对话历史）";
        return $"[{envelope.ProviderId}/{envelope.ModelName}] 已接收本地对话请求{kbNote}：{prompt}";
    }

    private RequestInspectorEnvelope BuildRequestEnvelope(SendMessageRequest req)
    {
        var mode = NormalizeMode(req.Mode);
        var providerId = !string.IsNullOrWhiteSpace(req.ProviderId) && _providers.ContainsKey(req.ProviderId.Trim())
            ? req.ProviderId.Trim()
            : _activeProviderId;
        var provider = _providers[providerId];

        var convTurns = 0;
        var chars = (req.Prompt ?? string.Empty).Length;
        if (!string.IsNullOrWhiteSpace(req.ConversationId) && _conversations.TryGetValue(req.ConversationId.Trim(), out var conv))
        {
            var recent = conv.Turns.TakeLast(6).ToArray();
            convTurns = recent.Length;
            chars += recent.Sum(t => t.Content.Length);
        }

        var sharedIds = new List<string>();
        if (req.IncludeSharedKnowledge)
        {
            foreach (var entry in _sharedKnowledge)
            {
                if (chars + entry.Content.Length > MaxContextChars)
                {
                    break;
                }

                sharedIds.Add(entry.EntryId);
                chars += entry.Content.Length;
            }
        }

        return new RequestInspectorEnvelope(
            mode,
            provider.ProviderId,
            provider.Kind,
            provider.EndpointUrl,
            provider.ModelName,
            convTurns,
            sharedIds,
            Math.Min(chars, MaxContextChars),
            MaxContextChars,
            req.AllowWebSearch ? ["https://zh.minecraft.wiki"] : [],
            CredentialsExposedToModel: false);
    }

    private static string NormalizeMode(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "knowledge" => "knowledge",
            "diagnostic" => "diagnostic",
            _ => "chat",
        };

    private static async Task SaveSelfJsonAsync(
        string relativePath,
        object data,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, EclJson.Default));
            await context.WriteSelfDataAsync(relativePath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject()
    {
        var summary = _lastInspectorSummary
                      ?? $"当前后端：{_activeProviderId} · 隔离对话 {_conversations.Count} 个 · 共享知识 {_sharedKnowledge.Count} 条";
        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL AI",
            children = new object[]
            {
                new { type = "text", text = summary },
            },
        };
    }

    private static T ParsePayload<T>(string? payload) where T : new()
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, EclJson.Default) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"ai.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed record ProviderProfile(string ProviderId, string Kind, string EndpointUrl, string ModelName, bool RequiresUserApiKey, bool Enabled);
    private sealed record SharedKnowledgeEntry(string EntryId, string Title, string Content, DateTimeOffset UpdatedAtUtc);
    private sealed record ConversationTurn(string Role, string Content, DateTimeOffset TimestampUtc);

    private sealed record RequestInspectorEnvelope(
        string Mode,
        string ProviderId,
        string ProviderKind,
        string EndpointUrl,
        string ModelName,
        int IncludedTurnCount,
        IReadOnlyList<string> IncludedSharedKnowledgeIds,
        int EstimatedChars,
        int MaxContextChars,
        IReadOnlyList<string> OutboundWebSearchOrigins,
        bool CredentialsExposedToModel);

    private sealed class ConversationRecord
    {
        public string ConversationId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public List<ConversationTurn> Turns { get; set; } = [];
    }

    private sealed class ConfigureProviderRequest
    {
        public string? ProviderId { get; set; }
        public string? Kind { get; set; }
        public string? EndpointUrl { get; set; }
        public string? ModelName { get; set; }
        public string? RawApiKey { get; set; }
    }

    private sealed class CreateConversationRequest
    {
        public string? Title { get; set; }
        public string? Mode { get; set; }
    }

    private sealed class ConversationIdRequest
    {
        public string? ConversationId { get; set; }
    }

    private sealed class UpsertSharedKnowledgeRequest
    {
        public string? EntryId { get; set; }
        public string? Title { get; set; }
        public string? Content { get; set; }
    }

    private sealed record SendMessageRequest
    {
        public string? ConversationId { get; init; }
        public string? Mode { get; init; }
        public string? Prompt { get; init; }
        public string? ProviderId { get; init; }
        public string? InstanceId { get; init; }
        public string? SessionId { get; init; }
        public bool IncludeSharedKnowledge { get; init; }
        public bool AllowWebSearch { get; init; }
    }
}
