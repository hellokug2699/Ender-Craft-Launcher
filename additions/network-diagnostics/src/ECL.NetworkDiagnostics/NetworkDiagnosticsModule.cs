// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.NetworkDiagnostics;

/// <summary>
/// 本地优先网络诊断 Addition 的隔离运行时入口（ADR 0044）。只对清单声明的 HTTPS 来源发送
/// 轻量 HEAD 请求，经宿主受控网络网关执行并沿用 ECL 代理配置；不附加凭据、不下载测速文件、
/// 不持续轮询、不上传结果。隔离模块没有独立 DNS/TCP/TLS 探测能力，因此明确标注这些阶段由宿主网关执行。
/// </summary>
public sealed class NetworkDiagnosticsModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int MaxHistoryEntries = 20;

    private static readonly NetworkTarget[] DefaultTargets =
    [
        new("mojang", "Mojang 版本元数据", "https://launchermeta.mojang.com", "minecraft"),
        new("modrinth", "Modrinth API", "https://api.modrinth.com", "content"),
        new("curseforge", "CurseForge API", "https://api.curseforge.com", "content"),
        new("wiki", "Minecraft Wiki", "https://zh.minecraft.wiki", "knowledge"),
        new("mcmod", "MC 百科", "https://www.mcmod.cn", "knowledge"),
        new("github", "GitHub API", "https://api.github.com", "project"),
    ];

    public static IReadOnlyList<string> DeclaredOrigins { get; } =
        DefaultTargets.Select(target => target.Origin).ToArray();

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
            case "targets":
                return Targets(context);

            case "probe":
                return await ProbeAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "history":
                return await HistoryAsync(context, cancellationToken).ConfigureAwait(false);

            case "clear-history":
                return await ClearHistoryAsync(context, cancellationToken).ConfigureAwait(false);

            case "status":
                return Status(context);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "network_diagnostics.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static AdditionModuleCommandResult Status(AdditionHostContext context) =>
        new(
            true,
            JsonSerializer.Serialize(
                new
                {
                    id = context.Id.Value,
                    version = context.AdditionVersion,
                    coreApi = context.CoreApiVersion,
                    targetCount = DefaultTargets.Length,
                    pathMode = "host-https-gateway",
                    note = "诊断请求经 ECL 宿主 HTTPS 网关发送并沿用当前代理配置；不执行主动测速，不上传结果。",
                },
                EclJson.Default));

    private static AdditionModuleCommandResult Targets(AdditionHostContext context) =>
        new(
            true,
            JsonSerializer.Serialize(
                new
                {
                    targets = DefaultTargets.Select(target => new
                    {
                        id = target.Id,
                        displayName = target.DisplayName,
                        host = target.Host,
                        origin = target.Origin,
                        category = target.Category,
                    }),
                },
                EclJson.Default));

    private static async Task<AdditionModuleCommandResult> ProbeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = new ProbePayload();
        if (!string.IsNullOrWhiteSpace(payload))
        {
            try
            {
                request = JsonSerializer.Deserialize<ProbePayload>(payload, InputJson) ?? new ProbePayload();
            }
            catch (JsonException exception)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "network_diagnostics.payload_invalid",
                    ErrorMessage: $"探测请求不是有效的 JSON：{exception.Message}");
            }
        }

        var timeoutSeconds = request.TimeoutSeconds is >= 1 and <= 15 ? request.TimeoutSeconds.Value : 8;
        var selected = request.TargetIds is null || request.TargetIds.Count == 0
            ? DefaultTargets
            : DefaultTargets.Where(target => request.TargetIds.Contains(target.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (selected.Length == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "network_diagnostics.unknown_target",
                ErrorMessage: "没有匹配的检测目标。");
        }

        var startedAt = DateTimeOffset.UtcNow;
        var tasks = selected.Select(target => ProbeTargetAsync(target, timeoutSeconds, context, cancellationToken));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var denied = results
            .Select(result => JsonSerializer.SerializeToElement(result, EclJson.Default))
            .FirstOrDefault(element =>
                element.TryGetProperty("errorCode", out var code) &&
                string.Equals(code.GetString(), "additions.capability_denied", StringComparison.Ordinal));
        if (denied.ValueKind != JsonValueKind.Undefined)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "additions.capability_denied",
                ErrorMessage: "网络访问能力未获授权或授权已撤销。");
        }

        var completedAt = DateTimeOffset.UtcNow;
        var run = new
        {
            runId = $"{startedAt:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32],
            startedAt,
            completedAt,
            path = new
            {
                kind = "host-https-gateway",
                label = "ECL 宿主 HTTPS 网关（沿用当前代理配置）",
            },
            results,
            privacyNote = "结果默认只保存在本扩展数据目录，不包含凭据，不上传到 ECL 或第三方分析服务。",
        };

        var saved = await AppendHistoryAsync(run, request.SaveHistory ?? true, context, cancellationToken).ConfigureAwait(false);
        return new AdditionModuleCommandResult(
            true,
            JsonSerializer.Serialize(
                new
                {
                    run.runId,
                    run.startedAt,
                    run.completedAt,
                    run.path,
                    run.results,
                    run.privacyNote,
                    historySaved = saved,
                },
                EclJson.Default));
    }

    private static async Task<object> ProbeTargetAsync(
        NetworkTarget target,
        int timeoutSeconds,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var stages = new List<object>
        {
            new { stage = "dns", status = "notApplicable", detail = "由 ECL 宿主 HTTPS 网关执行，隔离模块未单独探测 DNS。" },
            new { stage = "tcp", status = "notApplicable", detail = "由 ECL 宿主 HTTPS 网关执行，隔离模块未单独探测 TCP。" },
            new { stage = "tls", status = "notApplicable", detail = "由 ECL 宿主 HTTPS 网关执行，隔离模块未单独探测 TLS。" },
        };
        var watch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var response = await context
                .SendHttpAsync(
                    new AdditionHostHttpRequest(
                        "HEAD",
                        target.Origin + "/",
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["Accept"] = "*/*",
                        }),
                    timeout.Token)
                .ConfigureAwait(false);
            watch.Stop();
            if (response.Success)
            {
                stages.Add(new
                {
                    stage = "http",
                    status = "success",
                    milliseconds = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                    detail = $"HTTP {response.StatusCode}",
                });
                var serverRejected = response.StatusCode is 400 or 401 or 403 or 404 or 429;
                return new
                {
                    targetId = target.Id,
                    displayName = target.DisplayName,
                    host = target.Host,
                    origin = target.Origin,
                    category = target.Category,
                    path = "host-https-gateway",
                    pathLabel = "ECL 宿主 HTTPS 网关（沿用当前代理配置）",
                    measuredAt = DateTimeOffset.UtcNow,
                    stages,
                    reachedApplication = true,
                    statusCode = response.StatusCode,
                    latencyMs = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                    summary = serverRejected
                        ? $"已连接服务端并收到 HTTP {response.StatusCode}（网络已连通，服务端返回应用层状态）。"
                        : $"已到达应用层（HTTP {response.StatusCode}）。",
                };
            }

            var timedOut = string.Equals(response.ErrorCode, "additions.network_timeout", StringComparison.OrdinalIgnoreCase) ||
                           timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            stages.Add(new
            {
                stage = "http",
                status = timedOut ? "timeout" : "failed",
                milliseconds = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                detail = response.ErrorMessage ?? response.ErrorCode ?? "请求失败",
            });
            return new
            {
                targetId = target.Id,
                displayName = target.DisplayName,
                host = target.Host,
                origin = target.Origin,
                category = target.Category,
                path = "host-https-gateway",
                pathLabel = "ECL 宿主 HTTPS 网关（沿用当前代理配置）",
                measuredAt = DateTimeOffset.UtcNow,
                stages,
                reachedApplication = false,
                statusCode = response.StatusCode == 0 ? null : (int?)response.StatusCode,
                latencyMs = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                errorCode = response.ErrorCode,
                summary = timedOut ? "请求超时。" : $"请求失败：{response.ErrorMessage ?? response.ErrorCode}",
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            watch.Stop();
            stages.Add(new
            {
                stage = "http",
                status = "timeout",
                milliseconds = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                detail = "请求超时。",
            });
            return new
            {
                targetId = target.Id,
                displayName = target.DisplayName,
                host = target.Host,
                origin = target.Origin,
                category = target.Category,
                path = "host-https-gateway",
                pathLabel = "ECL 宿主 HTTPS 网关（沿用当前代理配置）",
                measuredAt = DateTimeOffset.UtcNow,
                stages,
                reachedApplication = false,
                statusCode = (int?)null,
                latencyMs = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                errorCode = "additions.network_timeout",
                summary = "请求超时。",
            };
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            watch.Stop();
            stages.Add(new
            {
                stage = "http",
                status = "failed",
                milliseconds = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                detail = exception.Message,
            });
            return new
            {
                targetId = target.Id,
                displayName = target.DisplayName,
                host = target.Host,
                origin = target.Origin,
                category = target.Category,
                path = "host-https-gateway",
                pathLabel = "ECL 宿主 HTTPS 网关（沿用当前代理配置）",
                measuredAt = DateTimeOffset.UtcNow,
                stages,
                reachedApplication = false,
                statusCode = (int?)null,
                latencyMs = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
                errorCode = "network_diagnostics.probe_failed",
                summary = $"请求失败：{exception.Message}",
            };
        }
    }

    private static async Task<bool> AppendHistoryAsync(
        object run,
        bool saveHistory,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (!saveHistory)
        {
            return false;
        }

        try
        {
            var existing = await ReadHistoryAsync(context, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(run, EclJson.Default));
            existing.Add(document.RootElement.Clone());
            var trimmed = existing.TakeLast(MaxHistoryEntries).Select(item => item.GetRawText()).ToArray();
            var json = $"[{string.Join(',', trimmed)}]";
            var written = await context
                .WriteSelfDataAsync("history.json", Encoding.UTF8.GetBytes(json), cancellationToken)
                .ConfigureAwait(false);
            return written.Success;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<List<JsonElement>> ReadHistoryAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var read = await context.ReadSelfDataAsync("history.json", cancellationToken).ConfigureAwait(false);
        if (!read.Success || read.Content is null || read.Content.Length == 0)
        {
            return [];
        }

        using var document = JsonDocument.Parse(read.Content);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToList();
    }

    private static async Task<AdditionModuleCommandResult> HistoryAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var entries = await ReadHistoryAsync(context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(
                true,
                $"{{\"entries\":{JsonSerializer.Serialize(entries, EclJson.Default)},\"count\":{entries.Count}}}");
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "network_diagnostics.history_corrupt",
                ErrorMessage: $"网络诊断历史损坏：{exception.Message}");
        }
    }

    private static async Task<AdditionModuleCommandResult> ClearHistoryAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var written = await context
            .WriteSelfDataAsync("history.json", Encoding.UTF8.GetBytes("[]"), cancellationToken)
            .ConfigureAwait(false);
        return written.Success
            ? new AdditionModuleCommandResult(true, "{\"cleared\":true}")
            : new AdditionModuleCommandResult(false, ErrorCode: written.ErrorCode, ErrorMessage: written.ErrorMessage);
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed record NetworkTarget(string Id, string DisplayName, string Origin, string Category)
    {
        public string Host => new Uri(Origin).Host;
    }

    private sealed class ProbePayload
    {
        public List<string>? TargetIds { get; init; }

        public int? TimeoutSeconds { get; init; }

        public bool? SaveHistory { get; init; }
    }
}
