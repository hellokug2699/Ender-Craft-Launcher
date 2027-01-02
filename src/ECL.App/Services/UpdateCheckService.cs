// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Privacy;
using Ecl.Deployment;
using Ecl.Download;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.Services;

/// <summary>只读更新检查的结论；页面只呈现这些结论，不推断更多信息。</summary>
public enum UpdateCheckOutcome
{
    /// <summary>用户在设置 → 常规中关闭了更新检查。</summary>
    Disabled,

    /// <summary>缺少更新源、更新公钥等前置条件，还没有发起网络请求。</summary>
    Unavailable,

    /// <summary>已核对签名清单，当前版本不低于清单版本。</summary>
    UpToDate,

    /// <summary>已核对签名清单，清单版本高于当前部署版本。</summary>
    UpdateAvailable,

    /// <summary>已尝试检查（网络、签名或清单格式）但失败。</summary>
    Failed,
}

/// <summary>一次更新检查的真实结果。为空的可选字段表示该信息不可核实，页面应省略而不是补造。</summary>
public sealed record UpdateCheckReport(
    UpdateCheckOutcome Outcome,
    string Channel,
    string? CurrentVersion,
    string? AvailableVersion,
    string? ReleaseNotes,
    DateTimeOffset? PublishedAt,
    string? ErrorCode,
    string? Message,
    UpdateManifest? Manifest = null,
    Uri? PackageUri = null,
    byte[]? ManifestBytes = null,
    byte[]? SignatureBytes = null);

/// <summary>
/// 更新检查入口：核对远端 HTTPS 签名清单并与当前部署版本比较；
/// 自动后台检查遵守 <c>launcher.checkUpdates</c> 开关，用户手动检查可主动触发。
/// </summary>
public interface IUpdateCheckService
{
    Task<UpdateCheckReport> CheckAsync(CancellationToken cancellationToken = default);

    Task<UpdateCheckReport> CheckAsync(bool userInitiated, CancellationToken cancellationToken = default) =>
        CheckAsync(cancellationToken);
}

/// <summary>
/// 检查所需的进程外环境：安装目录（current.json / update-trust.json）与更新源地址。
/// 生产使用 <see cref="FromProcess"/>；测试注入临时目录，避免触碰真实安装。
/// </summary>
public sealed record UpdateCheckEnvironment(string BaseDirectory, string? Feed, string? TrustFile = null)
{
    public const string FeedEnvironmentVariable = "ECL_UPDATE_FEED";

    public const string OfficialFeed = UpdateFeed.OfficialBaseAddress;

    public static UpdateCheckEnvironment FromProcess() =>
        new(
            AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(FeedEnvironmentVariable) is { Length: > 0 } configured
                ? configured
                : OfficialFeed);

    public string ResolveTrustFile()
    {
        if (!string.IsNullOrWhiteSpace(TrustFile))
        {
            return TrustFile;
        }

        var local = Path.Combine(BaseDirectory, "update-trust.json");
        if (File.Exists(local))
        {
            return local;
        }

        var installRoot = UpdateLayout.ResolveInstallRoot(BaseDirectory);
        var rootTrust = Path.Combine(installRoot, "update-trust.json");
        return File.Exists(rootTrust) ? rootTrust : local;
    }
}

public sealed class UpdateCheckService : IUpdateCheckService
{
    private const string CheckUpdatesKey = "launcher.checkUpdates";
    private const string ChannelKey = "launcher.updateChannel";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly ISettingsService _settings;
    private readonly IHttpClientProvider _http;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly UpdateCheckEnvironment _environment;
    private readonly ICrossBorderTransferPolicy? _crossBorderPolicy;

    public UpdateCheckService(
        ISettingsService settings,
        IHttpClientProvider http,
        ILogger<UpdateCheckService>? logger = null,
        UpdateCheckEnvironment? environment = null,
        ICrossBorderTransferPolicy? crossBorderPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(http);

        _settings = settings;
        _http = http;
        _logger = logger ?? NullLogger<UpdateCheckService>.Instance;
        _environment = environment ?? UpdateCheckEnvironment.FromProcess();
        _crossBorderPolicy = crossBorderPolicy;
    }

    public Task<UpdateCheckReport> CheckAsync(CancellationToken cancellationToken = default) =>
        CheckAsync(userInitiated: false, cancellationToken);

    public async Task<UpdateCheckReport> CheckAsync(bool userInitiated, CancellationToken cancellationToken = default)
    {
        var channel = ResolveChannel();
        if (_crossBorderPolicy?.IsRestricted == true)
        {
            return userInitiated
                ? Unavailable(channel, CrossBorderErrors.DeclinedCode, CrossBorderErrors.DeclinedMessage)
                : new UpdateCheckReport(
                    UpdateCheckOutcome.Disabled,
                    channel.ToApiValue(),
                    CurrentVersionText(),
                    null,
                    null,
                    null,
                    null,
                    null);
        }

        if (!userInitiated && !_settings.Get<bool>(CheckUpdatesKey))
        {
            return new UpdateCheckReport(
                UpdateCheckOutcome.Disabled,
                channel.ToApiValue(),
                CurrentVersionText(),
                null,
                null,
                null,
                null,
                null);
        }

        var feedValue = _environment.Feed;
        if (string.IsNullOrWhiteSpace(feedValue))
        {
            return Unavailable(
                channel,
                "update.feed_not_configured",
                "未配置更新源。");
        }

        if (!Uri.TryCreate(feedValue, UriKind.Absolute, out var feed) ||
            !string.Equals(feed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Unavailable(channel, "update.insecure_feed", "更新源必须是 HTTPS 地址。");
        }

        var trust = await UpdateTrustStore
            .FromFileAsync(_environment.ResolveTrustFile(), cancellationToken)
            .ConfigureAwait(false);
        if (!trust.IsSuccess)
        {
            return Unavailable(channel, trust.Error!.Code, trust.Error.Message);
        }

        using var http = _http.CreateUpdateClient();
        http.Timeout = RequestTimeout;
        var client = new UpdateClient(http, new UpdateSignatureVerifier(trust.Value!));

        Result<UpdateCheckResult> check;
        try
        {
            check = await client.CheckAsync(feed, channel, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TaskCanceledException or IOException)
        {
            _logger.LogWarning(exception, "检查更新失败：{Feed}", feedValue);
            return Failed(channel, "update.check_failed", exception.Message);
        }

        if (!check.IsSuccess)
        {
            var errorMessage = check.Error!.Code is "update.feed_not_found" or "update.manifest_not_found" &&
                               channel == UpdateChannel.Main
                ? "正式版（main）通道尚未发布首个更新清单；可先切换至开发版（dev）或每夜构建（nightly）检查更新。"
                : check.Error.Message;
            return Failed(channel, check.Error.Code, errorMessage);
        }

        var manifest = check.Value!.Manifest;
        var current = await ResolveCurrentVersionAsync(cancellationToken).ConfigureAwait(false);
        var available = current is null || manifest.Version.CompareTo(current) > 0;
        if (available)
        {
            var updaterVersion = ReleaseVersion.TryParse(BuildInfo.Version, out var parsedBuild)
                ? parsedBuild
                : current ?? ReleaseVersion.Parse("0.1.0");
            var compatibility = UpdateCompatibility.EnsureCompatible(manifest, updaterVersion);
            if (!compatibility.IsSuccess)
            {
                return Failed(channel, compatibility.Error!.Code, compatibility.Error.Message);
            }
        }

        return new UpdateCheckReport(
            available ? UpdateCheckOutcome.UpdateAvailable : UpdateCheckOutcome.UpToDate,
            channel.ToApiValue(),
            current?.ToString(),
            manifest.Version.ToString(),
            manifest.ReleaseNotes,
            manifest.PublishedAt,
            null,
            null,
            manifest,
            check.Value.PackageUri,
            check.Value.ManifestBytes,
            check.Value.SignatureBytes);
    }

    private UpdateChannel ResolveChannel()
    {
        var raw = _settings.Get<string>(ChannelKey);
        return UpdateChannels.TryParse(raw, out var channel) ? channel : UpdateChannel.Stable;
    }

    /// <summary>
    /// 当前部署版本以安装布局的 <c>current.json</c> 为准；开发构建或未部署时回退到程序集版本。
    /// 两者都不可解析时返回 null，页面按“当前版本未知”呈现，不猜测。
    /// </summary>
    private async Task<ReleaseVersion?> ResolveCurrentVersionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var installRoot = UpdateLayout.ResolveInstallRoot(_environment.BaseDirectory);
            var current = await new UpdateLayout(installRoot)
                .ReadCurrentAsync(cancellationToken)
                .ConfigureAwait(false);
            if (current.IsSuccess && current.Value!.ParsedVersion is { } version)
            {
                return version;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException)
        {
            _logger.LogInformation(exception, "无法读取安装布局的当前版本指针，回退到程序集版本。");
        }

        return ReleaseVersion.TryParse(BuildInfo.Version, out var fallback) ? fallback : null;
    }

    private string? CurrentVersionText() =>
        ReleaseVersion.TryParse(BuildInfo.Version, out var version) ? version.ToString() : BuildInfo.Version;

    private UpdateCheckReport Unavailable(UpdateChannel channel, string code, string message) =>
        new(
            UpdateCheckOutcome.Unavailable,
            channel.ToApiValue(),
            CurrentVersionText(),
            null,
            null,
            null,
            code,
            message);

    private UpdateCheckReport Failed(UpdateChannel channel, string code, string message) =>
        new(
            UpdateCheckOutcome.Failed,
            channel.ToApiValue(),
            CurrentVersionText(),
            null,
            null,
            null,
            code,
            message);
}
