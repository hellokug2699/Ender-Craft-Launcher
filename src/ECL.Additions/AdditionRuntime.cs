// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Core;
using Ecl.Deployment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.Additions;

public enum AdditionLoadState
{
    NotLoaded,
    Loading,
    Loaded,
    Disabled,
    Incompatible,
    Broken,
}

public sealed record AdditionRuntimeSnapshot(AdditionId Id, AdditionLoadState State, string? Error);

public sealed record ActivatedAddition(
    AdditionId Id,
    ReleaseVersion Version,
    Guid RuntimeId,
    int ProcessId,
    AdditionRuntimeMode Mode = AdditionRuntimeMode.Dedicated,
    string? RuntimeKey = null,
    int ActiveWorkspaces = 1,
    AdditionIsolationLevel SandboxLevel = AdditionIsolationLevel.ProcessBoundary);

/// <summary>宿主进程路径等可选运行参数；默认与 ECL 主程序位于同一目录。</summary>
public sealed record AdditionRuntimeOptions(
    string? HostExecutablePath = null,
    TimeSpan? CommandTimeout = null,
    AdditionSandboxOptions? SandboxOptions = null);

/// <summary>
/// 隔离 Addition 运行时（ADR 0055 §7–§9）：每个被激活的扩展在独立宿主进程中运行，通过经过
/// 握手令牌、协议版本与帧大小校验的命名管道通信。支持 Dedicated / Shared / Service 策略规划与
/// 跨工作区引用计数、跨 Addition 事件投递与强化 Windows Job Object 限制；宿主进程崩溃只影响
/// 该运行时且不自动重启。宿主进程不是完整 AppContainer OS 沙箱。
/// </summary>
public sealed class AdditionRuntime : IAsyncDisposable, IAdditionEventDelivery
{
    private const int MaxPayloadBytes = 64 * 1024;

    private readonly AdditionStateStore _stateStore;
    private readonly ReleaseVersion _coreApiVersion;
    private readonly ILogger _logger;
    private readonly AdditionRuntimeOptions _options;
    private readonly AdditionCapabilityManager _capabilityManager;
    private readonly AdditionResourceBroker _broker;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<AdditionId, RuntimeInstance> _loaded = [];

    public AdditionRuntime(
        AdditionStateStore stateStore,
        string additionsRoot,
        ReleaseVersion coreApiVersion,
        ILogger<AdditionRuntime>? logger = null,
        AdditionCapabilityManager? capabilityManager = null,
        AdditionRuntimeOptions? options = null,
        AdditionRuntimeGateways? gateways = null)
    {
        _stateStore = stateStore;
        AdditionsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(additionsRoot));
        _coreApiVersion = coreApiVersion;
        _logger = logger ?? NullLogger<AdditionRuntime>.Instance;
        _options = options ?? new AdditionRuntimeOptions();
        _capabilityManager = capabilityManager ?? new AdditionCapabilityManager(
            new AdditionGrantStore(Path.Combine(AdditionsRoot, "grants.json")));
        _broker = new AdditionResourceBroker(stateStore, _capabilityManager, AdditionsRoot, gateways);
        _broker.SetEventDelivery(this);
    }

    public string AdditionsRoot { get; }

    public AdditionCapabilityManager CapabilityManager => _capabilityManager;

    public AdditionSandboxReport? GetSandboxReport(AdditionId id) =>
        _loaded.TryGetValue(id, out var instance) ? instance.SandboxReport : null;

    public async Task DeliverAsync(
        AdditionId additionId,
        AdditionEvent message,
        CancellationToken cancellationToken = default)
    {
        if (!_loaded.TryGetValue(additionId, out var instance) || !instance.IsAlive)
        {
            return;
        }

        await instance.DeliverEventAsync(message, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<AdditionRuntimeSnapshot> Snapshot()
    {
        var load = _stateStore.Load();
        return load.Document.Additions.Select(record =>
        {
            if (_loaded.TryGetValue(record.Id, out var instance))
            {
                return instance.Error is null
                    ? new AdditionRuntimeSnapshot(record.Id, AdditionLoadState.Loaded, null)
                    : new AdditionRuntimeSnapshot(record.Id, AdditionLoadState.Broken, instance.Error);
            }

            return new AdditionRuntimeSnapshot(
                record.Id,
                record.Enabled ? AdditionLoadState.NotLoaded : AdditionLoadState.Disabled,
                load.IsCorrupt ? load.Error : null);
        }).ToArray();
    }

    public Task<Result<ActivatedAddition>> ActivateAsync(
        AdditionId id,
        CancellationToken cancellationToken = default) =>
        ActivateAsync(id, requirements: null, cancellationToken);

    /// <summary>
    /// 按策略激活隔离运行时（ADR 0055 §8）：未传 <paramref name="requirements"/> 时按默认 Dedicated
    /// 模式运行；传入时经 <see cref="AdditionRuntimePolicyEvaluator"/> 校验 Shared/Service 前置条件，
    /// Shared 模式在并发工作区上限内复用同一独立进程并递增工作区计数，Service 模式按独立后台服务运行。
    /// </summary>
    public async Task<Result<ActivatedAddition>> ActivateAsync(
        AdditionId id,
        AdditionRuntimeRequirements? requirements,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var load = _stateStore.Load();
            if (load.IsCorrupt)
            {
                return Result<ActivatedAddition>.Fail(
                    "additions.state_corrupt",
                    "扩展状态文件损坏，无法安全加载扩展。",
                    load.Error);
            }

            var record = load.Document.Additions.FirstOrDefault(item => item.Id == id);
            if (record is null)
            {
                return Result<ActivatedAddition>.Fail("additions.not_installed", $"扩展 {id.Value} 未安装。");
            }

            if (!record.Enabled)
            {
                return Result<ActivatedAddition>.Fail("additions.disabled", $"扩展 {id.Value} 已安装但未启用。");
            }

            if (record.CoreApiMin is not null &&
                record.CoreApiMax is not null &&
                (_coreApiVersion.CompareTo(record.CoreApiMin) < 0 || _coreApiVersion.CompareTo(record.CoreApiMax) > 0))
            {
                return Result<ActivatedAddition>.Fail(
                    "additions.incompatible_core_api",
                    $"扩展 {id.Value} 与当前 Core API {_coreApiVersion} 不兼容。");
            }

            var effectiveRequirements = requirements ?? new AdditionRuntimeRequirements(
                id,
                record.CoreApiMin ?? _coreApiVersion,
                record.CoreApiMax ?? _coreApiVersion);
            var evaluated = AdditionRuntimePolicyEvaluator.Evaluate(effectiveRequirements, _coreApiVersion);
            if (!evaluated.IsSuccess)
            {
                return Result<ActivatedAddition>.Fail(evaluated.Error!);
            }

            var plan = evaluated.Value!;

            if (_loaded.TryGetValue(id, out var existing))
            {
                if (existing.IsAlive)
                {
                    if (plan.Mode == AdditionRuntimeMode.Shared && existing.Plan.Mode == AdditionRuntimeMode.Shared)
                    {
                        if (!existing.TryAcquireWorkspace(effectiveRequirements.MaxConcurrentWorkspaces))
                        {
                            return Result<ActivatedAddition>.Fail(
                                "additions.runtime_workspace_limit",
                                $"扩展 {id.Value} 的共享运行时并发工作区数已达上限（{effectiveRequirements.MaxConcurrentWorkspaces}）。");
                        }

                        return Result<ActivatedAddition>.Ok(existing.Activation);
                    }

                    if (requirements is not null && existing.Plan.Mode != plan.Mode)
                    {
                        return Result<ActivatedAddition>.Fail(
                            "additions.runtime_mode_conflict",
                            $"扩展 {id.Value} 已按 {existing.Plan.Mode} 模式运行，不能直接切换为 {plan.Mode}。");
                    }

                    return Result<ActivatedAddition>.Ok(existing.Activation);
                }

                // 崩溃或已退出的运行时不得复用；显式激活创建全新的 Runtime ID。
                _loaded.Remove(id);
                _broker.DisposeEventSubscriptions(id);
                await existing.DisposeAsync().ConfigureAwait(false);
            }

            if (record.Type == AdditionType.Data)
            {
                return Result<ActivatedAddition>.Fail(
                    "additions.data_not_executable",
                    $"扩展 {id.Value} 是数据扩展，不提供可执行入口；请通过受控数据接口读取。");
            }

            var directory = Path.GetFullPath(record.Directory);
            if (!UpdatePathSafety.IsContainedIn(AdditionsRoot, directory) || !Directory.Exists(directory))
            {
                return Result<ActivatedAddition>.Fail(
                    "additions.install_missing",
                    $"扩展 {id.Value} 的安装目录不存在或越界。");
            }

            if (string.IsNullOrWhiteSpace(record.EntryAssembly))
            {
                return Result<ActivatedAddition>.Fail(
                    "additions.entry_missing",
                    $"扩展 {id.Value} 缺少入口程序集声明。");
            }

            var entryAssembly = Path.GetFullPath(Path.Combine(
                directory,
                record.EntryAssembly.Replace('/', Path.DirectorySeparatorChar)));
            if (!UpdatePathSafety.IsContainedIn(directory, entryAssembly) || !File.Exists(entryAssembly))
            {
                return Result<ActivatedAddition>.Fail(
                    "additions.entry_missing",
                    $"扩展 {id.Value} 的入口程序集缺失。");
            }

            var capabilities = _capabilityManager.RequireAllRequiredGranted(record);
            if (!capabilities.IsSuccess)
            {
                return Result<ActivatedAddition>.Fail(capabilities.Error!);
            }

            var host = ResolveHost();
            if (!host.IsSuccess)
            {
                return Result<ActivatedAddition>.Fail(host.Error!);
            }

            var runtimeId = Guid.NewGuid();
            var pipeName = $"ecl-addition-{runtimeId:N}";
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            RuntimeInstance? instance = null;
            try
            {
                instance = await StartHostAsync(
                        record,
                        plan,
                        runtimeId,
                        pipeName,
                        token,
                        directory,
                        entryAssembly,
                        host.Value!,
                        cancellationToken)
                    .ConfigureAwait(false);
                var initialized = await SendCommandAsync(
                        instance,
                        "initialize",
                        payload: null,
                        _options.CommandTimeout ?? TimeSpan.FromSeconds(AdditionRuntimeProtocol.CommandTimeoutSeconds),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!initialized.IsSuccess)
                {
                    await instance.DisposeAsync().ConfigureAwait(false);
                    return Result<ActivatedAddition>.Fail(initialized.Error!);
                }

                var response = initialized.Value!;
                if (!response.Success)
                {
                    await instance.DisposeAsync().ConfigureAwait(false);
                    return Result<ActivatedAddition>.Fail(
                        response.ErrorCode ?? "additions.runtime_initialize_failed",
                        response.ErrorMessage ?? $"扩展 {id.Value} 初始化失败。");
                }

                _loaded[id] = instance;
                _logger.LogInformation(
                    "扩展 {Addition} {Version} 已在 {Mode} 运行时 {RuntimeKey}（{RuntimeId}，PID {ProcessId}，沙箱 {Sandbox}）加载。",
                    id.Value,
                    record.Version,
                    plan.Mode,
                    plan.RuntimeKey,
                    runtimeId,
                    instance.Process.Id,
                    instance.SandboxReport.Level);
                return Result<ActivatedAddition>.Ok(instance.Activation);
            }
            catch (OperationCanceledException)
            {
                if (instance is not null)
                {
                    await instance.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
            {
                if (instance is not null)
                {
                    await instance.DisposeAsync().ConfigureAwait(false);
                }

                _logger.LogWarning(exception, "启动扩展 {Addition} 的隔离运行时失败。", id.Value);
                return Result<ActivatedAddition>.Fail(
                    "additions.runtime_start_failed",
                    $"扩展 {id.Value} 的隔离运行时启动失败；不影响普通启动。",
                    exception.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>向已激活扩展发送受控命令；命令中的资源访问仍由宿主 Broker 在调用时逐次检查授权。</summary>
    public async Task<Result<string?>> ExecuteAsync(
        AdditionId id,
        string command,
        string? payload = null,
        CancellationToken cancellationToken = default,
        TimeSpan? commandTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 128)
        {
            return Result<string?>.Fail("additions.command_invalid", "扩展命令无效。");
        }

        if (payload is not null && Encoding.UTF8.GetByteCount(payload) > MaxPayloadBytes)
        {
            return Result<string?>.Fail("additions.command_too_large", "扩展命令负载超出上限。");
        }

        if (!_loaded.TryGetValue(id, out var instance))
        {
            return Result<string?>.Fail("additions.runtime_not_active", $"扩展 {id.Value} 没有运行中的隔离运行时。");
        }

        if (!instance.IsAlive)
        {
            return Result<string?>.Fail(
                "additions.runtime_crashed",
                $"扩展 {id.Value} 的隔离运行时已异常退出；不会自动重启。",
                instance.Error);
        }

        var effectiveTimeout = commandTimeout is { } explicitTimeout && explicitTimeout > TimeSpan.Zero
            ? explicitTimeout
            : _options.CommandTimeout ?? TimeSpan.FromSeconds(AdditionRuntimeProtocol.CommandTimeoutSeconds);

        var response = await SendCommandAsync(
                instance,
                command,
                payload,
                effectiveTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return Result<string?>.Fail(response.Error!);
        }

        return response.Value!.Success
            ? Result<string?>.Ok(response.Value.Payload)
            : Result<string?>.Fail(
                response.Value.ErrorCode ?? "additions.command_failed",
                response.Value.ErrorMessage ?? $"扩展命令 {command} 执行失败。");
    }

    /// <summary>释放 Shared 运行时的一个工作区引用；当引用归零时关闭宿主进程（Service/Dedicated 按 Deactivate 语义处理）。</summary>
    public async Task<Result<int>> ReleaseWorkspaceAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loaded.TryGetValue(id, out var instance))
            {
                return Result<int>.Ok(0);
            }

            var remaining = instance.ReleaseWorkspace();
            if (remaining <= 0 && instance.Plan.Mode != AdditionRuntimeMode.Service)
            {
                _loaded.Remove(id);
                _broker.DisposeEventSubscriptions(id);
                await instance.DisposeAsync().ConfigureAwait(false);
                return Result<int>.Ok(0);
            }

            return Result<int>.Ok(remaining);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Result> DeactivateAsync(
        AdditionId id,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _broker.DisposeEventSubscriptions(id);
            if (!_loaded.Remove(id, out var instance))
            {
                return Result.Ok();
            }

            await instance.DisposeAsync().ConfigureAwait(false);
            return Result.Ok();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ShutdownAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var id in _loaded.Keys.ToArray())
        {
            await DeactivateAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var gate = _gate.WaitAsync();
        try
        {
            await gate.ConfigureAwait(false);
            _broker.DisposeEventSubscriptions();
            foreach (var instance in _loaded.Values.ToArray())
            {
                await instance.DisposeAsync().ConfigureAwait(false);
            }

            _loaded.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Result<string> ResolveHost()
    {
        if (!string.IsNullOrWhiteSpace(_options.HostExecutablePath))
        {
            return File.Exists(_options.HostExecutablePath)
                ? Result<string>.Ok(Path.GetFullPath(_options.HostExecutablePath))
                : Result<string>.Fail("additions.host_missing", "配置的 Addition 宿主程序不存在。", _options.HostExecutablePath);
        }

        var executable = Path.Combine(
            AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "ECL.AdditionHost.exe" : "ECL.AdditionHost");
        if (File.Exists(executable))
        {
            return Result<string>.Ok(executable);
        }

        var assembly = Path.Combine(AppContext.BaseDirectory, "ECL.AdditionHost.dll");
        if (File.Exists(assembly))
        {
            return Result<string>.Ok(assembly);
        }

        return Result<string>.Fail(
            "additions.host_missing",
            "未找到 ECL.AdditionHost；无法启动隔离扩展运行时。");
    }

    private async Task<RuntimeInstance> StartHostAsync(
        InstalledAddition record,
        AdditionRuntimePlan plan,
        Guid runtimeId,
        string pipeName,
        string token,
        string packageDirectory,
        string entryAssembly,
        string hostPath,
        CancellationToken cancellationToken)
    {
        var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = packageDirectory,
        };
        if (string.Equals(Path.GetExtension(hostPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = "dotnet";
            startInfo.ArgumentList.Add(hostPath);
        }
        else
        {
            startInfo.FileName = hostPath;
        }

        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("--runtime-id");
        startInfo.ArgumentList.Add(runtimeId.ToString("D"));
        startInfo.ArgumentList.Add("--addition-id");
        startInfo.ArgumentList.Add(record.Id.Value);
        startInfo.ArgumentList.Add("--addition-version");
        startInfo.ArgumentList.Add(record.Version.ToString());
        startInfo.ArgumentList.Add("--core-api-version");
        startInfo.ArgumentList.Add(_coreApiVersion.ToString());
        startInfo.ArgumentList.Add("--entry-assembly");
        startInfo.ArgumentList.Add(entryAssembly);
        startInfo.Environment[AdditionRuntimeProtocol.TokenEnvironmentVariable] = token;
        startInfo.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        startInfo.Environment["DOTNET_EnableCrashReport"] = "0";

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        IDisposable? sandbox = null;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("无法启动 Addition 宿主进程。");
            }

            // 强化 Windows Job Object：限制子进程数、UI 句柄/剪贴板/桌面交互与作业内存配额，随宿主关闭自动终止；
            // 仍非 AppContainer 或文件系统/网络 OS 沙箱（见 ADR 0055 §9），能力强制边界仍在 Broker。
            sandbox = WindowsJobObjectProcessSandbox.TryAttach(
                process,
                _options.SandboxOptions ?? new AdditionSandboxOptions(),
                out var sandboxReport);
            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(AdditionRuntimeProtocol.HandshakeTimeoutSeconds));
            await server.WaitForConnectionAsync(handshakeTimeout.Token).ConfigureAwait(false);

            var body = await AdditionRuntimeProtocol.ReadFrameAsync(server, handshakeTimeout.Token).ConfigureAwait(false)
                       ?? throw new InvalidDataException("Addition 宿主进程未发送握手消息。");
            var type = AdditionRuntimeFrame.ReadType(body);
            if (!string.Equals(type, AdditionRuntimeProtocol.HandshakeMessageType, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Addition 宿主进程发送了意外的握手消息。");
            }

            var hello = AdditionRuntimeFrame.Deserialize<AdditionRuntimeHelloMessage>(body);
            var tokenMatch = FixedTimeEquals(token, hello.Token);
            var identityMatch =
                string.Equals(hello.RuntimeId, runtimeId.ToString("D"), StringComparison.Ordinal) &&
                string.Equals(hello.AdditionId, record.Id.Value, StringComparison.Ordinal) &&
                string.Equals(hello.AdditionVersion, record.Version.ToString(), StringComparison.Ordinal);
            var protocolMatch = hello.ProtocolVersion == AdditionRuntimeProtocol.CurrentVersion;
            if (!tokenMatch || !identityMatch)
            {
                await AdditionRuntimeProtocol.WriteFrameAsync(
                        server,
                        new AdditionRuntimeHelloAckMessage
                        {
                            Accepted = false,
                            ProtocolVersion = AdditionRuntimeProtocol.CurrentVersion,
                            CoreApiVersion = _coreApiVersion.ToString(),
                            ErrorCode = "additions.runtime_identity_mismatch",
                            ErrorMessage = "运行时身份或握手令牌不匹配。",
                        },
                        handshakeTimeout.Token)
                    .ConfigureAwait(false);
                throw new InvalidDataException("Addition 宿主进程握手身份不匹配。");
            }

            if (!protocolMatch)
            {
                await AdditionRuntimeProtocol.WriteFrameAsync(
                        server,
                        new AdditionRuntimeHelloAckMessage
                        {
                            Accepted = false,
                            ProtocolVersion = AdditionRuntimeProtocol.CurrentVersion,
                            CoreApiVersion = _coreApiVersion.ToString(),
                            ErrorCode = "additions.runtime_protocol_mismatch",
                            ErrorMessage = $"IPC 协议版本不兼容：{hello.ProtocolVersion}。",
                        },
                        handshakeTimeout.Token)
                    .ConfigureAwait(false);
                throw new InvalidDataException("Addition 宿主进程 IPC 协议版本不兼容。");
            }

            await AdditionRuntimeProtocol.WriteFrameAsync(
                    server,
                    new AdditionRuntimeHelloAckMessage
                    {
                        Accepted = true,
                        ProtocolVersion = AdditionRuntimeProtocol.CurrentVersion,
                        CoreApiVersion = _coreApiVersion.ToString(),
                    },
                    handshakeTimeout.Token)
                .ConfigureAwait(false);

            var instance = new RuntimeInstance(
                record.Id,
                record.Version,
                plan,
                runtimeId,
                process,
                server,
                _broker,
                _logger,
                sandboxReport,
                sandbox);
            sandbox = null;
            instance.Start();
            return instance;
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
            }

            sandbox?.Dispose();
            process.Dispose();
            server.Dispose();
            throw;
        }
    }

    private async Task<Result<AdditionRuntimeCommandResponseMessage>> SendCommandAsync(
        RuntimeInstance instance,
        string command,
        string? payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (instance.Error is { } error)
        {
            return Result<AdditionRuntimeCommandResponseMessage>.Fail(
                "additions.runtime_crashed",
                "隔离 Addition 运行时已异常退出。",
                error);
        }

        var requestId = Interlocked.Increment(ref instance.NextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var completion = new TaskCompletionSource<AdditionRuntimeCommandResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!instance.TryAddCommand(requestId, completion))
        {
            return Result<AdditionRuntimeCommandResponseMessage>.Fail(
                "additions.runtime_busy",
                "隔离 Addition 运行时正忙或已退出。");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, instance.LifetimeToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await instance.WriteFrameAsync(
                    new AdditionRuntimeCommandMessage
                    {
                        RequestId = requestId,
                        Command = command,
                        Payload = payload,
                    },
                    timeoutSource.Token)
                .ConfigureAwait(false);
            var response = await completion.Task.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
            instance.RemoveCommand(requestId);
            return Result<AdditionRuntimeCommandResponseMessage>.Ok(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            instance.RemoveCommand(requestId);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            instance.RemoveCommand(requestId);
            if (instance.Error is { } runtimeError)
            {
                return Result<AdditionRuntimeCommandResponseMessage>.Fail(
                    "additions.runtime_crashed",
                    "隔离 Addition 运行时已异常退出。",
                    runtimeError);
            }

            await instance.MarkTimedOutAsync($"命令 {command} 超过 {timeout.TotalSeconds:0} 秒超时，已终止隔离运行时。").ConfigureAwait(false);
            _logger.LogWarning("扩展 {Addition} 命令 {Command} 超过 {TimeoutSeconds} 秒超时，已终止隔离运行时。", instance.Id.Value, command, (int)timeout.TotalSeconds);
            return Result<AdditionRuntimeCommandResponseMessage>.Fail(
                "additions.runtime_timeout",
                $"扩展命令 {command} 超过 {timeout.TotalSeconds:0} 秒超时，隔离运行时已终止。");
        }
        catch (IOException exception)
        {
            instance.RemoveCommand(requestId);
            return Result<AdditionRuntimeCommandResponseMessage>.Fail(
                "additions.runtime_crashed",
                "隔离 Addition 运行时连接已中断。",
                exception.Message);
        }
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private sealed class RuntimeInstance : IAsyncDisposable
    {
        private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(AdditionRuntimeProtocol.ShutdownTimeoutSeconds);

        private readonly ReleaseVersion _version;
        private readonly AdditionRuntimePlan _plan;
        private readonly Process _process;
        private readonly NamedPipeServerStream _pipe;
        private readonly AdditionResourceBroker _broker;
        private readonly ILogger _logger;
        private readonly AdditionSandboxReport _sandboxReport;
        private readonly IDisposable? _sandbox;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly SemaphoreSlim _hostRequestSlots = new(AdditionRuntimeProtocol.MaxConcurrentHostRequests, AdditionRuntimeProtocol.MaxConcurrentHostRequests);
        private readonly Dictionary<string, TaskCompletionSource<AdditionRuntimeCommandResponseMessage>> _pendingCommands = [];
        private readonly object _pendingLock = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly List<string> _stderrTail = [];
        private int _activeWorkspaces = 1;
        private int _rateWindowSecond;
        private int _rateWindowCount;
        private int _rateViolations;
        private volatile string? _error;
        private volatile bool _stopping;
        private Task? _readerTask;
        private Task? _exitTask;
        private int _disposed;

        public RuntimeInstance(
            AdditionId id,
            ReleaseVersion version,
            AdditionRuntimePlan plan,
            Guid runtimeId,
            Process process,
            NamedPipeServerStream pipe,
            AdditionResourceBroker broker,
            ILogger logger,
            AdditionSandboxReport sandboxReport,
            IDisposable? sandbox = null)
        {
            Id = id;
            _version = version;
            _plan = plan;
            RuntimeId = runtimeId;
            _process = process;
            _pipe = pipe;
            _broker = broker;
            _logger = logger;
            _sandboxReport = sandboxReport;
            _sandbox = sandbox;
        }

        public AdditionId Id { get; }

        public Guid RuntimeId { get; }

        public AdditionRuntimePlan Plan => _plan;

        public AdditionSandboxReport SandboxReport => _sandboxReport;

        public Process Process => _process;

        public ActivatedAddition Activation => new(
            Id,
            _version,
            RuntimeId,
            _process.Id,
            _plan.Mode,
            _plan.RuntimeKey,
            Volatile.Read(ref _activeWorkspaces),
            _sandboxReport.Level);

        public bool TryAcquireWorkspace(int maxConcurrent)
        {
            lock (_pendingLock)
            {
                if (_activeWorkspaces >= maxConcurrent)
                {
                    return false;
                }

                _activeWorkspaces++;
                return true;
            }
        }

        public int ReleaseWorkspace()
        {
            lock (_pendingLock)
            {
                if (_activeWorkspaces > 0)
                {
                    _activeWorkspaces--;
                }

                return _activeWorkspaces;
            }
        }

        public async Task DeliverEventAsync(AdditionEvent message, CancellationToken cancellationToken)
        {
            if (!IsAlive)
            {
                return;
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                await WriteFrameAsync(
                        new AdditionRuntimeEventMessage
                        {
                            Topic = message.Topic,
                            PayloadJson = message.PayloadJson,
                            Source = message.Source?.Value,
                            PublishedAt = message.PublishedAt,
                        },
                        linked.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // 事件投递失败不回传给发布者，不阻塞 Event Bus。
            }
        }

        public CancellationToken LifetimeToken => _lifetime.Token;

        public string? Error => _error;

        public bool IsAlive => _error is null && !_stopping && !_process.HasExited;

        public int NextRequestId;

        public void Start()
        {
            _ = Task.Run(() => DrainAsync(_process.StandardOutput, tail: null, logStderr: false));
            _ = Task.Run(() => DrainAsync(_process.StandardError, _stderrTail, logStderr: true));
            _readerTask = Task.Run(ReadLoopAsync);
            _exitTask = Task.Run(MonitorExitAsync);
        }

        private async Task DrainAsync(StreamReader reader, List<string>? tail = null, bool logStderr = false)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    var clipped = line.Length > 300 ? line[..300] : line;
                    if (logStderr)
                    {
                        _logger.LogWarning("扩展宿主 [{Addition}]：{Line}", Id.Value, clipped);
                    }

                    if (tail is null)
                    {
                        continue;
                    }

                    lock (tail)
                    {
                        if (tail.Count >= 16)
                        {
                            tail.RemoveAt(0);
                        }

                        tail.Add(clipped);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        public bool TryAddCommand(string requestId, TaskCompletionSource<AdditionRuntimeCommandResponseMessage> completion)
        {
            lock (_pendingLock)
            {
                if (_error is not null || _pendingCommands.Count >= 32)
                {
                    return false;
                }

                return _pendingCommands.TryAdd(requestId, completion);
            }
        }

        public void RemoveCommand(string requestId)
        {
            lock (_pendingLock)
            {
                _pendingCommands.Remove(requestId);
            }
        }

        public async Task WriteFrameAsync(object payload, CancellationToken cancellationToken)
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await AdditionRuntimeProtocol.WriteFrameAsync(_pipe, payload, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var body = await AdditionRuntimeProtocol.ReadFrameAsync(_pipe, _lifetime.Token).ConfigureAwait(false);
                    if (body is null)
                    {
                        Fail(_stopping ? null : "Addition 宿主进程关闭了 IPC 连接。");
                        return;
                    }

                    var type = AdditionRuntimeFrame.ReadType(body);
                    switch (type)
                    {
                        case AdditionRuntimeProtocol.HostRequestMessageType:
                            HandleHostRequest(body);
                            break;
                        case AdditionRuntimeProtocol.CommandResponseMessageType:
                            HandleCommandResponse(body);
                            break;
                        default:
                            Fail($"Addition 宿主进程发送了不允许的消息类型：{type}");
                            return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
            {
                Fail(_stopping ? null : $"Addition 宿主进程 IPC 失败：{exception.Message}");
            }
        }

        private async Task MonitorExitAsync()
        {
            try
            {
                await _process.WaitForExitAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
            }

            if (!_stopping)
            {
                var detail = string.Join(" | ", _stderrTail.TakeLast(3));
                Fail($"Addition 宿主进程异常退出（退出码 {SafeExitCode()}）{(string.IsNullOrWhiteSpace(detail) ? string.Empty : $"：{detail}")}");
            }
        }

        private int SafeExitCode()
        {
            try
            {
                return _process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }

        private void HandleCommandResponse(byte[] body)
        {
            AdditionRuntimeCommandResponseMessage response;
            try
            {
                response = AdditionRuntimeFrame.Deserialize<AdditionRuntimeCommandResponseMessage>(body);
            }
            catch (InvalidDataException exception)
            {
                Fail($"Addition 宿主进程发送了无效响应：{exception.Message}");
                return;
            }

            TaskCompletionSource<AdditionRuntimeCommandResponseMessage>? completion;
            lock (_pendingLock)
            {
                if (!_pendingCommands.Remove(response.RequestId, out completion))
                {
                    return;
                }
            }

            completion.TrySetResult(response);
        }

        private void HandleHostRequest(byte[] body)
        {
            AdditionRuntimeHostRequestMessage request;
            try
            {
                request = AdditionRuntimeFrame.Deserialize<AdditionRuntimeHostRequestMessage>(body);
            }
            catch (InvalidDataException exception)
            {
                _ = WriteHostErrorAsync("0", "additions.runtime_invalid_message", exception.Message);
                Fail($"Addition 宿主进程发送了无效请求：{exception.Message}");
                return;
            }

            if (request.RequestId.Length is 0 or > 64 ||
                request.Operation.Length is 0 or > 64 ||
                (request.Path is not null && request.Path.Length > 1024) ||
                (request.ArgumentJson is not null && request.ArgumentJson.Length > 32 * 1024))
            {
                _ = WriteHostErrorAsync(request.RequestId, "additions.runtime_invalid_message", "宿主请求字段超出限制。");
                return;
            }

            if (!AllowHostRequest())
            {
                _ = WriteHostErrorAsync(request.RequestId, "additions.runtime_rate_limited", "宿主请求超过速率限制。");
                return;
            }

            if (!_hostRequestSlots.Wait(0))
            {
                _ = WriteHostErrorAsync(request.RequestId, "additions.runtime_busy", "并发宿主请求超出上限。");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessHostRequestAsync(request).ConfigureAwait(false);
                }
                finally
                {
                    _hostRequestSlots.Release();
                }
            });
        }

        private bool AllowHostRequest()
        {
            var now = Environment.TickCount64;
            var second = (int)(now / 1000);
            lock (_pendingLock)
            {
                if (second != _rateWindowSecond)
                {
                    _rateWindowSecond = second;
                    _rateWindowCount = 0;
                }

                _rateWindowCount++;
                if (_rateWindowCount <= AdditionRuntimeProtocol.MaxCommandsPerSecond)
                {
                    return true;
                }

                _rateViolations++;
                if (_rateViolations > 3)
                {
                    Fail("Addition 宿主进程持续超出消息速率限制，已终止运行时。");
                }

                return false;
            }
        }

        private async Task ProcessHostRequestAsync(AdditionRuntimeHostRequestMessage request)
        {
            try
            {
                var response = await ExecuteHostOperationAsync(request).ConfigureAwait(false);
                await WriteFrameAsync(response, _lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                Fail(_stopping ? null : $"向 Addition 宿主进程返回响应失败：{exception.Message}");
            }
        }

        private async Task<AdditionRuntimeHostResponseMessage> ExecuteHostOperationAsync(
            AdditionRuntimeHostRequestMessage request)
        {
            try
            {
                switch (request.Operation)
                {
                    case "data.read":
                        {
                            var result = await _broker.ReadSelfDataAsync(Id, request.Path, _lifetime.Token).ConfigureAwait(false);
                            return DataResponse(request.RequestId, result);
                        }

                    case "data.write":
                        {
                            var content = DecodeContent(request.ContentBase64);
                            if (content.IsFailure)
                            {
                                return ErrorResponse(request.RequestId, content.Error!);
                            }

                            var result = await _broker
                                .WriteSelfDataAsync(Id, request.Path, content.Value!, _lifetime.Token)
                                .ConfigureAwait(false);
                            return DataResponse(request.RequestId, result);
                        }

                    case "network.http.request":
                        {
                            var argument = DeserializeArgument<AdditionHttpRequestArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(request.RequestId, "additions.network_argument_invalid", "网络请求参数无效。");
                            }

                            byte[]? content = null;
                            if (!string.IsNullOrEmpty(request.ContentBase64))
                            {
                                var decoded = DecodeContent(request.ContentBase64);
                                if (decoded.IsFailure)
                                {
                                    return ErrorResponse(request.RequestId, decoded.Error!);
                                }

                                content = decoded.Value;
                            }

                            var result = await _broker.SendHttpAsync(
                                    Id,
                                    new AdditionHttpRequest(argument.Method, argument.Url, argument.Headers ?? new Dictionary<string, string>(), content),
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            var metadata = JsonSerializer.Serialize(
                                new AdditionHttpResponseMetadata(result.StatusCode, result.ContentType, result.Location),
                                AdditionRuntimeProtocol.JsonOptions);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.Success ? metadata : null,
                                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
                            };
                        }

                    case "instance.metadata.read":
                        {
                            var result = await _broker.ListInstancesAsync(Id, _lifetime.Token).ConfigureAwait(false);
                            if (!result.IsSuccess)
                            {
                                return ErrorResponse(request.RequestId, result.Error!);
                            }

                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = true,
                                Payload = JsonSerializer.Serialize(
                                    result.Value!.Select(item => new AdditionHostInstanceSummary(
                                        item.Id,
                                        item.Name,
                                        item.GameVersion,
                                        item.Loader,
                                        item.LoaderVersion)),
                                    AdditionRuntimeProtocol.JsonOptions),
                            };
                        }

                    case "instance.files.read":
                        {
                            var argument = DeserializeArgument<AdditionInstanceArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(request.RequestId, "additions.instance_argument_invalid", "实例请求参数无效。");
                            }

                            var result = await _broker
                                .ReadInstanceFileAsync(Id, argument.InstanceId, request.Path, _lifetime.Token)
                                .ConfigureAwait(false);
                            return DataResponse(request.RequestId, result);
                        }

                    case "instance.log-session.read":
                        {
                            var argument = DeserializeArgument<AdditionLogSessionArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    "log_sessions.argument_invalid",
                                    "日志会话请求参数无效。");
                            }

                            var result = await _broker
                                .ReadLogSessionAsync(
                                    Id,
                                    argument.InstanceId,
                                    argument.SessionId,
                                    argument.SourceKind,
                                    argument.ArtifactId,
                                    argument.MaxBytes,
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            if (!result.Success)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    result.ErrorCode ?? "log_sessions.read_failed",
                                    result.ErrorMessage ?? "读取会话日志失败。");
                            }

                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = true,
                                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
                                Payload = result.Metadata is null
                                    ? null
                                    : JsonSerializer.Serialize(result.Metadata, AdditionRuntimeProtocol.JsonOptions),
                            };
                        }

                    case "instance.files.write":
                        {
                            var argument = DeserializeArgument<AdditionInstanceArgument>(request.ArgumentJson);
                            var content = DecodeContent(request.ContentBase64);
                            if (argument is null || content.IsFailure)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    content.IsFailure ? content.Error! : new EclError("additions.instance_argument_invalid", "实例请求参数无效。"));
                            }

                            var result = await _broker
                                .WriteInstanceFileAsync(Id, argument.InstanceId, request.Path, content.Value!, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                            };
                        }

                    case "additions.data.read":
                        {
                            var argument = DeserializeArgument<AdditionDataArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    "additions.data_argument_invalid",
                                    "数据扩展读取请求参数无效。");
                            }

                            var result = await _broker
                                .ReadAdditionDataAsync(Id, argument.AdditionId, request.Path, _lifetime.Token)
                                .ConfigureAwait(false);
                            return DataResponse(request.RequestId, result);
                        }

                    case "profiler.control":
                        {
                            var argument = DeserializeArgument<AdditionProfilerArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    "additions.profiler_argument_invalid",
                                    "Profiler 会话请求参数无效。");
                            }

                            var result = await _broker
                                .ExecuteProfilerOperationAsync(Id, argument.Operation, argument.PayloadJson, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "profiler.read":
                        {
                            var argument = DeserializeArgument<AdditionProfilerReadArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    "additions.profiler_argument_invalid",
                                    "Profiler 输出读取参数无效。");
                            }

                            var result = await _broker
                                .ReadProfilerOutputAsync(Id, argument.SessionId, argument.Offset, argument.Length, _lifetime.Token)
                                .ConfigureAwait(false);
                            return DataResponse(request.RequestId, result);
                        }

                    case "github.project":
                        {
                            var argument = DeserializeArgument<AdditionGitHubArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    "additions.github_argument_invalid",
                                    "GitHub 项目操作请求参数无效。");
                            }

                            var result = await _broker
                                .ExecuteGitHubOperationAsync(Id, argument.Operation, argument.PayloadJson, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "auth.proxy":
                        {
                            var argument = DeserializeArgument<AdditionCredentialArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(request.RequestId, "additions.credential_argument_invalid", "凭据代理请求参数无效。");
                            }

                            var result = await _broker
                                .ExecuteCredentialOperationAsync(Id, argument.Operation, argument.PayloadJson, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                Payload = result.PayloadJson,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                            };
                        }

                    case "instance.files.slice":
                        {
                            var argument = DeserializeArgument<AdditionInstanceFileSliceArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(request.RequestId, "additions.instance_argument_invalid", "实例请求参数无效。");
                            }

                            var result = await _broker
                                .ReadInstanceFileSliceAsync(Id, argument.InstanceId, request.Path, argument.Offset, argument.Length, _lifetime.Token)
                                .ConfigureAwait(false);
                            if (!result.Success)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    result.ErrorCode ?? "additions.instance_stream_failed",
                                    result.ErrorMessage ?? "分块读取实例文件失败。");
                            }

                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = true,
                                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
                                Payload = JsonSerializer.Serialize(
                                    new AdditionHostFileSliceMetadata(result.TotalBytes, result.Offset, result.HasMore, result.ModifiedAtUtc),
                                    AdditionRuntimeProtocol.JsonOptions),
                            };
                        }

                    case "instance.files.list":
                        {
                            var argument = DeserializeArgument<AdditionInstanceDirectoryArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(request.RequestId, "additions.instance_argument_invalid", "实例请求参数无效。");
                            }

                            var result = await _broker
                                .ListInstanceDirectoryAsync(Id, argument.InstanceId, argument.RelativePath, argument.MaxEntries, _lifetime.Token)
                                .ConfigureAwait(false);
                            if (!result.Success)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    result.ErrorCode ?? "additions.instance_list_failed",
                                    result.ErrorMessage ?? "列举实例目录失败。");
                            }

                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = true,
                                Payload = JsonSerializer.Serialize(
                                    new AdditionDirectoryListingPayload(result.Entries, result.Truncated),
                                    AdditionRuntimeProtocol.JsonOptions),
                            };
                        }

                    case "workspace.files.read":
                        {
                            var argument = DeserializeArgument<AdditionWorkspaceArgument>(request.ArgumentJson)
                                           ?? new AdditionWorkspaceArgument();
                            var result = await _broker
                                .ReadTempWorkspaceFileAsync(Id, request.Path, argument.Offset, argument.Length, _lifetime.Token)
                                .ConfigureAwait(false);
                            if (!result.Success)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    result.ErrorCode ?? "additions.workspace_read_failed",
                                    result.ErrorMessage ?? "读取工作区文件失败。");
                            }

                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = true,
                                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
                                Payload = JsonSerializer.Serialize(
                                    new AdditionHostFileSliceMetadata(result.TotalBytes, result.Offset, result.HasMore, result.ModifiedAtUtc),
                                    AdditionRuntimeProtocol.JsonOptions),
                            };
                        }

                    case "workspace.files.write":
                        {
                            var argument = DeserializeArgument<AdditionWorkspaceArgument>(request.ArgumentJson)
                                           ?? new AdditionWorkspaceArgument();
                            var content = DecodeContent(request.ContentBase64);
                            if (content.IsFailure)
                            {
                                return ErrorResponse(request.RequestId, content.Error!);
                            }

                            var result = await _broker
                                .WriteTempWorkspaceFileAsync(Id, request.Path, content.Value!, argument.Append, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "workspace.files.delete":
                        {
                            var result = await _broker
                                .DeleteTempWorkspaceFileAsync(Id, request.Path, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                            };
                        }

                    case "workspace.files.list":
                        {
                            var argument = DeserializeArgument<AdditionWorkspaceArgument>(request.ArgumentJson)
                                           ?? new AdditionWorkspaceArgument();
                            var result = await _broker
                                .ListTempWorkspaceDirectoryAsync(Id, argument.RelativePath, argument.MaxEntries, _lifetime.Token)
                                .ConfigureAwait(false);
                            if (!result.Success)
                            {
                                return ErrorResponse(
                                    request.RequestId,
                                    result.ErrorCode ?? "additions.workspace_list_failed",
                                    result.ErrorMessage ?? "列举工作区目录失败。");
                            }

                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = true,
                                Payload = JsonSerializer.Serialize(
                                    new AdditionDirectoryListingPayload(result.Entries, result.Truncated),
                                    AdditionRuntimeProtocol.JsonOptions),
                            };
                        }

                    case "documents.session":
                        {
                            var argument = DeserializeArgument<AdditionDocumentArgument>(request.ArgumentJson);
                            if (argument is null)
                            {
                                return ErrorResponse(request.RequestId, "documents.argument_invalid", "文档会话请求参数无效。");
                            }

                            byte[]? content = null;
                            if (request.ContentBase64 is not null)
                            {
                                var decoded = DecodeContent(request.ContentBase64);
                                if (decoded.IsFailure)
                                {
                                    return ErrorResponse(request.RequestId, decoded.Error!);
                                }

                                content = decoded.Value;
                            }

                            var result = await _broker
                                .ExecuteDocumentOperationAsync(Id, argument, content, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
                            };
                        }

                    case "account.appearance.read":
                        {
                            var argument = DeserializeArgument<AdditionAppearanceArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ReadAccountAppearanceAsync(Id, argument?.AccountId, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "files.import":
                        {
                            var argument = DeserializeArgument<AdditionFileImportArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ImportUserFileAsync(
                                    Id,
                                    argument is null
                                        ? null
                                        : new AdditionFileImportRequest(argument.Title, argument.AllowedExtensions, argument.MaxBytes),
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "archive.read":
                        {
                            var argument = DeserializeArgument<AdditionArchiveArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ExecuteArchiveOperationAsync(Id, argument, _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
                            };
                        }

                    case "instance.files.commit":
                        {
                            var argument = DeserializeArgument<AdditionInstanceCommitArgument>(request.ArgumentJson);
                            byte[]? stagedChunk = null;
                            if (request.ContentBase64 is not null)
                            {
                                var decoded = DecodeContent(request.ContentBase64);
                                if (decoded.IsFailure)
                                {
                                    return ErrorResponse(request.RequestId, decoded.Error!);
                                }

                                stagedChunk = decoded.Value;
                            }

                            var result = await _broker
                                .ExecuteInstanceCommitAsync(
                                    Id,
                                    argument is null
                                        ? null
                                        : new AdditionInstanceCommitRequest(
                                            argument.Action,
                                            argument.InstanceId,
                                            argument.RelativePath,
                                            argument.StagedRelativePath,
                                            argument.ExpectedStagedSha256),
                                    stagedChunk,
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "events.operation":
                        {
                            var argument = DeserializeArgument<AdditionEventArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ExecuteEventOperationAsync(
                                    Id,
                                    argument is null
                                        ? null
                                        : new AdditionEventRequest(
                                            argument.Action,
                                            argument.Topic,
                                            argument.TopicPrefix,
                                            argument.SubscriptionId,
                                            argument.Capacity,
                                            argument.PayloadJson),
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "files.export":
                        {
                            var argument = DeserializeArgument<AdditionFileExportArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ExportWorkspaceFileAsync(
                                    Id,
                                    argument is null
                                        ? null
                                        : new AdditionFileExportRequest(
                                            argument.Action,
                                            argument.WorkspaceRelativePath,
                                            argument.SuggestedFileName,
                                            argument.Title,
                                            argument.ExpectedSourceSha256,
                                            argument.ConfirmDestructiveReplace),
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "audio.playback":
                        {
                            var argument = DeserializeArgument<AdditionAudioPlaybackArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ExecuteAudioPlaybackAsync(
                                    Id,
                                    argument is null
                                        ? null
                                        : new AdditionAudioPlaybackRequest(
                                            argument.Action,
                                            argument.SourceScope,
                                            argument.RelativePath,
                                            argument.Volume,
                                            argument.PositionMs,
                                            argument.TrackTitle),
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    case "minecraft.audio-bridge":
                        {
                            var argument = DeserializeArgument<AdditionAudioBridgeArgument>(request.ArgumentJson);
                            var result = await _broker
                                .ExecuteAudioBridgeAsync(
                                    Id,
                                    argument is null
                                        ? null
                                        : new AdditionAudioBridgeRequest(
                                            argument.Action,
                                            argument.InstanceId,
                                            argument.AgentRelativePath,
                                            argument.AgentSha256,
                                            argument.MusicVolume,
                                            argument.VariantId,
                                            argument.MinecraftVersion,
                                            argument.Loader,
                                            argument.AdapterProfile,
                                            argument.MinJavaMajor),
                                    _lifetime.Token)
                                .ConfigureAwait(false);
                            return new AdditionRuntimeHostResponseMessage
                            {
                                RequestId = request.RequestId,
                                Success = result.Success,
                                ErrorCode = result.ErrorCode,
                                ErrorMessage = result.ErrorMessage,
                                Payload = result.PayloadJson,
                            };
                        }

                    default:
                        return ErrorResponse(
                            request.RequestId,
                            "additions.host_operation_unknown",
                            $"未知宿主操作：{request.Operation}");
                }
            }
            catch (OperationCanceledException)
            {
                return ErrorResponse(request.RequestId, "additions.host_operation_cancelled", "宿主操作已取消。");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            {
                return ErrorResponse(request.RequestId, "additions.host_operation_failed", exception.Message);
            }
        }

        private static T? DeserializeArgument<T>(string? json)
            where T : class
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(json, AdditionRuntimeProtocol.JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static DecodedContentResult DecodeContent(string? base64)
        {
            if (base64 is null)
            {
                return DecodedContentResult.Fail(new EclError("additions.content_missing", "请求缺少内容。"));
            }

            if (base64.Length == 0)
            {
                return DecodedContentResult.Ok([]);
            }

            try
            {
                return DecodedContentResult.Ok(Convert.FromBase64String(base64));
            }
            catch (FormatException)
            {
                return DecodedContentResult.Fail(new EclError("additions.content_invalid", "内容不是有效的 Base64。"));
            }
        }

        private static AdditionRuntimeHostResponseMessage DataResponse(string requestId, AdditionHostDataResult result) =>
            new()
            {
                RequestId = requestId,
                Success = result.Success,
                ErrorCode = result.ErrorCode,
                ErrorMessage = result.ErrorMessage,
                ContentBase64 = result.Content is null ? null : Convert.ToBase64String(result.Content),
            };

        private static AdditionRuntimeHostResponseMessage ErrorResponse(string requestId, EclError error) =>
            new()
            {
                RequestId = requestId,
                Success = false,
                ErrorCode = error.Code,
                ErrorMessage = error.Message,
            };

        private static AdditionRuntimeHostResponseMessage ErrorResponse(string requestId, string code, string message) =>
            new()
            {
                RequestId = requestId,
                Success = false,
                ErrorCode = code,
                ErrorMessage = message,
            };

        private sealed record DecodedContentResult(bool IsSuccess, byte[]? Value, EclError? Error)
        {
            public bool IsFailure => !IsSuccess;

            public static DecodedContentResult Ok(byte[] value) => new(true, value, null);

            public static DecodedContentResult Fail(EclError error) => new(false, null, error);
        }

        private async Task WriteHostErrorAsync(string requestId, string code, string message)
        {
            try
            {
                await WriteFrameAsync(
                        new AdditionRuntimeHostResponseMessage
                        {
                            RequestId = requestId,
                            Success = false,
                            ErrorCode = code,
                            ErrorMessage = message,
                        },
                        _lifetime.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        public async Task MarkTimedOutAsync(string message)
        {
            Fail(message);
            await DisposeAsync().ConfigureAwait(false);
        }

        private void Fail(string? message)
        {
            if (message is null)
            {
                return;
            }

            if (_error is null)
            {
                _error = message;
                _logger.LogWarning("扩展 {Addition} 的隔离运行时终止：{Message}", Id.Value, message);
            }

            _broker.DisposeEventSubscriptions(Id);
            _lifetime.Cancel();
            FailPending(message);
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
            }

            try
            {
                _pipe.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void FailPending(string message)
        {
            TaskCompletionSource<AdditionRuntimeCommandResponseMessage>[] pending;
            lock (_pendingLock)
            {
                pending = _pendingCommands.Values.ToArray();
                _pendingCommands.Clear();
            }

            foreach (var completion in pending)
            {
                completion.TrySetException(new IOException(message));
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var wasAlive = _error is null && !_process.HasExited;
            _stopping = true;
            try
            {
                if (wasAlive)
                {
                    using var shutdown = new CancellationTokenSource(ShutdownTimeout);
                    try
                    {
                        var requestId = Interlocked.Increment(ref NextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var completion = new TaskCompletionSource<AdditionRuntimeCommandResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (TryAddCommand(requestId, completion))
                        {
                            await WriteFrameAsync(
                                    new AdditionRuntimeCommandMessage { RequestId = requestId, Command = "shutdown" },
                                    shutdown.Token)
                                .ConfigureAwait(false);
                            await completion.Task.WaitAsync(shutdown.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
                    {
                    }

                    using var exitWait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await _process.WaitForExitAsync(exitWait.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            if (!_process.HasExited)
                            {
                                _process.Kill(entireProcessTree: true);
                            }
                        }
                        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                        {
                        }
                    }
                }
            }
            finally
            {
                _broker.DisposeEventSubscriptions(Id);
                _lifetime.Cancel();
                FailPending("隔离运行时已关闭。");
                try
                {
                    _pipe.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }

                _sandbox?.Dispose();
                try
                {
                    _process.Dispose();
                }
                catch (InvalidOperationException)
                {
                }

                _lifetime.Dispose();
                _writeGate.Dispose();
                _hostRequestSlots.Dispose();
                if (_readerTask is not null)
                {
                    try
                    {
                        await _readerTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
    }
}
