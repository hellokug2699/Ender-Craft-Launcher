// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using Ecl.Additions;
using Ecl.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.App.Services;

/// <summary>扩展功能页所需的真实安装/授权状态快照。</summary>
public sealed record AdditionFeatureState(
    bool Installed,
    bool Enabled,
    bool RequiredCapabilitiesGranted,
    string? Version,
    int? DataSchemaVersion,
    IReadOnlyList<string> MissingCapabilities)
{
    /// <summary>当前已获用户授权的能力 ID 集合；可选能力未授权时页面应禁用对应操作而非误报可用。</summary>
    public IReadOnlyList<string> GrantedCapabilities { get; init; } = [];

    public bool IsReady => Installed && Enabled && RequiredCapabilitiesGranted;

    public bool IsCapabilityGranted(string capabilityId) =>
        GrantedCapabilities.Contains(capabilityId, StringComparer.Ordinal);
}

/// <summary>
/// 工具中心扩展页面的受控入口（ADR 0032 §5、ADR 0053/0055）：页面只通过它查询安装/授权状态、
/// 调用隔离运行时命令或读取经清单校验的 Data Addition 文件，不直接构造宿主进程或访问安装目录。
/// </summary>
public interface IAdditionFeatureService
{
    Task<Result<AdditionFeatureState>> GetStateAsync(AdditionId id, CancellationToken cancellationToken = default);

    Task<Result<string?>> ExecuteCommandAsync(
        AdditionId id,
        string command,
        string? payload = null,
        CancellationToken cancellationToken = default);

    Task<Result<string?>> ExecuteCommandAsync(
        AdditionId id,
        string command,
        string? payload,
        TimeSpan? timeout,
        CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(id, command, payload, cancellationToken);

    Task<Result<byte[]>> ReadDataFileAsync(
        AdditionId id,
        string relativePath,
        CancellationToken cancellationToken = default);

    /// <summary>在更新、禁用、回滚或卸载前停用该扩展正在运行的隔离宿主进程。</summary>
    Task DeactivateAsync(AdditionId id, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>
/// 默认实现：与扩展管理共享同一 <c>additions/</c> 目录下的安装记录与授权记录；
/// 隔离运行时按需启动，未安装、禁用或缺少必需权限时在执行前拒绝。
/// </summary>
public sealed class AdditionFeatureService : IAdditionFeatureService, IAsyncDisposable
{
    private readonly AdditionStateStore _state;
    private readonly AdditionCapabilityManager _capabilities;
    private readonly AdditionDataStore _data;
    private readonly AdditionRuntime _runtime;
    private readonly ILogger<AdditionFeatureService> _logger;

    public AdditionFeatureService(
        IAppPaths paths,
        IAdditionNetworkGateway network,
        IAdditionInstanceGateway instances,
        IAdditionCredentialGateway credentials,
        IAdditionProfilerGateway profiler,
        IAdditionGitHubGateway github,
        IAdditionLogSessionGateway logSessions,
        IAdditionDocumentService documents,
        IAdditionAppearanceGateway appearance,
        IAdditionFileImportGateway? fileImport = null,
        IAdditionArchiveGateway? archive = null,
        IAdditionEventBus? eventBus = null,
        IAdditionFileExportGateway? fileExport = null,
        IAdditionAudioPlaybackGateway? audioPlayback = null,
        IAdditionAudioBridgeGateway? audioBridge = null,
        ILogger<AdditionFeatureService>? logger = null,
        ILogger<AdditionRuntime>? runtimeLogger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(profiler);
        ArgumentNullException.ThrowIfNull(github);
        ArgumentNullException.ThrowIfNull(logSessions);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(appearance);

        _logger = logger ?? NullLogger<AdditionFeatureService>.Instance;
        var root = paths.AdditionsDirectory;
        _state = new AdditionStateStore(Path.Combine(root, "installed.json"));
        _capabilities = new AdditionCapabilityManager(new AdditionGrantStore(Path.Combine(root, "grants.json")));
        _data = new AdditionDataStore(_state);
        _runtime = new AdditionRuntime(
            _state,
            root,
            AdditionCoreApi.Version,
            logger: runtimeLogger,
            capabilityManager: _capabilities,
            gateways: new AdditionRuntimeGateways(
                network,
                instances,
                credentials,
                _data,
                profiler,
                github,
                logSessions,
                documents,
                appearance,
                fileImport,
                archive ?? new HostManagedArchiveGateway(),
                eventBus,
                FileExport: fileExport,
                AudioPlayback: audioPlayback,
                AudioBridge: audioBridge));
    }

    public Task<Result<AdditionFeatureState>> GetStateAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var load = _state.Load();
        if (load.IsCorrupt)
        {
            return Task.FromResult(Result<AdditionFeatureState>.Fail(
                "additions.state_corrupt",
                "扩展状态文件损坏，无法读取扩展状态。",
                load.Error));
        }

        var record = load.Document.Additions.FirstOrDefault(item => item.Id == id);
        if (record is null)
        {
            return Task.FromResult(Result<AdditionFeatureState>.Ok(new AdditionFeatureState(
                false,
                false,
                false,
                null,
                null,
                [])));
        }

        var states = _capabilities.GetStates(record);
        if (!states.IsSuccess)
        {
            return Task.FromResult(Result<AdditionFeatureState>.Fail(states.Error!));
        }

        var missing = states.Value!
            .Where(item => item.Declaration.Required && !item.Granted)
            .Select(item => item.Definition.Id)
            .ToArray();
        var granted = states.Value!
            .Where(item => item.Granted)
            .Select(item => item.Definition.Id)
            .ToArray();
        return Task.FromResult(Result<AdditionFeatureState>.Ok(new AdditionFeatureState(
            true,
            record.Enabled,
            missing.Length == 0,
            record.Version.ToString(),
            record.DataSchemaVersion,
            missing)
        {
            GrantedCapabilities = granted,
        }));
    }

    public Task<Result<string?>> ExecuteCommandAsync(
        AdditionId id,
        string command,
        string? payload = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(id, command, payload, timeout: null, cancellationToken);

    public async Task<Result<string?>> ExecuteCommandAsync(
        AdditionId id,
        string command,
        string? payload,
        TimeSpan? timeout,
        CancellationToken cancellationToken = default)
    {
        var state = await GetStateAsync(id, cancellationToken).ConfigureAwait(false);
        if (!state.IsSuccess)
        {
            return Result<string?>.Fail(state.Error!);
        }

        var value = state.Value!;
        if (!value.Installed)
        {
            return Result<string?>.Fail("additions.not_installed", $"扩展 {id.Value} 未安装。");
        }

        if (!value.Enabled)
        {
            return Result<string?>.Fail("additions.disabled", $"扩展 {id.Value} 已禁用。");
        }

        if (!value.RequiredCapabilitiesGranted)
        {
            return Result<string?>.Fail(
                "additions.capability_required_missing",
                $"必需能力未获授权：{string.Join("、", value.MissingCapabilities)}；扩展不能启用或加载。");
        }

        var activated = await _runtime.ActivateAsync(id, cancellationToken).ConfigureAwait(false);
        if (!activated.IsSuccess)
        {
            _logger.LogWarning("激活扩展 {Addition} 失败：{Code} {Message}", id.Value, activated.Error!.Code, activated.Error.Message);
            return Result<string?>.Fail(activated.Error!);
        }

        var sw = Stopwatch.StartNew();
        var result = await _runtime.ExecuteAsync(id, command, payload, cancellationToken, timeout).ConfigureAwait(false);
        sw.Stop();
        if (!result.IsSuccess)
        {
            _logger.LogWarning(
                "扩展 {Addition} 命令 {Command} 失败（{ElapsedMs} ms）：{Code} {Message}",
                id.Value,
                command,
                sw.ElapsedMilliseconds,
                result.Error!.Code,
                result.Error.Message);
        }
        else if (sw.ElapsedMilliseconds >= 1000 || command is "index.build" or "snapshot.import" or "bridge.configure" or "bridge.release")
        {
            _logger.LogInformation(
                "扩展 {Addition} 命令 {Command} 执行完成（{ElapsedMs} ms）。",
                id.Value,
                command,
                sw.ElapsedMilliseconds);
        }

        return result;
    }

    public Task<Result<byte[]>> ReadDataFileAsync(
        AdditionId id,
        string relativePath,
        CancellationToken cancellationToken = default) =>
        _data.ReadFileAsync(id, relativePath, cancellationToken: cancellationToken);

    public async Task DeactivateAsync(AdditionId id, CancellationToken cancellationToken = default)
    {
        var result = await _runtime.DeactivateAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            _logger.LogInformation("已停用扩展 {Addition} 的隔离宿主进程。", id.Value);
        }
    }

    public ValueTask DisposeAsync() => _runtime.DisposeAsync();
}
