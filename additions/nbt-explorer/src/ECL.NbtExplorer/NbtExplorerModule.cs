// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;
using Ecl.World.Nbt;

namespace Ecl.NbtExplorer;

/// <summary>
/// NBT Explorer 的隔离运行时入口（ADR 0027 / 0042）。提供只读浏览/检索与受控编辑：
/// 读取经受控实例文件读取取得 NBT 字节，复用 Native World Engine 的 NbtFile/NbtTag 解析；
/// 修改仅在用户显式提交并经 <c>instance.files.write</c> 授权后，由宿主实例事务服务写回
/// （遵守并发锁、快照与恢复边界），并要求调用方提交读取时获得的文件 SHA-256 以防并发覆盖。
/// </summary>
public sealed class NbtExplorerModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int MaxBytes = 512 * 1024;
    public const int DefaultMaxNodes = 500;
    public const int MaxNodesLimit = 2000;
    public const int MaxEditOperations = 16;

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
                            readOnly = false,
                            supportsEdit = true,
                            maxBytes = MaxBytes,
                            maxNodes = MaxNodesLimit,
                            maxEditOperations = MaxEditOperations,
                            note = "支持只读浏览/检索与受控编辑；写入必须经宿主实例事务与文件哈希校验，不直接写实例文件。",
                        },
                        EclJson.Default));

            case "inspect":
                return await InspectAsync(payload, context, cancellationToken).ConfigureAwait(false);

            case "edit":
                return await EditAsync(payload, context, cancellationToken).ConfigureAwait(false);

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

        if (!TryReadNbt(read.Content, out var root, out var parseError))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.invalid_nbt",
                ErrorMessage: $"无法解析 NBT：{parseError}");
        }

        var rows = new List<NodeRow>();
        var totalNodes = 0;
        var matchedNodes = 0;
        var truncated = false;
        const int MaxTraversal = 100_000;
        Traverse(root!, BuildPath(string.Empty, root!.Name), 0);

        var result = JsonSerializer.Serialize(
            new
            {
                input = new
                {
                    instanceId = request.InstanceId,
                    relativePath = request.RelativePath,
                    bytes = read.Content.Length,
                    sha256 = ComputeSha256(read.Content),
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

    private static async Task<AdditionModuleCommandResult> EditAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.payload_missing",
                ErrorMessage: "需要传入包含 instanceId、relativePath、expectedSha256 与 operations 的请求 JSON。");
        }

        EditPayload? request;
        try
        {
            request = JsonSerializer.Deserialize<EditPayload>(payload, InputJson);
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

        if (request.Operations is null || request.Operations.Count == 0)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.input_invalid",
                ErrorMessage: "需要提供至少一项修改操作。");
        }

        if (request.Operations.Count > MaxEditOperations)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.input_invalid",
                ErrorMessage: $"单次最多应用 {MaxEditOperations} 项修改操作。");
        }

        var expectedSha256 = request.ExpectedSha256?.Trim();
        if (string.IsNullOrEmpty(expectedSha256) ||
            expectedSha256.Length != 64 ||
            !expectedSha256.All(Uri.IsHexDigit))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.input_invalid",
                ErrorMessage: "必须提供读取时返回的 64 位十六进制 expectedSha256。");
        }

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

        var inputSha256 = ComputeSha256(read.Content);
        if (!string.Equals(inputSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.conflict",
                ErrorMessage: "文件在读取后已发生变化（SHA-256 不一致），已中止写入；请重新读取后再修改。");
        }

        if (!TryReadNbt(read.Content, out var root, out var parseError))
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.invalid_nbt",
                ErrorMessage: $"无法解析 NBT：{parseError}");
        }

        var applied = new List<object>(request.Operations.Count);
        foreach (var operation in request.Operations)
        {
            var op = operation?.Op?.Trim().ToLowerInvariant();
            if (op is not ("set" or "remove"))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "nbt_explorer.operation_invalid",
                    ErrorMessage: $"不支持的修改操作：{operation?.Op ?? "(null)"}；仅支持 set 与 remove。");
            }

            if (!TryParsePath(operation!.Path, out var segments, out var pathError))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: "nbt_explorer.path_invalid",
                    ErrorMessage: $"节点路径无效：{pathError}");
            }

            if (op == "remove")
            {
                if (!TryRemove(root!, segments, out var removeError))
                {
                    return new AdditionModuleCommandResult(
                        false,
                        ErrorCode: removeError.Code,
                        ErrorMessage: removeError.Message);
                }

                applied.Add(new { op = "remove", path = operation.Path!.Trim() });
                continue;
            }

            if (!TryParseValue(operation.Type, operation.Value, out var type, out var value, out var valueError))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: valueError.Code,
                    ErrorMessage: valueError.Message);
            }

            if (!TrySet(root!, segments, type, value!, out var setError))
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: setError.Code,
                    ErrorMessage: setError.Message);
            }

            applied.Add(new { op = "set", path = operation.Path!.Trim(), type = type.ToString() });
        }

        var compression = DetectCompression(read.Content);
        byte[] output;
        try
        {
            using var buffer = new MemoryStream();
            NbtFile.Write(buffer, root!, compression);
            output = buffer.ToArray();
        }
        catch (Exception exception) when (exception is NbtFormatException or InvalidDataException or IOException or NotSupportedException)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.write_encode_failed",
                ErrorMessage: $"无法序列化修改后的 NBT：{exception.Message}");
        }

        if (output.Length > MaxBytes)
        {
            return new AdditionModuleCommandResult(
                false,
                ErrorCode: "nbt_explorer.output_too_large",
                ErrorMessage: "修改后的 NBT 超出实例写入上限，未写入文件。");
        }

        var outputSha256 = ComputeSha256(output);
        var unchanged = output.AsSpan().SequenceEqual(read.Content);
        if (!unchanged)
        {
            var write = await context
                .WriteInstanceFileAsync(request.InstanceId, request.RelativePath, output, cancellationToken)
                .ConfigureAwait(false);
            if (!write.Success)
            {
                return new AdditionModuleCommandResult(
                    false,
                    ErrorCode: write.ErrorCode ?? "nbt_explorer.write_failed",
                    ErrorMessage: write.ErrorMessage ?? "写入实例文件失败。");
            }
        }

        return new AdditionModuleCommandResult(
            true,
            JsonSerializer.Serialize(
                new
                {
                    input = new
                    {
                        instanceId = request.InstanceId,
                        relativePath = request.RelativePath,
                        bytesBefore = read.Content.Length,
                        bytesAfter = output.Length,
                        sha256Before = inputSha256,
                        sha256 = outputSha256,
                    },
                    compression = compression.ToString().ToLowerInvariant(),
                    applied,
                    written = !unchanged,
                    unchanged,
                    note = "写入经宿主实例事务服务执行（并发锁、快照与恢复由实例事务边界负责）；未绕过实例引擎直接改写文件。",
                },
                EclJson.Default));
    }

    private static bool TryReadNbt(byte[] content, out NbtTag? root, out string error)
    {
        try
        {
            root = NbtFile.Read(
                new MemoryStream(content, writable: false),
                new NbtReadOptions
                {
                    MaxDepth = 64,
                    MaxArrayLength = 1_048_576,
                    MaxStringLength = 256 * 1024,
                    MaxBytes = MaxBytes,
                });
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is NbtFormatException or InvalidDataException or EndOfStreamException or IOException)
        {
            root = null;
            error = exception.Message;
            return false;
        }
    }

    private static NbtCompression DetectCompression(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
        {
            return NbtCompression.Gzip;
        }

        if (data.Length >= 2 && data[0] == 0x78 && data[1] is 0x01 or 0x5E or 0x9C or 0xDA)
        {
            return NbtCompression.Zlib;
        }

        return NbtCompression.None;
    }

    private static string ComputeSha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static bool TryParsePath(string? raw, out IReadOnlyList<PathSegment> segments, out string error)
    {
        segments = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "路径不能为空（根节点不可替换或删除）。";
            return false;
        }

        var trimmed = raw.Trim();
        var parsed = new List<PathSegment>();
        foreach (var part in trimmed.Split('/', StringSplitOptions.None))
        {
            if (part.Length == 0)
            {
                error = "路径包含空段。";
                return false;
            }

            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            if (bracket < 0)
            {
                if (part.Contains(']', StringComparison.Ordinal))
                {
                    error = $"路径段“{part}”包含未匹配的 ']'。";
                    return false;
                }

                parsed.Add(new PathSegment(part, null));
                continue;
            }

            var name = part[..bracket];
            if (name.Contains(']', StringComparison.Ordinal))
            {
                error = $"路径段“{part}”无效。";
                return false;
            }

            if (!part.EndsWith(']') ||
                part.IndexOf('[', bracket + 1) >= 0 ||
                !int.TryParse(
                    part[(bracket + 1)..^1],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var index) ||
                index < 0)
            {
                error = $"列表索引无效：{part}";
                return false;
            }

            parsed.Add(new PathSegment(name.Length == 0 ? null : name, index));
        }

        segments = parsed;
        return true;
    }

    private static NbtTag? ResolvePrefix(NbtTag root, IReadOnlyList<PathSegment> segments, int count)
    {
        NbtTag? current = root;
        for (var i = 0; i < count && current is not null; i++)
        {
            var segment = segments[i];
            if (!string.IsNullOrEmpty(segment.Name))
            {
                if (current.Type != NbtTagType.Compound)
                {
                    return null;
                }

                current = current.Child(segment.Name);
            }

            if (segment.Index is { } index)
            {
                if (current is null ||
                    current.Type != NbtTagType.List ||
                    index >= current.Children.Count)
                {
                    return null;
                }

                current = current.Children[index];
            }
        }

        return current;
    }

    private static bool TrySet(
        NbtTag root,
        IReadOnlyList<PathSegment> segments,
        NbtTagType type,
        object value,
        out (string Code, string Message) error)
    {
        error = default;
        var last = segments[^1];
        var parent = ResolvePrefix(root, segments, segments.Count - 1);
        if (parent is null)
        {
            error = ("nbt_explorer.path_not_found", "节点路径不存在；该版本不会自动创建中间节点。");
            return false;
        }

        if (last.Name is not null)
        {
            if (parent.Type != NbtTagType.Compound)
            {
                error = ("nbt_explorer.path_not_found", $"路径段“{last.Name}”的父节点不是复合标签。");
                return false;
            }

            if (last.Index is null)
            {
                var children = parent.Children.ToList();
                var existing = -1;
                for (var i = 0; i < children.Count; i++)
                {
                    if (string.Equals(children[i].Name, last.Name, StringComparison.Ordinal))
                    {
                        existing = i;
                        break;
                    }
                }

                var replacement = new NbtTag(type, last.Name, value);
                if (existing >= 0)
                {
                    children[existing] = replacement;
                    parent.ReplaceChildren(children);
                }
                else
                {
                    parent.Add(replacement);
                }

                return true;
            }

            parent = parent.Child(last.Name);
            if (parent is null)
            {
                error = ("nbt_explorer.path_not_found", $"节点路径不存在：{string.Join('/', segments.Select(FormatSegment))}");
                return false;
            }
        }

        if (parent.Type != NbtTagType.List)
        {
            error = ("nbt_explorer.path_not_found", "列表索引只能用于列表节点。");
            return false;
        }

        var index = last.Index!.Value;
        if (index >= parent.Children.Count)
        {
            error = ("nbt_explorer.path_not_found", $"列表索引越界：{index}（当前 {parent.Children.Count} 项）。");
            return false;
        }

        if (parent.ListType != type || parent.Children[index].Type != type)
        {
            error = (
                "nbt_explorer.type_mismatch",
                $"列表元素类型为 {parent.ListType}，不能用 {type} 写入。");
            return false;
        }

        // 列表元素顺序与类型固定：原地更新标量/字符串值。
        parent.Children[index].Value = value;
        return true;
    }

    private static bool TryRemove(
        NbtTag root,
        IReadOnlyList<PathSegment> segments,
        out (string Code, string Message) error)
    {
        error = default;
        var last = segments[^1];
        var parent = ResolvePrefix(root, segments, segments.Count - 1);
        if (parent is null)
        {
            error = ("nbt_explorer.path_not_found", "节点路径不存在。");
            return false;
        }

        if (last.Name is not null)
        {
            if (parent.Type != NbtTagType.Compound)
            {
                error = ("nbt_explorer.path_not_found", $"路径段“{last.Name}”的父节点不是复合标签。");
                return false;
            }

            NbtTag? child = null;
            if (last.Index is null)
            {
                child = parent.Child(last.Name);
                if (child is null)
                {
                    error = ("nbt_explorer.path_not_found", $"节点不存在：{last.Name}");
                    return false;
                }

                parent.Remove(child);
                return true;
            }

            parent = parent.Child(last.Name);
            if (parent is null)
            {
                error = ("nbt_explorer.path_not_found", $"节点不存在：{last.Name}");
                return false;
            }
        }

        if (parent.Type != NbtTagType.List)
        {
            error = ("nbt_explorer.path_not_found", "列表索引只能用于列表节点。");
            return false;
        }

        var index = last.Index!.Value;
        if (index >= parent.Children.Count)
        {
            error = ("nbt_explorer.path_not_found", $"列表索引越界：{index}（当前 {parent.Children.Count} 项）。");
            return false;
        }

        parent.RemoveAt(index);
        return true;
    }

    private static string FormatSegment(PathSegment segment) =>
        segment.Index is { } index ? $"{segment.Name}[{index}]" : segment.Name ?? string.Empty;

    private static bool TryParseValue(
        string? rawType,
        string? rawValue,
        out NbtTagType type,
        out object? value,
        out (string Code, string Message) error)
    {
        type = default;
        value = null;
        error = default;
        if (string.IsNullOrWhiteSpace(rawType) ||
            !Enum.TryParse(rawType.Trim(), ignoreCase: true, out type) ||
            type is not (NbtTagType.Byte or NbtTagType.Short or NbtTagType.Int or NbtTagType.Long
                or NbtTagType.Float or NbtTagType.Double or NbtTagType.String))
        {
            error = (
                "nbt_explorer.type_unsupported",
                $"不支持的写入类型：{rawType ?? "(null)"}；支持 Byte/Short/Int/Long/Float/Double/String。");
            return false;
        }

        var text = rawValue ?? string.Empty;
        var invariant = CultureInfo.InvariantCulture;
        switch (type)
        {
            case NbtTagType.Byte:
                if (!int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, invariant, out var byteValue) ||
                    byteValue is < -128 or > 255)
                {
                    error = ("nbt_explorer.value_invalid", $"Byte 值无效：{text}（允许 -128..255）。");
                    return false;
                }

                value = unchecked((byte)(byteValue < 0 ? byteValue + 256 : byteValue));
                return true;

            case NbtTagType.Short:
                if (!short.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, invariant, out var shortValue))
                {
                    error = ("nbt_explorer.value_invalid", $"Short 值无效：{text}");
                    return false;
                }

                value = shortValue;
                return true;

            case NbtTagType.Int:
                if (!int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, invariant, out var intValue))
                {
                    error = ("nbt_explorer.value_invalid", $"Int 值无效：{text}");
                    return false;
                }

                value = intValue;
                return true;

            case NbtTagType.Long:
                if (!long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, invariant, out var longValue))
                {
                    error = ("nbt_explorer.value_invalid", $"Long 值无效：{text}");
                    return false;
                }

                value = longValue;
                return true;

            case NbtTagType.Float:
                if (!float.TryParse(text.Trim(), NumberStyles.Float, invariant, out var floatValue) ||
                    !float.IsFinite(floatValue))
                {
                    error = ("nbt_explorer.value_invalid", $"Float 值无效：{text}");
                    return false;
                }

                value = floatValue;
                return true;

            case NbtTagType.Double:
                if (!double.TryParse(text.Trim(), NumberStyles.Float, invariant, out var doubleValue) ||
                    !double.IsFinite(doubleValue))
                {
                    error = ("nbt_explorer.value_invalid", $"Double 值无效：{text}");
                    return false;
                }

                value = doubleValue;
                return true;

            case NbtTagType.String:
                if (Encoding.UTF8.GetByteCount(text) > ushort.MaxValue)
                {
                    error = ("nbt_explorer.value_invalid", "字符串超过 65535 字节的 NBT 上限。");
                    return false;
                }

                value = text;
                return true;

            default:
                error = ("nbt_explorer.type_unsupported", $"不支持的写入类型：{rawType}");
                return false;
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

    private sealed record PathSegment(string? Name, int? Index);

    private sealed class InspectPayload
    {
        public string? InstanceId { get; init; }

        public string? RelativePath { get; init; }

        public string? Search { get; init; }

        public int? MaxNodes { get; init; }
    }

    private sealed class EditPayload
    {
        public string? InstanceId { get; init; }

        public string? RelativePath { get; init; }

        public string? ExpectedSha256 { get; init; }

        public List<EditOperationDto?>? Operations { get; init; }
    }

    private sealed class EditOperationDto
    {
        public string? Op { get; init; }

        public string? Path { get; init; }

        public string? Type { get; init; }

        public string? Value { get; init; }
    }
}
