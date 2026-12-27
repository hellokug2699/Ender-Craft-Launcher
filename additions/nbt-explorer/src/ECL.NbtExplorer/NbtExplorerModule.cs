// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.World.Nbt;

namespace Ecl.NbtExplorer;

/// <summary>
/// NBT Explorer 的隔离运行时入口（ADR 0027 / 0042）。当前实现只读浏览与检索：
/// 经受控实例文件读取取得 NBT 字节，复用 Native World Engine 的 NbtFile/NbtTag 解析并输出有界扁平节点。
/// 不直接写入实例文件；受控编辑需要经 Instance Engine 事务/快照边界，当前版本未开放。
/// </summary>
public sealed class NbtExplorerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int MaxBytes = 512 * 1024;
    public const int DefaultMaxNodes = 500;
    public const int MaxNodesLimit = 2000;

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
            case "status":
                return new AdditionModuleCommandResult(
                    true,
                    JsonSerializer.Serialize(
                        new
                        {
                            id = context.Id.Value,
                            version = context.AdditionVersion,
                            coreApi = context.CoreApiVersion,
                            readOnly = true,
                            maxBytes = MaxBytes,
                            maxNodes = MaxNodesLimit,
                            note = "当前版本提供只读浏览与检索；受控写入必须经实例事务与快照边界，尚未开放。",
                        },
                        EclJson.Default));

            case "inspect":
                return await InspectAsync(payload, context, cancellationToken).ConfigureAwait(false);

            default:
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "nbt_explorer.unknown_command",
                    ErrorMessage: $"未知命令：{command}");
        }
    }

    private static async Task<AdditionModuleCommandResult> InspectAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.payload_missing",
                ErrorMessage: "需要传入包含 instanceId 与 relativePath 的请求 JSON。");
        }

        InspectPayload? request;
        try
        {
            request = JsonSerializer.Deserialize<InspectPayload>(payload, InputJson);
        }
        catch (JsonException exception)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.payload_invalid",
                ErrorMessage: $"请求 JSON 无效：{exception.Message}");
        }

        if (string.IsNullOrWhiteSpace(request?.InstanceId) || string.IsNullOrWhiteSpace(request.RelativePath))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.input_invalid",
                ErrorMessage: "需要提供 instanceId 与 relativePath。");
        }

        var maxNodes = request.MaxNodes is >= 1 and <= MaxNodesLimit ? request.MaxNodes.Value : DefaultMaxNodes;
        var search = string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim();
        var read = await context
            .ReadInstanceFileAsync(request.InstanceId, request.RelativePath, cancellationToken)
            .ConfigureAwait(false);
        if (!read.Success)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: read.ErrorCode,
                ErrorMessage: read.ErrorMessage);
        }

        if (read.Content is null || read.Content.Length == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.input_empty",
                ErrorMessage: "NBT 文件为空。");
        }

        if (read.Content.Length > MaxBytes)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.input_too_large",
                ErrorMessage: "NBT 文件超出隔离读取上限；请选择较小的 NBT 文件。");
        }

        NbtTag root;
        try
        {
            root = NbtFile.Read(
                new MemoryStream(read.Content, writable: false),
                new NbtReadOptions
                {
                    MaxDepth = 64,
                    MaxArrayLength = 1_048_576,
                    MaxStringLength = 256 * 1024,
                    MaxBytes = MaxBytes,
                });
        }
        catch (Exception exception) when (exception is NbtFormatException or InvalidDataException or EndOfStreamException or IOException)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.invalid_nbt",
                ErrorMessage: $"无法解析 NBT：{exception.Message}");
        }

        var rows = new List<NodeRow>();
        var totalNodes = 0;
        var matchedNodes = 0;
        var truncated = false;
        const int MaxTraversal = 100_000;
        Traverse(root, BuildPath(string.Empty, root.Name), 0);

        var result = JsonSerializer.Serialize(
            new
            {
                input = new
                {
                    instanceId = request.InstanceId,
                    relativePath = request.RelativePath,
                    bytes = read.Content.Length,
                },
                summary = new
                {
                    rootType = root.Type.ToString(),
                    rootName = root.Name,
                    totalNodes,
                    matchedNodes,
                    returnedNodes = rows.Count,
                    truncated,
                    search,
                },
                nodes = rows.Select(row => new
                {
                    path = row.Path,
                    name = row.Name,
                    type = row.Type,
                    value = row.Value,
                    depth = row.Depth,
                }),
                note = "只读浏览结果；未对实例文件执行任何写入。",
            },
            EclJson.Default);
        return new AdditionModuleCommandResult(true, result);

        void Traverse(NbtTag tag, string path, int depth)
        {
            if (totalNodes >= MaxTraversal)
            {
                truncated = true;
                return;
            }

            totalNodes++;
            var value = FormatValue(tag);
            var matches = search is null ||
                          path.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                          tag.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                          tag.Type.ToString().Contains(search, StringComparison.OrdinalIgnoreCase) ||
                          value.Contains(search, StringComparison.OrdinalIgnoreCase);
            if (matches)
            {
                matchedNodes++;
                if (rows.Count < maxNodes)
                {
                    rows.Add(new NodeRow(path, tag.Name, tag.Type.ToString(), value, depth));
                }
                else
                {
                    truncated = true;
                }
            }

            if (!tag.IsContainer)
            {
                return;
            }

            if (tag.Type == NbtTagType.List)
            {
                for (var index = 0; index < tag.Children.Count; index++)
                {
                    Traverse(tag.Children[index], $"{path}[{index}]", depth + 1);
                }
            }
            else
            {
                foreach (var child in tag.Children)
                {
                    Traverse(child, BuildPath(path, child.Name), depth + 1);
                }
            }
        }
    }

    private static string BuildPath(string parent, string name) =>
        string.IsNullOrEmpty(name) ? parent : string.IsNullOrEmpty(parent) ? name : $"{parent}/{name}";

    private static string FormatValue(NbtTag tag) => tag.Type switch
    {
        NbtTagType.Byte => tag.GetByte().ToString(CultureInfo.InvariantCulture),
        NbtTagType.Short => tag.GetShort().ToString(CultureInfo.InvariantCulture),
        NbtTagType.Int => tag.GetInt().ToString(CultureInfo.InvariantCulture),
        NbtTagType.Long => tag.GetLong().ToString(CultureInfo.InvariantCulture),
        NbtTagType.Float => tag.GetFloat().ToString("R", CultureInfo.InvariantCulture),
        NbtTagType.Double => tag.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        NbtTagType.String => Truncate(tag.GetString() ?? string.Empty),
        NbtTagType.ByteArray => FormatArray(tag.GetByteArray().Select(value => value.ToString(CultureInfo.InvariantCulture))),
        NbtTagType.IntArray => FormatArray(tag.GetIntArray().Select(value => value.ToString(CultureInfo.InvariantCulture))),
        NbtTagType.LongArray => FormatArray(tag.GetLongArray().Select(value => value.ToString(CultureInfo.InvariantCulture))),
        NbtTagType.List => $"<列表 {tag.ListType}，{tag.Children.Count} 项>",
        NbtTagType.Compound => $"<复合，{tag.Children.Count} 项>",
        _ => string.Empty,
    };

    private static string FormatArray(IEnumerable<string> values)
    {
        var preview = values.Take(16).ToArray();
        return $"[{string.Join(", ", preview)}]";
    }

    private static string Truncate(string value) =>
        value.Length <= 200 ? value : value[..200] + "…";

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private sealed record NodeRow(string Path, string Name, string Type, string Value, int Depth);

    private sealed class InspectPayload
    {
        public string? InstanceId { get; init; }

        public string? RelativePath { get; init; }

        public string? Search { get; init; }

        public int? MaxNodes { get; init; }
    }
}
