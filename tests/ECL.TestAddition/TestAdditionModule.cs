// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Ecl.Additions;

namespace Ecl.TestAddition;

/// <summary>
/// 测试用最小扩展：只通过受控宿主上下文读写自己的数据目录，并写入可观察的初始化/命令标记。
/// 它不引用启动器 UI、实例服务或任何内部对象，用于验证隔离运行时的按需加载与能力授权边界。
/// </summary>
public sealed class TestAdditionModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public async ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        var content = Encoding.UTF8.GetBytes(
            $"{context.Id.Value}|{context.AdditionVersion}|{context.CoreApiVersion}");
        var written = await context.WriteSelfDataAsync("initialized.txt", content, cancellationToken).ConfigureAwait(false);
        if (!written.Success)
        {
            throw new InvalidOperationException($"{written.ErrorCode}: {written.ErrorMessage}");
        }
    }

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.Equals(command, "write", StringComparison.Ordinal))
        {
            var written = await context.WriteSelfDataAsync(
                    payload ?? "command.txt",
                    Encoding.UTF8.GetBytes("command-" + (payload ?? "default")),
                    cancellationToken)
                .ConfigureAwait(false);
            return written.Success
                ? new AdditionModuleCommandResult(true, "written")
                : new AdditionModuleCommandResult(false, ErrorCode: written.ErrorCode, ErrorMessage: written.ErrorMessage);
        }

        if (string.Equals(command, "read", StringComparison.Ordinal))
        {
            var read = await context.ReadSelfDataAsync(payload ?? "initialized.txt", cancellationToken).ConfigureAwait(false);
            return read.Success
                ? new AdditionModuleCommandResult(true, Encoding.UTF8.GetString(read.Content ?? []))
                : new AdditionModuleCommandResult(false, ErrorCode: read.ErrorCode, ErrorMessage: read.ErrorMessage);
        }

        if (string.Equals(command, "http", StringComparison.Ordinal))
        {
            var url = string.IsNullOrWhiteSpace(payload) ? "https://api.example.com/v1" : payload;
            var result = await context.SendHttpAsync(new AdditionHostHttpRequest("GET", url), cancellationToken).ConfigureAwait(false);
            return result.Success
                ? new AdditionModuleCommandResult(true, $"{result.StatusCode}|{Encoding.UTF8.GetString(result.Content ?? [])}")
                : new AdditionModuleCommandResult(false, ErrorCode: result.ErrorCode, ErrorMessage: result.ErrorMessage);
        }

        if (string.Equals(command, "instances", StringComparison.Ordinal))
        {
            var result = await context.ListManagedInstancesAsync(cancellationToken).ConfigureAwait(false);
            return result.Success
                ? new AdditionModuleCommandResult(true, string.Join(",", result.Instances.Select(item => item.Id)))
                : new AdditionModuleCommandResult(false, ErrorCode: result.ErrorCode, ErrorMessage: result.ErrorMessage);
        }

        if (string.Equals(command, "read-instance", StringComparison.Ordinal))
        {
            var parts = (payload ?? string.Empty).Split('|', 2);
            if (parts.Length != 2)
            {
                return new AdditionModuleCommandResult(false, ErrorCode: "test.invalid_payload", ErrorMessage: "需要 instanceId|path");
            }

            var result = await context.ReadInstanceFileAsync(parts[0], parts[1], cancellationToken).ConfigureAwait(false);
            return result.Success
                ? new AdditionModuleCommandResult(true, Encoding.UTF8.GetString(result.Content ?? []))
                : new AdditionModuleCommandResult(false, ErrorCode: result.ErrorCode, ErrorMessage: result.ErrorMessage);
        }

        if (string.Equals(command, "write-instance", StringComparison.Ordinal))
        {
            var parts = (payload ?? string.Empty).Split('|', 3);
            if (parts.Length != 3)
            {
                return new AdditionModuleCommandResult(false, ErrorCode: "test.invalid_payload", ErrorMessage: "需要 instanceId|path|text");
            }

            var result = await context
                .WriteInstanceFileAsync(parts[0], parts[1], Encoding.UTF8.GetBytes(parts[2]), cancellationToken)
                .ConfigureAwait(false);
            return result.Success
                ? new AdditionModuleCommandResult(true, "written")
                : new AdditionModuleCommandResult(false, ErrorCode: result.ErrorCode, ErrorMessage: result.ErrorMessage);
        }

        if (string.Equals(command, "credential", StringComparison.Ordinal))
        {
            var result = await context
                .ExecuteCredentialOperationAsync(payload ?? "account.summary", null, cancellationToken)
                .ConfigureAwait(false);
            return result.Success
                ? new AdditionModuleCommandResult(true, result.PayloadJson)
                : new AdditionModuleCommandResult(false, ErrorCode: result.ErrorCode, ErrorMessage: result.ErrorMessage);
        }

        if (string.Equals(command, "crash", StringComparison.Ordinal))
        {
            Environment.FailFast("test addition crash");
        }

        return new AdditionModuleCommandResult(false, ErrorCode: "test.unknown_command", ErrorMessage: $"未知命令：{command}");
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}
