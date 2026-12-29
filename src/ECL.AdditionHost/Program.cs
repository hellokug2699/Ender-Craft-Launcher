// SPDX-License-Identifier: GPL-3.0-only

using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Ecl.Additions;

namespace Ecl.AdditionHost;

/// <summary>
/// 隔离 Addition 宿主进程（ADR 0055 §7）：与 ECL 主进程分离，通过经过身份握手、
/// 协议版本校验和尺寸限制的命名管道 IPC 接收命令，并只能经由宿主 API 请求受保护资源访问。
/// 本进程不是操作系统沙箱；它提供进程故障隔离与 API 边界，不宣称阻止任意本机代码。
/// </summary>
internal static class Program
{
    private const uint SemFailCriticalErrors = 0x0001;
    private const uint SemNoGpFaultErrorBox = 0x0002;
    private const uint SemNoOpenFileErrorBox = 0x8000;

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    private static async Task<int> Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox | SemNoOpenFileErrorBox);
        }

        var options = HostOptions.Parse(args);
        if (options is null)
        {
            Console.Error.WriteLine("参数无效：需要 --pipe、--runtime-id、--addition-id、--addition-version、--core-api-version、--entry-assembly。");
            return 64;
        }

        var token = Environment.GetEnvironmentVariable(AdditionRuntimeProtocol.TokenEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine("缺少运行时握手令牌。");
            return 64;
        }

        try
        {
            using var transport = new HostTransport();
            await transport.ConnectAndHandshakeAsync(options, token).ConfigureAwait(false);
            var exitCode = await transport.RunAsync(options).ConfigureAwait(false);
            return exitCode;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Addition 宿主进程失败：{exception.Message}");
            return 70;
        }
    }
}

internal sealed record HostOptions(
    string PipeName,
    string RuntimeId,
    string AdditionId,
    string AdditionVersion,
    string CoreApiVersion,
    string EntryAssembly)
{
    public static HostOptions? Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index + 1 < args.Length; index += 2)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal))
            {
                return null;
            }

            values[args[index][2..]] = args[index + 1];
        }

        return values.TryGetValue("pipe", out var pipe) &&
               values.TryGetValue("runtime-id", out var runtimeId) &&
               values.TryGetValue("addition-id", out var additionId) &&
               values.TryGetValue("addition-version", out var additionVersion) &&
               values.TryGetValue("core-api-version", out var coreApiVersion) &&
               values.TryGetValue("entry-assembly", out var entryAssembly) &&
               !string.IsNullOrWhiteSpace(pipe) &&
               !string.IsNullOrWhiteSpace(runtimeId) &&
               !string.IsNullOrWhiteSpace(additionId) &&
               !string.IsNullOrWhiteSpace(additionVersion) &&
               !string.IsNullOrWhiteSpace(coreApiVersion) &&
               !string.IsNullOrWhiteSpace(entryAssembly)
            ? new HostOptions(pipe, runtimeId, additionId, additionVersion, coreApiVersion, entryAssembly)
            : null;
    }
}

internal sealed class HostTransport : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(AdditionRuntimeProtocol.CommandTimeoutSeconds);

    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<AdditionRuntimeHostResponseMessage>> _pending = new(StringComparer.Ordinal);
    private readonly object _pendingLock = new();
    private System.IO.Pipes.NamedPipeClientStream? _pipe;
    private Stream? _stream;
    private int _nextRequestId;
    private volatile bool _shutdownRequested;

    public async Task ConnectAndHandshakeAsync(HostOptions options, string token)
    {
        _pipe = new System.IO.Pipes.NamedPipeClientStream(
            ".",
            options.PipeName,
            System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(AdditionRuntimeProtocol.HandshakeTimeoutSeconds));
        await _pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
        _stream = _pipe;

        await WriteFrameAsync(
                new AdditionRuntimeHelloMessage
                {
                    Token = token,
                    RuntimeId = options.RuntimeId,
                    AdditionId = options.AdditionId,
                    AdditionVersion = options.AdditionVersion,
                    ProtocolVersion = AdditionRuntimeProtocol.CurrentVersion,
                    CoreApiVersion = options.CoreApiVersion,
                })
            .ConfigureAwait(false);

        using var ackTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        ackTimeout.CancelAfter(TimeSpan.FromSeconds(AdditionRuntimeProtocol.HandshakeTimeoutSeconds));
        var body = await AdditionRuntimeProtocol.ReadFrameAsync(_stream, ackTimeout.Token).ConfigureAwait(false)
                   ?? throw new InvalidDataException("ECL 主机在握手阶段关闭了连接。");
        var type = AdditionRuntimeFrame.ReadType(body);
        if (!string.Equals(type, AdditionRuntimeProtocol.HandshakeAckMessageType, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"握手阶段收到意外消息：{type}");
        }

        var ack = AdditionRuntimeFrame.Deserialize<AdditionRuntimeHelloAckMessage>(body);
        if (!ack.Accepted || ack.ProtocolVersion != AdditionRuntimeProtocol.CurrentVersion)
        {
            throw new InvalidDataException($"ECL 主机拒绝启动 Addition：{ack.ErrorCode} {ack.ErrorMessage}");
        }
    }

    public async Task<int> RunAsync(HostOptions options)
    {
        var operations = new RemoteHostOperations(this);
        var context = new AdditionHostContext(
            AdditionId.Parse(options.AdditionId),
            options.AdditionVersion,
            options.CoreApiVersion,
            options.RuntimeId,
            operations);

        IAdditionModule? module = null;
        AdditionLoadContext? loadContext = null;
        var initialized = false;

        while (!_shutdownRequested)
        {
            byte[]? body;
            try
            {
                body = await AdditionRuntimeProtocol.ReadFrameAsync(_stream!, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException)
            {
                break;
            }

            if (body is null)
            {
                break;
            }

            string type;
            try
            {
                type = AdditionRuntimeFrame.ReadType(body);
            }
            catch (InvalidDataException)
            {
                break;
            }

            if (string.Equals(type, AdditionRuntimeProtocol.HostResponseMessageType, StringComparison.Ordinal))
            {
                CompleteHostResponse(body);
                continue;
            }

            if (string.Equals(type, AdditionRuntimeProtocol.EventMessageType, StringComparison.Ordinal))
            {
                AdditionRuntimeEventMessage eventMessage;
                try
                {
                    eventMessage = AdditionRuntimeFrame.Deserialize<AdditionRuntimeEventMessage>(body);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                var currentModule = module;
                if (currentModule is IAdditionModuleEventHandler eventHandler && initialized)
                {
                    var delivered = new AdditionEventMessage(
                        eventMessage.Topic,
                        eventMessage.PayloadJson,
                        eventMessage.Source,
                        eventMessage.PublishedAt);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await eventHandler.HandleEventAsync(delivered, context, _lifetime.Token).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // 订阅事件处理异常不终止宿主主循环。
                        }
                    });
                }

                continue;
            }

            if (!string.Equals(type, AdditionRuntimeProtocol.CommandMessageType, StringComparison.Ordinal))
            {
                break;
            }

            AdditionRuntimeCommandMessage command;
            try
            {
                command = AdditionRuntimeFrame.Deserialize<AdditionRuntimeCommandMessage>(body);
            }
            catch (InvalidDataException)
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                await _commandGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    var response = await ExecuteCommandAsync(command, options, context, operations, getModule, setModule).ConfigureAwait(false);
                    await WriteFrameAsync(response).ConfigureAwait(false);
                    if (string.Equals(command.Command, "shutdown", StringComparison.Ordinal))
                    {
                        _shutdownRequested = true;
                        _lifetime.Cancel();
                    }
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    _lifetime.Cancel();
                }
                finally
                {
                    _commandGate.Release();
                    FailPending();
                }
            });

            (IAdditionModule? Module, AdditionLoadContext? Context, bool Initialized) getModule() => (module, loadContext, initialized);
            void setModule(IAdditionModule? value, AdditionLoadContext? context, bool valueInitialized)
            {
                module = value;
                loadContext = context;
                initialized = valueInitialized;
            }
        }

        FailPending();
        try
        {
            if (module is not null && initialized)
            {
                using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(AdditionRuntimeProtocol.ShutdownTimeoutSeconds));
                await module.ShutdownAsync(shutdownTimeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 关闭路径尽力而为；父进程还会在超时后终止本进程。
        }
        finally
        {
            if (loadContext is not null)
            {
                try
                {
                    loadContext.Unload();
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        return 0;
    }

    private async Task<AdditionRuntimeCommandResponseMessage> ExecuteCommandAsync(
        AdditionRuntimeCommandMessage command,
        HostOptions options,
        AdditionHostContext context,
        RemoteHostOperations operations,
        Func<(IAdditionModule? Module, AdditionLoadContext? Context, bool Initialized)> getState,
        Action<IAdditionModule?, AdditionLoadContext?, bool> setState)
    {
        try
        {
            if (string.Equals(command.Command, "initialize", StringComparison.Ordinal))
            {
                var (module, _, _) = getState();
                if (module is not null)
                {
                    return Response(command, true);
                }

                var loaded = LoadModule(options.EntryAssembly);
                setState(loaded.Module, loaded.Context, false);
                await loaded.Module.InitializeAsync(context, _lifetime.Token).ConfigureAwait(false);
                setState(loaded.Module, loaded.Context, true);
                return Response(command, true);
            }

            if (string.Equals(command.Command, "shutdown", StringComparison.Ordinal))
            {
                var (module, _, initialized) = getState();
                if (module is not null && initialized)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(AdditionRuntimeProtocol.ShutdownTimeoutSeconds));
                    await module.ShutdownAsync(timeout.Token).ConfigureAwait(false);
                    setState(module, null, false);
                }

                return Response(command, true);
            }

            var (current, _, isInitialized) = getState();
            if (current is null || !isInitialized)
            {
                return Response(command, false, errorCode: "additions.runtime_not_initialized", errorMessage: "Addition 尚未初始化。");
            }

            if (current is IAdditionModuleCommandHandler handler)
            {
                var result = await handler.HandleCommandAsync(
                        command.Command,
                        command.Payload,
                        context,
                        _lifetime.Token)
                    .ConfigureAwait(false);
                return new AdditionRuntimeCommandResponseMessage
                {
                    RequestId = command.RequestId,
                    Success = result.Success,
                    Payload = result.Payload,
                    ErrorCode = result.ErrorCode,
                    ErrorMessage = result.ErrorMessage,
                };
            }

            return Response(command, false, errorCode: "additions.command_unsupported", errorMessage: "扩展不支持命令接口。");
        }
        catch (OperationCanceledException)
        {
            return Response(command, false, errorCode: "additions.command_cancelled", errorMessage: "命令已取消。");
        }
        catch (Exception exception)
        {
            return Response(command, false, errorCode: "additions.module_failed", errorMessage: exception.Message);
        }
    }

    private static AdditionRuntimeCommandResponseMessage Response(
        AdditionRuntimeCommandMessage command,
        bool success,
        string? payload = null,
        string? errorCode = null,
        string? errorMessage = null) =>
        new()
        {
            RequestId = command.RequestId,
            Success = success,
            Payload = payload,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
        };

    private static (IAdditionModule Module, AdditionLoadContext Context) LoadModule(string entryAssemblyPath)
    {
        var fullPath = Path.GetFullPath(entryAssemblyPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("入口程序集不存在。", fullPath);
        }

        var context = new AdditionLoadContext(fullPath);
        var assembly = context.LoadFromAssemblyPath(fullPath);
        Type?[] candidateTypes;
        try
        {
            candidateTypes = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            // 扩展程序集可能引用宿主未提供的领域程序集（例如 Ecl.Core）；只枚举能够加载的类型，
            // 不要求仅用于领域逻辑的类型全部可加载，也不把缺失依赖当作入口模块候选。
            candidateTypes = exception.Types;
        }

        var moduleType = candidateTypes
            .Where(type => type is not null)
            .FirstOrDefault(type =>
                typeof(IAdditionModule).IsAssignableFrom(type) &&
                type is { IsAbstract: false, IsInterface: false } &&
                type.GetConstructor(Type.EmptyTypes) is not null);
        if (moduleType is null)
        {
            context.Unload();
            throw new InvalidOperationException("扩展没有可用的 IAdditionModule 实现。");
        }

        return ((IAdditionModule)Activator.CreateInstance(moduleType)!, context);
    }

    public async Task<HostCallResult> CallHostRawAsync(
        string operation,
        string? path,
        byte[]? content,
        string? argumentJson,
        CancellationToken cancellationToken)
    {
        var requestId = Interlocked.Increment(ref _nextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var completion = new TaskCompletionSource<AdditionRuntimeHostResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock)
        {
            if (_pending.Count >= AdditionRuntimeProtocol.MaxConcurrentHostRequests)
            {
                return new HostCallResult(
                    new AdditionHostDataResult(false, "additions.runtime_busy", "并发宿主请求超出上限。"),
                    null);
            }

            _pending[requestId] = completion;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(RequestTimeout);
        using var registration = timeout.Token.Register(() =>
        {
            if (RemovePending(requestId))
            {
                completion.TrySetCanceled(timeout.Token);
            }
        });

        try
        {
            await WriteFrameAsync(
                    new AdditionRuntimeHostRequestMessage
                    {
                        RequestId = requestId,
                        Operation = operation,
                        Path = path,
                        ContentBase64 = content is null ? null : Convert.ToBase64String(content),
                        ArgumentJson = argumentJson,
                    },
                    timeout.Token)
                .ConfigureAwait(false);
            var response = await completion.Task.ConfigureAwait(false);
            byte[]? bytes = null;
            if (response.Success && response.ContentBase64 is not null)
            {
                bytes = Convert.FromBase64String(response.ContentBase64);
            }

            return new HostCallResult(
                new AdditionHostDataResult(response.Success, response.ErrorCode, response.ErrorMessage, bytes),
                response.Payload);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or FormatException or ObjectDisposedException)
        {
            RemovePending(requestId);
            return new HostCallResult(
                new AdditionHostDataResult(false, "additions.host_api_failed", exception.Message),
                null);
        }
    }

    private void CompleteHostResponse(byte[] body)
    {
        AdditionRuntimeHostResponseMessage response;
        try
        {
            response = AdditionRuntimeFrame.Deserialize<AdditionRuntimeHostResponseMessage>(body);
        }
        catch (InvalidDataException)
        {
            return;
        }

        TaskCompletionSource<AdditionRuntimeHostResponseMessage>? completion;
        lock (_pendingLock)
        {
            if (!_pending.Remove(response.RequestId, out completion))
            {
                return;
            }
        }

        completion.TrySetResult(response);
    }

    private bool RemovePending(string requestId)
    {
        lock (_pendingLock)
        {
            return _pending.Remove(requestId);
        }
    }

    private void FailPending()
    {
        TaskCompletionSource<AdditionRuntimeHostResponseMessage>[] pending;
        lock (_pendingLock)
        {
            pending = _pending.Values.ToArray();
            _pending.Clear();
        }

        foreach (var completion in pending)
        {
            completion.TrySetException(new IOException("IPC 连接已关闭。"));
        }
    }

    public async Task WriteFrameAsync(object payload, CancellationToken cancellationToken = default)
    {
        var stream = _stream ?? throw new ObjectDisposedException(nameof(HostTransport));
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AdditionRuntimeProtocol.WriteFrameAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _stream?.Dispose();
        _pipe?.Dispose();
        _lifetime.Dispose();
        _writeGate.Dispose();
        _commandGate.Dispose();
    }

    public sealed record HostCallResult(AdditionHostDataResult Result, string? Payload);

    private sealed class RemoteHostOperations(HostTransport transport) : IAdditionHostOperations
    {
        public async Task<AdditionHostDataResult> ReadSelfDataAsync(string relativePath, CancellationToken cancellationToken = default) =>
            (await transport.CallHostRawAsync("data.read", relativePath, null, null, cancellationToken).ConfigureAwait(false)).Result;

        public async Task<AdditionHostDataResult> WriteSelfDataAsync(
            string relativePath,
            byte[] content,
            CancellationToken cancellationToken = default) =>
            (await transport.CallHostRawAsync("data.write", relativePath, content, null, cancellationToken).ConfigureAwait(false)).Result;

        public async Task<AdditionHostHttpResult> SendHttpAsync(
            AdditionHostHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionHttpRequestArgument(
                    request.Method,
                    request.Url,
                    request.Headers is null ? null : new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase)),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("network.http.request", null, request.Content, argument, cancellationToken)
                .ConfigureAwait(false);
            if (!call.Result.Success)
            {
                return new AdditionHostHttpResult(false, 0, ErrorCode: call.Result.ErrorCode, ErrorMessage: call.Result.ErrorMessage);
            }

            AdditionHttpResponseMetadata? metadata;
            try
            {
                metadata = string.IsNullOrWhiteSpace(call.Payload)
                    ? null
                    : JsonSerializer.Deserialize<AdditionHttpResponseMetadata>(call.Payload, AdditionRuntimeProtocol.JsonOptions);
            }
            catch (JsonException)
            {
                metadata = null;
            }

            return metadata is null
                ? new AdditionHostHttpResult(false, 0, ErrorCode: "additions.network_response_invalid", ErrorMessage: "网络响应元数据无效。")
                : new AdditionHostHttpResult(
                    true,
                    metadata.StatusCode,
                    metadata.ContentType,
                    call.Result.Content,
                    metadata.Location);
        }

        public async Task<AdditionHostInstanceListResult> ListManagedInstancesAsync(CancellationToken cancellationToken = default)
        {
            var call = await transport
                .CallHostRawAsync("instance.metadata.read", null, null, null, cancellationToken)
                .ConfigureAwait(false);
            if (!call.Result.Success)
            {
                return new AdditionHostInstanceListResult(false, [], call.Result.ErrorCode, call.Result.ErrorMessage);
            }

            try
            {
                var instances = string.IsNullOrWhiteSpace(call.Payload)
                    ? []
                    : JsonSerializer.Deserialize<AdditionHostInstanceSummary[]>(call.Payload, AdditionRuntimeProtocol.JsonOptions) ?? [];
                return new AdditionHostInstanceListResult(true, instances);
            }
            catch (JsonException)
            {
                return new AdditionHostInstanceListResult(
                    false,
                    [],
                    "additions.instance_list_invalid",
                    "实例列表响应无效。");
            }
        }

        public async Task<AdditionHostDataResult> ReadInstanceFileAsync(
            string instanceId,
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionInstanceArgument(instanceId),
                AdditionRuntimeProtocol.JsonOptions);
            return (await transport
                .CallHostRawAsync("instance.files.read", relativePath, null, argument, cancellationToken)
                .ConfigureAwait(false)).Result;
        }

        public async Task<AdditionHostLogSessionResult> ReadLogSessionAsync(
            string instanceId,
            string sessionId,
            string sourceKind,
            string? artifactId,
            int maxBytes,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionLogSessionArgument(instanceId, sessionId, sourceKind, artifactId, maxBytes),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("instance.log-session.read", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            if (!call.Result.Success)
            {
                return new AdditionHostLogSessionResult(false, call.Result.ErrorCode, call.Result.ErrorMessage);
            }

            AdditionLogSessionMetadata? metadata = null;
            if (!string.IsNullOrWhiteSpace(call.Payload))
            {
                try
                {
                    metadata = JsonSerializer.Deserialize<AdditionLogSessionMetadata>(
                        call.Payload,
                        AdditionRuntimeProtocol.JsonOptions);
                }
                catch (JsonException exception)
                {
                    return new AdditionHostLogSessionResult(
                        false,
                        "log_sessions.response_invalid",
                        $"会话日志响应元数据无法解析：{exception.Message}");
                }
            }

            return new AdditionHostLogSessionResult(true, Content: call.Result.Content, Metadata: metadata);
        }

        public async Task<AdditionHostFileSliceResult> ReadInstanceFileSliceAsync(
            string instanceId,
            string relativePath,
            long offset,
            int length,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionInstanceFileSliceArgument(instanceId, offset, length),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("instance.files.slice", relativePath, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return SliceResult(call);
        }

        public async Task<AdditionHostDirectoryListResult> ListInstanceDirectoryAsync(
            string instanceId,
            string relativePath,
            int maxEntries,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionInstanceDirectoryArgument(instanceId, relativePath, maxEntries),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("instance.files.list", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return DirectoryResult(call);
        }

        public async Task<AdditionHostFileSliceResult> ReadTempWorkspaceFileAsync(
            string relativePath,
            long offset,
            int length,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionWorkspaceArgument(Offset: offset, Length: length),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("workspace.files.read", relativePath, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return SliceResult(call);
        }

        public async Task<AdditionHostOperationResult> WriteTempWorkspaceFileAsync(
            string relativePath,
            byte[] content,
            bool append,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionWorkspaceArgument(Append: append),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("workspace.files.write", relativePath, content, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> DeleteTempWorkspaceFileAsync(
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(new AdditionWorkspaceArgument(), AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("workspace.files.delete", relativePath, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostDirectoryListResult> ListTempWorkspaceDirectoryAsync(
            string relativePath,
            int maxEntries,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionWorkspaceArgument(RelativePath: relativePath, MaxEntries: maxEntries),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("workspace.files.list", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return DirectoryResult(call);
        }

        public async Task<AdditionHostDocumentResult> ExecuteDocumentOperationAsync(
            AdditionDocumentRequest request,
            byte[]? content,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionDocumentArgument(
                    request.Action,
                    request.Scope,
                    request.RelativePath,
                    request.SessionId,
                    request.ExpectedRevision,
                    request.DiscardChanges,
                    request.Offset,
                    request.Length),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("documents.session", null, content, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostDocumentResult(
                call.Result.Success,
                call.Payload,
                call.Result.Content,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ReadAccountAppearanceAsync(
            string? accountId,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionAppearanceArgument(accountId),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("account.appearance.read", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ImportUserFileAsync(
            AdditionFileImportRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionFileImportArgument(request.Title, request.AllowedExtensions, request.MaxBytes),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("files.import", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostPayloadResult> ExecuteArchiveOperationAsync(
            AdditionArchiveRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionArchiveArgument(
                    request.Action,
                    request.SourceScope,
                    request.InstanceId,
                    request.RelativePath,
                    request.EntryPath,
                    request.Offset,
                    request.Length),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("archive.read", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostPayloadResult(
                call.Result.Success,
                call.Payload,
                call.Result.Content,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ExecuteInstanceCommitAsync(
            AdditionInstanceCommitRequest request,
            byte[]? stagedChunk = null,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionInstanceCommitArgument(
                    request.Action,
                    request.InstanceId,
                    request.RelativePath,
                    request.StagedRelativePath,
                    request.ExpectedStagedSha256),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("instance.files.commit", null, stagedChunk, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ExecuteEventOperationAsync(
            AdditionEventRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionEventArgument(
                    request.Action,
                    request.Topic,
                    request.TopicPrefix,
                    request.SubscriptionId,
                    request.Capacity,
                    request.PayloadJson),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("events.operation", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        private static AdditionHostFileSliceResult SliceResult(HostCallResult call)
        {
            if (!call.Result.Success)
            {
                return new AdditionHostFileSliceResult(
                    false,
                    ErrorCode: call.Result.ErrorCode,
                    ErrorMessage: call.Result.ErrorMessage);
            }

            AdditionHostFileSliceMetadata? metadata;
            try
            {
                metadata = string.IsNullOrWhiteSpace(call.Payload)
                    ? null
                    : JsonSerializer.Deserialize<AdditionHostFileSliceMetadata>(call.Payload, AdditionRuntimeProtocol.JsonOptions);
            }
            catch (JsonException)
            {
                metadata = null;
            }

            return metadata is null
                ? new AdditionHostFileSliceResult(
                    false,
                    ErrorCode: "additions.slice_response_invalid",
                    ErrorMessage: "分块读取响应元数据无效。")
                : new AdditionHostFileSliceResult(
                    true,
                    call.Result.Content,
                    metadata.TotalBytes,
                    metadata.Offset,
                    metadata.HasMore,
                    metadata.ModifiedAtUtc);
        }

        private static AdditionHostDirectoryListResult DirectoryResult(HostCallResult call)
        {
            if (!call.Result.Success)
            {
                return new AdditionHostDirectoryListResult(
                    false,
                    [],
                    ErrorCode: call.Result.ErrorCode,
                    ErrorMessage: call.Result.ErrorMessage);
            }

            AdditionDirectoryListingPayload? payload;
            try
            {
                payload = string.IsNullOrWhiteSpace(call.Payload)
                    ? null
                    : JsonSerializer.Deserialize<AdditionDirectoryListingPayload>(call.Payload, AdditionRuntimeProtocol.JsonOptions);
            }
            catch (JsonException)
            {
                payload = null;
            }

            return payload is null
                ? new AdditionHostDirectoryListResult(
                    false,
                    [],
                    ErrorCode: "additions.list_response_invalid",
                    ErrorMessage: "目录列表响应无效。")
                : new AdditionHostDirectoryListResult(true, payload.Entries ?? [], payload.Truncated);
        }

        public async Task<AdditionHostOperationResult> WriteInstanceFileAsync(
            string instanceId,
            string relativePath,
            byte[] content,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionInstanceArgument(instanceId),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("instance.files.write", relativePath, content, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostDataResult> ReadAdditionDataAsync(
            string additionId,
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionDataArgument(additionId),
                AdditionRuntimeProtocol.JsonOptions);
            return (await transport
                .CallHostRawAsync("additions.data.read", relativePath, null, argument, cancellationToken)
                .ConfigureAwait(false)).Result;
        }

        public async Task<AdditionHostOperationResult> ExecuteProfilerOperationAsync(
            string operation,
            string? payloadJson = null,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionProfilerArgument(operation, payloadJson),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("profiler.control", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostDataResult> ReadProfilerOutputAsync(
            string sessionId,
            long offset,
            int length,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionProfilerReadArgument(sessionId, offset, length),
                AdditionRuntimeProtocol.JsonOptions);
            return (await transport
                .CallHostRawAsync("profiler.read", null, null, argument, cancellationToken)
                .ConfigureAwait(false)).Result;
        }

        public async Task<AdditionHostOperationResult> ExecuteGitHubOperationAsync(
            string operation,
            string? payloadJson = null,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionGitHubArgument(operation, payloadJson),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("github.project", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ExecuteCredentialOperationAsync(
            string operation,
            string? payloadJson = null,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionCredentialArgument(operation, payloadJson),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("auth.proxy", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ExportWorkspaceFileAsync(
            AdditionFileExportRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionFileExportArgument(
                    request.Action,
                    request.WorkspaceRelativePath,
                    request.SuggestedFileName,
                    request.Title,
                    request.ExpectedSourceSha256,
                    request.ConfirmDestructiveReplace),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("files.export", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ExecuteAudioPlaybackAsync(
            AdditionAudioPlaybackRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionAudioPlaybackArgument(
                    request.Action,
                    request.SourceScope,
                    request.RelativePath,
                    request.Volume,
                    request.PositionMs,
                    request.TrackTitle),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("audio.playback", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }

        public async Task<AdditionHostOperationResult> ExecuteAudioBridgeAsync(
            AdditionAudioBridgeRequest request,
            CancellationToken cancellationToken = default)
        {
            var argument = JsonSerializer.Serialize(
                new AdditionAudioBridgeArgument(
                    request.Action,
                    request.InstanceId,
                    request.AgentRelativePath,
                    request.AgentSha256,
                    request.MusicVolume,
                    request.VariantId,
                    request.MinecraftVersion,
                    request.Loader,
                    request.AdapterProfile,
                    request.MinJavaMajor),
                AdditionRuntimeProtocol.JsonOptions);
            var call = await transport
                .CallHostRawAsync("minecraft.audio-bridge", null, null, argument, cancellationToken)
                .ConfigureAwait(false);
            return new AdditionHostOperationResult(
                call.Result.Success,
                call.Payload,
                call.Result.ErrorCode,
                call.Result.ErrorMessage);
        }
    }

    private sealed class AdditionLoadContext : AssemblyLoadContext
    {
        private readonly string _directory;

        public AdditionLoadContext(string assemblyPath)
            : base(isCollectible: true)
        {
            _directory = Path.GetDirectoryName(assemblyPath)!;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, typeof(IAdditionModule).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var candidate = Path.Combine(_directory, $"{assemblyName.Name}.dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }
}
