// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;

namespace Ecl.VanillaToolkit;

/// <summary>
/// Vanilla Toolkit 的隔离运行时入口。核心查询实现仍由领域类型提供；这里只通过受控宿主 API
/// 记录版本标记并响应最小状态命令，不直接接触文件系统、UI 或启动器内部对象。
/// </summary>
public sealed class VanillaToolkitModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public async ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        var marker = JsonSerializer.Serialize(
            new
            {
                id = context.Id.Value,
                version = context.AdditionVersion,
                coreApi = context.CoreApiVersion,
            });
        var written = await context
            .WriteSelfDataAsync("initialized.json", Encoding.UTF8.GetBytes(marker), cancellationToken)
            .ConfigureAwait(false);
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
        if (string.Equals(command, "status", StringComparison.Ordinal))
        {
            var read = await context.ReadSelfDataAsync("initialized.json", cancellationToken).ConfigureAwait(false);
            return read.Success
                ? new AdditionModuleCommandResult(true, Encoding.UTF8.GetString(read.Content ?? []))
                : new AdditionModuleCommandResult(false, ErrorCode: read.ErrorCode, ErrorMessage: read.ErrorMessage);
        }

        return new AdditionModuleCommandResult(
            false,
            ErrorCode: "vanilla_toolkit.unknown_command",
            ErrorMessage: $"未知命令：{command}");
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
