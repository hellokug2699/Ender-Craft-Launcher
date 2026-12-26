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
