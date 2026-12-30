// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;

namespace Ecl.VanillaToolkit;

/// <summary>
/// Vanilla Toolkit 的隔离运行时入口（ADR 0040）。提供离线原版工具命令（状态、坐标/区块/Region 换算、
/// 经验等级计算、铁砧惩罚与附魔兼容性检查、版本化指令语法模板与 Native UI 描述符），
/// 不直接接触文件系统、UI 或启动器内部对象。
/// </summary>
public sealed class VanillaToolkitModule : IAdditionModule, IAdditionModuleCommandHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public async ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken)
    {
        var marker = JsonSerializer.Serialize(
            new
            {
                id = context.Id.Value,
                version = context.AdditionVersion,
                coreApi = context.CoreApiVersion,
                tools = new[] { "registry", "calc.coordinates", "calc.xp", "calc.anvil", "command.syntax" },
            },
            JsonOptions);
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
        switch (command)
        {
            case "status":
                {
                    var read = await context.ReadSelfDataAsync("initialized.json", cancellationToken).ConfigureAwait(false);
                    return read.Success
                        ? new AdditionModuleCommandResult(true, Encoding.UTF8.GetString(read.Content ?? []))
                        : new AdditionModuleCommandResult(false, ErrorCode: read.ErrorCode, ErrorMessage: read.ErrorMessage);
                }

            case "calc.coordinates":
                {
                    if (!TryParse<CoordinateRequest>(payload, out var req, out var err))
                    {
                        return err!;
                    }

                    var result = VanillaToolkitCalculators.CalculateCoordinates(req!.X, req.Y, req.Z, req.FromNether);
                    return new AdditionModuleCommandResult(true, JsonSerializer.Serialize(result, JsonOptions));
                }

            case "calc.xp":
                {
                    if (!TryParse<ExperienceRequest>(payload, out var req, out var err))
                    {
                        return err!;
                    }

                    var result = VanillaToolkitCalculators.CalculateExperience(req!.CurrentLevel, req.TargetLevel);
                    return new AdditionModuleCommandResult(true, JsonSerializer.Serialize(result, JsonOptions));
                }

            case "calc.anvil":
                {
                    if (!TryParse<AnvilRequest>(payload, out var req, out var err))
                    {
                        return err!;
                    }

                    var result = VanillaToolkitCalculators.CalculateAnvil(
                        req!.TargetPriorWork,
                        req.SacrificePriorWork,
                        req.BaseCombineCost,
                        req.Rename,
                        req.Enchantments);
                    return new AdditionModuleCommandResult(true, JsonSerializer.Serialize(result, JsonOptions));
                }

            case "command.syntax":
                {
                    var version = "1.20.1";
                    if (!string.IsNullOrWhiteSpace(payload) && TryParse<CommandSyntaxRequest>(payload, out var req, out _))
                    {
                        version = string.IsNullOrWhiteSpace(req?.MinecraftVersion) ? "1.20.1" : req.MinecraftVersion!;
                    }

                    var templates = VanillaToolkitCalculators.GetCommandTemplates(version);
                    return new AdditionModuleCommandResult(
                        true,
                        JsonSerializer.Serialize(new { minecraftVersion = version, templates }, JsonOptions));
                }

            case "native-ui":
                {
                    var ui = new
                    {
                        type = "page",
                        apiVersion = "1.0.0",
                        title = "Vanilla Toolkit",
                        children = new object[]
                        {
                            new
                            {
                                type = "section",
                                title = "可用离线工具（ADR 0040）",
                                children = new object[]
                                {
                                    new
                                    {
                                        type = "list",
                                        items = new[]
                                        {
                                            "原版注册表查询（由 Vanilla Toolkit Data 提供版本化数据）",
                                            "主世界 / 下界坐标、区块与 Region 文件名换算（calc.coordinates）",
                                            "Minecraft 1.8+ 经验与等级差值计算（calc.xp）",
                                            "铁砧累计惩罚、生存上限与附魔互斥检查（calc.anvil）",
                                            "按版本区分的指令语法辅助（command.syntax）",
                                        },
                                    },
                                    new { type = "button", label = "刷新状态", command = "status" },
                                },
                            },
                        },
                    };
                    return new AdditionModuleCommandResult(true, JsonSerializer.Serialize(ui, JsonOptions));
                }

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "vanilla_toolkit.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static bool TryParse<T>(string? payload, out T? value, out AdditionModuleCommandResult? error)
        where T : class
    {
        value = null;
        error = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            error = new AdditionModuleCommandResult(false, ErrorCode: "vanilla_toolkit.payload_missing", ErrorMessage: "缺少请求 JSON。");
            return false;
        }

        try
        {
            value = JsonSerializer.Deserialize<T>(payload, JsonOptions);
            if (value is null)
            {
                error = new AdditionModuleCommandResult(false, ErrorCode: "vanilla_toolkit.payload_invalid", ErrorMessage: "请求 JSON 为空。");
                return false;
            }

            return true;
        }
        catch (JsonException exception)
        {
            error = new AdditionModuleCommandResult(false, ErrorCode: "vanilla_toolkit.payload_invalid", ErrorMessage: $"请求 JSON 无效：{exception.Message}");
            return false;
        }
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed class CoordinateRequest
    {
        public int X { get; init; }

        public int Y { get; init; } = 64;

        public int Z { get; init; }

        public bool FromNether { get; init; }
    }

    private sealed class ExperienceRequest
    {
        public int CurrentLevel { get; init; }

        public int TargetLevel { get; init; } = 30;
    }

    private sealed class AnvilRequest
    {
        public int TargetPriorWork { get; init; }

        public int SacrificePriorWork { get; init; }

        public int BaseCombineCost { get; init; }

        public bool Rename { get; init; }

        public IReadOnlyList<string>? Enchantments { get; init; }
    }

    private sealed class CommandSyntaxRequest
    {
        public string? MinecraftVersion { get; init; }
    }
}
