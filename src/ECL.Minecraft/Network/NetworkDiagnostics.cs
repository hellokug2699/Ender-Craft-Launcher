// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Ecl.Configuration.Network;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.Minecraft.Network;

public enum NetworkStageStatus
{
    Success,
    Failed,
    Timeout,
    Skipped,
    NotApplicable,
}

public sealed record NetworkStageResult(
    string Stage,
    NetworkStageStatus Status,
    double? Milliseconds = null,
    string? Detail = null);

/// <summary>
/// 网络路径必须被明确标注；代理结果不得冒充直连结果（ADR 0044 §6）。
/// Kind 取值：direct（直连）、proxy（手动代理）、system（操作系统代理）、invalid（手动代理配置无效）。
/// </summary>
public sealed record NetworkPath(string Kind, Uri? ProxyUri = null, string? Detail = null)
{
    public static NetworkPath Direct { get; } = new("direct");

    public static NetworkPath System { get; } = new("system");

    public bool IsDirect => string.Equals(Kind, "direct", StringComparison.OrdinalIgnoreCase);

    public string DisplayName => Kind.ToLowerInvariant() switch
    {
        "direct" => "直连",
        "system" => "系统代理",
        "invalid" => "代理配置无效",
        _ => ProxyUri is null ? "代理" : $"代理 {ProxyUri.Host}",
    };
}

/// <summary>解析 ECL 当前业务请求实际使用的网络路径（设置 → 网络）。</summary>
public interface INetworkPathProvider
{
    NetworkPath ResolveCurrentPath();
}

/// <summary>
/// 依据持久化的代理设置解析当前业务路径。代理模式与 TV/http 下载客户端保持一致：
/// none → 直连；system → 系统代理；manual → 手动代理端点，配置无效时显式给出 invalid 路径，
/// 不回退系统代理或直连（ADR 0044 §6）。
/// </summary>
public sealed class SettingsNetworkPathProvider(ISettingsService settings) : INetworkPathProvider
{
    public NetworkPath ResolveCurrentPath()
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = ProxySettings.Resolve(settings);
        return snapshot.Mode switch
        {
            ProxyMode.None => NetworkPath.Direct,
            ProxyMode.System => NetworkPath.System,
            ProxyMode.Manual when snapshot.IsValid && snapshot.Endpoint is not null =>
                new NetworkPath("proxy", snapshot.Endpoint.ToUri()),
            _ => new NetworkPath("invalid", Detail: snapshot.ErrorDetail ?? "手动代理配置无效。"),
        };
    }
}

public sealed record NetworkTarget(string Id, string DisplayName, Uri Uri, string Category)
{
    public override string ToString() => $"{DisplayName} ({Uri.Host})";
}

public sealed record NetworkTargetResult(
    string TargetId,
    string DisplayName,
    string Host,
    NetworkPath Path,
    DateTimeOffset MeasuredAt,
    IReadOnlyList<NetworkStageResult> Stages,
    bool ReachedApplication,
    int? HttpStatusCode,
    string? Summary)
{
    public double? TotalMilliseconds => Stages
        .Where(stage => stage.Milliseconds is not null)
        .Sum(stage => stage.Milliseconds!.Value);
}

public sealed record NetworkDiagnosticsRun(
    string RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    NetworkPath Path,
    IReadOnlyList<NetworkTargetResult> Results);

public sealed record NetworkProbeOptions(
    TimeSpan Timeout,
    int Repetitions = 1,
    string UserAgent = "ECL-NetworkDiagnostics/1.0");

/// <summary>同一批目标在“当前业务路径”与“直连”下的并列结果；两条路径各自保留独立结果对象。</summary>
public sealed record NetworkTargetComparison(
    string TargetId,
    string DisplayName,
    string Host,
    NetworkTargetResult Current,
    NetworkTargetResult Direct)
{
    public double? CurrentTotalMilliseconds => Current.TotalMilliseconds;

    public double? DirectTotalMilliseconds => Direct.TotalMilliseconds;
}

/// <summary>由用户明确发起的代理/直连对比结果（ADR 0044 §6.3）。</summary>
public sealed record NetworkComparison(
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    NetworkPath CurrentPath,
    NetworkDiagnosticsRun Current,
    NetworkDiagnosticsRun Direct,
    IReadOnlyList<NetworkTargetComparison> Targets);

public interface INetworkProbe
{
    Task<NetworkTargetResult> ProbeAsync(
        NetworkTarget target,
        NetworkPath path,
        NetworkProbeOptions options,
        CancellationToken cancellationToken = default);
}

public interface INetworkDiagnosticsService
{
    IReadOnlyList<NetworkTarget> Targets { get; }

    Task<Result<NetworkDiagnosticsRun>> RunAsync(
        IReadOnlyList<string>? targetIds = null,
        NetworkPath? path = null,
        NetworkProbeOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>当前 ECL 业务请求使用的网络路径（直连/系统代理/手动代理）。</summary>
    NetworkPath ResolveCurrentPath();

    /// <summary>
    /// 由用户明确发起的路径对比：分别沿当前业务路径与直连探测同一批目标并分别返回结果。
    /// 当前为直连时不执行对比；不修改任何网络设置。
    /// </summary>
    Task<Result<NetworkComparison>> CompareAsync(
        IReadOnlyList<string>? targetIds = null,
        NetworkProbeOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<NetworkDiagnosticsRun>>> ListHistoryAsync(
        CancellationToken cancellationToken = default);

    Task<Result> ClearHistoryAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 按需网络诊断（ADR 0044）。只做 DNS/TCP/TLS/HTTP 连通性与延迟检测，不做主动测速、
/// 不附加凭据、不常驻轮询、不上传结果。
/// </summary>
public sealed class HttpNetworkProbe : INetworkProbe
{
    public async Task<NetworkTargetResult> ProbeAsync(
        NetworkTarget target,
        NetworkPath path,
        NetworkProbeOptions options,
        CancellationToken cancellationToken = default)
    {
        var stages = new List<NetworkStageResult>();
        var host = target.Uri.Host;
        var port = target.Uri.Port;
        var reached = false;
        int? statusCode = null;

        if (string.Equals(path.Kind, "invalid", StringComparison.OrdinalIgnoreCase))
        {
            stages.Add(new NetworkStageResult(
                "proxy",
                NetworkStageStatus.Failed,
                Detail: path.Detail ?? "手动代理配置无效，未发起请求，也不回退直连。"));
            return Finish(target, path, stages, false, null, "手动代理配置无效，未发起请求。");
        }

        if (!path.IsDirect)
        {
            var pathNote = path.ProxyUri is null
                ? "系统代理路径下 DNS/TCP/TLS 由操作系统代理/网络栈处理，未单独探测。"
                : "代理路径下 DNS/TCP/TLS 由代理执行，未单独探测。";
            stages.Add(new NetworkStageResult("dns", NetworkStageStatus.NotApplicable, Detail: pathNote));
            stages.Add(new NetworkStageResult("tcp", NetworkStageStatus.NotApplicable, Detail: pathNote));
            stages.Add(new NetworkStageResult("tls", NetworkStageStatus.NotApplicable, Detail: pathNote));
        }
        else
        {
            var dnsWatch = Stopwatch.StartNew();
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dnsCts.CancelAfter(options.Timeout);
                var addresses = await Dns.GetHostAddressesAsync(host, dnsCts.Token).ConfigureAwait(false);
                dnsWatch.Stop();
                stages.Add(new NetworkStageResult(
                    "dns",
                    addresses.Length > 0 ? NetworkStageStatus.Success : NetworkStageStatus.Failed,
                    dnsWatch.Elapsed.TotalMilliseconds,
                    addresses.Length > 0 ? string.Join(", ", addresses.Select(item => item.ToString()).Take(3)) : "无解析结果。"));
                if (addresses.Length == 0)
                {
                    return Finish(target, path, stages, false, null, "DNS 解析失败。");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                dnsWatch.Stop();
                stages.Add(new NetworkStageResult("dns", NetworkStageStatus.Timeout, dnsWatch.Elapsed.TotalMilliseconds, "DNS 超时。"));
                return Finish(target, path, stages, false, null, "DNS 解析超时。");
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                dnsWatch.Stop();
                stages.Add(new NetworkStageResult("dns", NetworkStageStatus.Failed, dnsWatch.Elapsed.TotalMilliseconds, exception.Message));
                return Finish(target, path, stages, false, null, "DNS 解析失败。");
            }

            var tcpWatch = Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient();
                using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                tcpCts.CancelAfter(options.Timeout);
                await client.ConnectAsync(host, port, tcpCts.Token).ConfigureAwait(false);
                tcpWatch.Stop();
                stages.Add(new NetworkStageResult("tcp", NetworkStageStatus.Success, tcpWatch.Elapsed.TotalMilliseconds));
                if (target.Uri.Scheme == Uri.UriSchemeHttps)
                {
                    var tlsWatch = Stopwatch.StartNew();
                    try
                    {
                        await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: true);
                        using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        tlsCts.CancelAfter(options.Timeout);
                        await ssl.AuthenticateAsClientAsync(
                            new SslClientAuthenticationOptions { TargetHost = host },
                            tlsCts.Token).ConfigureAwait(false);
                        tlsWatch.Stop();
                        stages.Add(new NetworkStageResult(
                            "tls",
                            NetworkStageStatus.Success,
                            tlsWatch.Elapsed.TotalMilliseconds,
                            ssl.SslProtocol.ToString()));
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        tlsWatch.Stop();
                        stages.Add(new NetworkStageResult("tls", NetworkStageStatus.Timeout, tlsWatch.Elapsed.TotalMilliseconds, "TLS 握手超时。"));
                        return Finish(target, path, stages, false, null, "TCP 可达，但 TLS 握手超时。");
                    }
                    catch (Exception exception) when (exception is IOException or AuthenticationException)
                    {
                        tlsWatch.Stop();
                        stages.Add(new NetworkStageResult("tls", NetworkStageStatus.Failed, tlsWatch.Elapsed.TotalMilliseconds, exception.Message));
                        return Finish(target, path, stages, false, null, "TCP 可达，但 TLS 握手失败。");
                    }
                }
                else
                {
                    stages.Add(new NetworkStageResult("tls", NetworkStageStatus.NotApplicable, Detail: "HTTP 目标不使用 TLS。"));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                tcpWatch.Stop();
                stages.Add(new NetworkStageResult("tcp", NetworkStageStatus.Timeout, tcpWatch.Elapsed.TotalMilliseconds, "TCP 连接超时。"));
                return Finish(target, path, stages, false, null, "DNS 可达，但 TCP 连接超时。");
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                tcpWatch.Stop();
                stages.Add(new NetworkStageResult("tcp", NetworkStageStatus.Failed, tcpWatch.Elapsed.TotalMilliseconds, exception.Message));
                return Finish(target, path, stages, false, null, "DNS 可达，但 TCP 连接失败。");
            }
        }

        var httpWatch = Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseProxy = !path.IsDirect,
                Proxy = path.ProxyUri is null ? null : new WebProxy(path.ProxyUri),
                ConnectTimeout = options.Timeout,
            };
            using var http = new HttpClient(handler) { Timeout = options.Timeout };
            using var request = new HttpRequestMessage(HttpMethod.Head, target.Uri);
            request.Headers.TryAddWithoutValidation("User-Agent", options.UserAgent);
            using var response = await http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            httpWatch.Stop();
            statusCode = (int)response.StatusCode;
            reached = true;
            stages.Add(new NetworkStageResult(
                "http",
                NetworkStageStatus.Success,
                httpWatch.Elapsed.TotalMilliseconds,
                $"HTTP {statusCode} {response.ReasonPhrase}"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            httpWatch.Stop();
            stages.Add(new NetworkStageResult("http", NetworkStageStatus.Timeout, httpWatch.Elapsed.TotalMilliseconds, "HTTP 请求超时。"));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            httpWatch.Stop();
            stages.Add(new NetworkStageResult("http", NetworkStageStatus.Failed, httpWatch.Elapsed.TotalMilliseconds, exception.Message));
        }

        return Finish(
            target,
            path,
            stages,
            reached,
            statusCode,
            reached
                ? $"已到达应用层（HTTP {statusCode}）。"
                : "未取得 HTTP 响应；请结合各阶段结果判断。");
    }

    private static NetworkTargetResult Finish(
        NetworkTarget target,
        NetworkPath path,
        List<NetworkStageResult> stages,
        bool reached,
        int? statusCode,
        string summary) =>
        new(
            target.Id,
            target.DisplayName,
            target.Uri.Host,
            path,
            DateTimeOffset.UtcNow,
            stages,
            reached,
            statusCode,
            summary);
}

public sealed class NetworkDiagnosticsService : INetworkDiagnosticsService
{
    private const int MaxHistory = 50;

    private static readonly NetworkTarget[] DefaultTargets =
    [
        new("mojang", "Mojang 版本元数据", new Uri("https://launchermeta.mojang.com/"), "minecraft"),
        new("modrinth", "Modrinth API", new Uri("https://api.modrinth.com/"), "content"),
        new("curseforge", "CurseForge API", new Uri("https://api.curseforge.com/"), "content"),
        new("wiki", "Minecraft Wiki", new Uri("https://zh.minecraft.wiki/"), "knowledge"),
        new("mcmod", "MC 百科", new Uri("https://www.mcmod.cn/"), "knowledge"),
        new("github", "GitHub API", new Uri("https://api.github.com/"), "project"),
    ];

    private readonly INetworkProbe _probe;
    private readonly IAppPaths _paths;
    private readonly ILogger<NetworkDiagnosticsService> _logger;
    private readonly INetworkPathProvider? _pathProvider;

    public NetworkDiagnosticsService(
        INetworkProbe probe,
        IAppPaths paths,
        ILogger<NetworkDiagnosticsService>? logger = null,
        INetworkPathProvider? pathProvider = null)
    {
        _probe = probe;
        _paths = paths;
        _logger = logger ?? NullLogger<NetworkDiagnosticsService>.Instance;
        _pathProvider = pathProvider;
    }

    public IReadOnlyList<NetworkTarget> Targets => DefaultTargets;

    public NetworkPath ResolveCurrentPath() => _pathProvider?.ResolveCurrentPath() ?? NetworkPath.Direct;

    public async Task<Result<NetworkDiagnosticsRun>> RunAsync(
        IReadOnlyList<string>? targetIds = null,
        NetworkPath? path = null,
        NetworkProbeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new NetworkProbeOptions(TimeSpan.FromSeconds(6));
        path ??= ResolveCurrentPath();
        var selected = targetIds is null || targetIds.Count == 0
            ? DefaultTargets
            : DefaultTargets
                .Where(target => targetIds.Contains(target.Id, StringComparer.OrdinalIgnoreCase))
                .ToArray();
        if (selected.Length == 0)
        {
            return Result<NetworkDiagnosticsRun>.Fail(
                "network.unknown_target",
                "没有匹配的检测目标。");
        }

        var repetitions = Math.Clamp(options.Repetitions, 1, 3);
        var startedAt = DateTimeOffset.UtcNow;
        var results = new List<NetworkTargetResult>();
        foreach (var target in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var iteration = 0; iteration < repetitions; iteration++)
            {
                try
                {
                    results.Add(await _probe.ProbeAsync(target, path, options, cancellationToken)
                        .ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "网络诊断目标 {Target} 探测失败。", target.Id);
                    results.Add(new NetworkTargetResult(
                        target.Id,
                        target.DisplayName,
                        target.Uri.Host,
                        path,
                        DateTimeOffset.UtcNow,
                        [new NetworkStageResult("probe", NetworkStageStatus.Failed, Detail: exception.Message)],
                        false,
                        null,
                        "探测过程异常。"));
                }
            }
        }

        var run = new NetworkDiagnosticsRun(
            $"{startedAt:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32],
            startedAt,
            DateTimeOffset.UtcNow,
            path,
            results);
        var saved = await SaveHistoryAsync(run, cancellationToken).ConfigureAwait(false);
        if (!saved.IsSuccess)
        {
            _logger.LogWarning("保存网络诊断历史失败：{Error}", saved.Error);
        }

        return Result<NetworkDiagnosticsRun>.Ok(run);
    }

    public async Task<Result<NetworkComparison>> CompareAsync(
        IReadOnlyList<string>? targetIds = null,
        NetworkProbeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new NetworkProbeOptions(TimeSpan.FromSeconds(6));
        var currentPath = ResolveCurrentPath();
        if (currentPath.IsDirect)
        {
            return Result<NetworkComparison>.Fail(
                "network.compare_same_path",
                "当前 ECL 网络路径为直连，无需与直连对比；请在设置 → 网络配置代理后再试。");
        }

        var startedAt = DateTimeOffset.UtcNow;
        var current = await RunAsync(targetIds, currentPath, options, cancellationToken).ConfigureAwait(false);
        if (!current.IsSuccess)
        {
            return Result<NetworkComparison>.Fail(current.Error!);
        }

        var direct = await RunAsync(targetIds, NetworkPath.Direct, options, cancellationToken).ConfigureAwait(false);
        if (!direct.IsSuccess)
        {
            return Result<NetworkComparison>.Fail(direct.Error!);
        }

        var directByTarget = direct.Value!.Results
            .GroupBy(result => result.TargetId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var comparisons = new List<NetworkTargetComparison>();
        foreach (var currentResult in current.Value!.Results)
        {
            if (seen.Add(currentResult.TargetId) && directByTarget.TryGetValue(currentResult.TargetId, out var directResult))
            {
                comparisons.Add(new NetworkTargetComparison(
                    currentResult.TargetId,
                    currentResult.DisplayName,
                    currentResult.Host,
                    currentResult,
                    directResult));
            }
        }

        return Result<NetworkComparison>.Ok(new NetworkComparison(
            startedAt,
            DateTimeOffset.UtcNow,
            currentPath,
            current.Value!,
            direct.Value!,
            comparisons));
    }

    public async Task<Result<IReadOnlyList<NetworkDiagnosticsRun>>> ListHistoryAsync(
        CancellationToken cancellationToken = default)
    {
        var path = HistoryPath;
        if (!File.Exists(path))
        {
            return Result<IReadOnlyList<NetworkDiagnosticsRun>>.Ok([]);
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var history = JsonSerializer.Deserialize<List<NetworkDiagnosticsRun>>(json, EclJson.Default) ?? [];
            return Result<IReadOnlyList<NetworkDiagnosticsRun>>.Ok(history);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return Result<IReadOnlyList<NetworkDiagnosticsRun>>.Fail(
                "network.history_corrupt",
                "网络诊断历史损坏。",
                exception.Message);
        }
    }

    public Task<Result> ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(HistoryPath))
            {
                File.Delete(HistoryPath);
            }

            return Task.FromResult(Result.Ok());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(Result.Fail("network.history_clear_failed", "清除网络诊断历史失败。", exception.Message));
        }
    }

    private string HistoryPath => Path.Combine(_paths.ConfigDirectory, "network-diagnostics", "history.json");

    private async Task<Result> SaveHistoryAsync(
        NetworkDiagnosticsRun run,
        CancellationToken cancellationToken)
    {
        try
        {
            var history = new List<NetworkDiagnosticsRun>();
            if (File.Exists(HistoryPath))
            {
                var json = await File.ReadAllTextAsync(HistoryPath, cancellationToken).ConfigureAwait(false);
                history = JsonSerializer.Deserialize<List<NetworkDiagnosticsRun>>(json, EclJson.Default) ?? [];
            }

            history.Add(run);
            history = history.TakeLast(MaxHistory).ToList();
            var directory = Path.GetDirectoryName(HistoryPath)!;
            Directory.CreateDirectory(directory);
            var temporary = $"{HistoryPath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(history, EclJson.Indented),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, HistoryPath, overwrite: true);
            return Result.Ok();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return Result.Fail("network.history_write_failed", "保存网络诊断历史失败。", exception.Message);
        }
    }
}
