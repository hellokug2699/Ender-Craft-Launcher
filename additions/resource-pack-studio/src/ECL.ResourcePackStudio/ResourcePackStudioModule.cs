// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.ResourcePackStudio;

/// <summary>
/// 隔离的 Resource Pack Studio 扩展模块（ADR 0058 / ADR 0060）：
/// 1. 经 Core 受控 ArchiveRead 网关安全浏览 ZIP 资源包，不在扩展内重复实现 ZIP 炸弹安全规则（ADR 0058 §7）；
/// 2. 区分 Full / Partial / RawOnly / Unsupported / Invalid，对非标准目录结构保留原始文件浏览（ADR 0058 §3/§10）；
/// 3. 从 blockstates/*.json 动态发现状态属性与取值，绝不硬编码红石等方块状态表（ADR 0058 §4）；
/// 4. 按需解析模型继承链（防循环与深度上限 32）、.png.mcmeta 动画帧与缺失引用诊断，并支持 ADR 0060 A+B 只读视觉资源导出。
/// </summary>
public sealed class ResourcePackStudioModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int MaxInheritanceDepth = 32;
    private const int MaxEntryReadBytes = 256 * 1024;
    private const int MaxInlineImageBytes = 128 * 1024;

    private string? _lastPreviewImageUri;
    private string _lastPreviewTitle = "资源包预览";

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "resource_pack.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "pack.import" => await ImportPackAsync(context, cancellationToken).ConfigureAwait(false),
            "pack.open" => await OpenPackAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.list" => await ListEntriesAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.read-entry" => await ReadEntryPreviewAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.inspect-model" => await InspectModelAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.inspect-blockstate" => await InspectBlockStateAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.inspect-animation" => await InspectAnimationAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.diagnostics" => await DiagnosePackAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiDocument(),
            _ => throw new InvalidOperationException($"未知的 Resource Pack Studio 命令：{command}"),
        };
    }

    private static async Task<string> ImportPackAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var imported = await context.ImportUserFileAsync(
            new AdditionFileImportRequest("选择资源包 ZIP 归档", ["zip"], 16 * 1024 * 1024),
            cancellationToken).ConfigureAwait(false);
        if (!imported.Success || string.IsNullOrWhiteSpace(imported.PayloadJson))
        {
            throw new InvalidOperationException($"{imported.ErrorCode ?? "resource_pack.import_failed"}: {imported.ErrorMessage ?? "导入资源包失败。"}");
        }

        return imported.PayloadJson;
    }

    private static async Task<string> OpenPackAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackSourceRequest>(payload);
        var entries = await ListArchiveEntriesAsync(request, context, cancellationToken).ConfigureAwait(false);
        var hasMcMeta = entries.Any(item => string.Equals(item.RelativePath, "pack.mcmeta", StringComparison.OrdinalIgnoreCase));

        int? packFormat = null;
        string? description = null;
        var inferredMinecraftVersion = "unknown";
        var warnings = new List<string>();
        var parseStatus = "RawOnly";

        if (hasMcMeta)
        {
            var metaBytes = await ReadFullEntryAsync(request, "pack.mcmeta", context, cancellationToken).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(metaBytes);
                if (doc.RootElement.TryGetProperty("pack", out var packObj) && packObj.ValueKind == JsonValueKind.Object)
                {
                    if (packObj.TryGetProperty("pack_format", out var fmt) && fmt.ValueKind == JsonValueKind.Number)
                    {
                        packFormat = fmt.GetInt32();
                        inferredMinecraftVersion = InferMinecraftVersionFromPackFormat(packFormat.Value);
                    }

                    if (packObj.TryGetProperty("description", out var desc))
                    {
                        description = desc.ValueKind == JsonValueKind.String ? desc.GetString() : desc.GetRawText();
                    }

                    parseStatus = "Full";
                }
                else
                {
                    parseStatus = "Partial";
                    warnings.Add("pack.mcmeta 缺少标准 pack 对象，按部分解析处理。");
                }
            }
            catch (JsonException)
            {
                parseStatus = "Invalid";
                warnings.Add("pack.mcmeta JSON 语法无效；仍可浏览其他原始文件。");
            }
        }
        else
        {
            warnings.Add("未找到标准 pack.mcmeta；按非标准目录结构保留原始资源浏览（RawOnly）。");
        }

        var namespaces = entries
            .Select(item => item.RelativePath)
            .Where(path => path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            .Select(path => path.Split('/'))
            .Where(parts => parts.Length >= 3)
            .Select(parts => parts[1])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(ns => ns, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var textureCount = entries.Count(e => e.RelativePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        var modelCount = entries.Count(e => e.RelativePath.Contains("/models/", StringComparison.OrdinalIgnoreCase) && e.RelativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        var blockStateCount = entries.Count(e => e.RelativePath.Contains("/blockstates/", StringComparison.OrdinalIgnoreCase) && e.RelativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        var animationCount = entries.Count(e => e.RelativePath.EndsWith(".png.mcmeta", StringComparison.OrdinalIgnoreCase));

        return JsonSerializer.Serialize(new
        {
            parseStatus,
            packFormat,
            inferredMinecraftVersion,
            versionInferenceNote = "目标版本由 pack_format 推断，存在跨次版本差异，仅供参考（ADR 0058 §9）。",
            description,
            totalEntries = entries.Count,
            namespaces,
            counts = new
            {
                textures = textureCount,
                models = modelCount,
                blockStates = blockStateCount,
                animations = animationCount,
            },
            warnings,
        }, EclJson.Default);
    }

    private static async Task<string> ListEntriesAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackListRequest>(payload);
        var entries = await ListArchiveEntriesAsync(request, context, cancellationToken).ConfigureAwait(false);
        IEnumerable<ArchiveEntryDto> query = entries;
        if (!string.IsNullOrWhiteSpace(request.Prefix))
        {
            var prefix = request.Prefix.Trim().TrimStart('/');
            query = query.Where(e => e.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var s = request.Search.Trim();
            query = query.Where(e => e.RelativePath.Contains(s, StringComparison.OrdinalIgnoreCase));
        }

        var max = request.Limit is > 0 and <= 500 ? request.Limit : 200;
        var filtered = query.Take(max).ToArray();
        return JsonSerializer.Serialize(new
        {
            totalMatched = query.Count(),
            truncated = query.Count() > filtered.Length,
            entries = filtered,
        }, EclJson.Default);
    }

    private async Task<string> ReadEntryPreviewAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackEntryRequest>(payload);
        var bytes = await ReadFullEntryAsync(request, request.EntryPath, context, cancellationToken).ConfigureAwait(false);
        var ext = Path.GetExtension(request.EntryPath).ToLowerInvariant();
        if (ext == ".png")
        {
            var (w, h) = TryReadPngDimensions(bytes);
            string? dataUri = bytes.Length <= MaxInlineImageBytes
                ? $"data:image/png;base64,{Convert.ToBase64String(bytes)}"
                : null;
            if (dataUri is not null)
            {
                _lastPreviewImageUri = dataUri;
                _lastPreviewTitle = request.EntryPath;
            }

            return JsonSerializer.Serialize(new
            {
                entryPath = request.EntryPath,
                kind = "image",
                sizeBytes = bytes.Length,
                width = w,
                height = h,
                imageSource = dataUri,
                truncatedForInline = dataUri is null,
                nativeUiDocument = dataUri is null
                    ? null
                    : new
                    {
                        type = "page",
                        apiVersion = "1.2.0",
                        title = request.EntryPath,
                        children = new object[]
                        {
                            new
                            {
                                type = "image",
                                id = "texture-image",
                                source = dataUri,
                                alt = $"{request.EntryPath} ({w}×{h})",
                                fit = "contain",
                            },
                        },
                    },
            }, EclJson.Default);
        }

        var text = Encoding.UTF8.GetString(bytes);
        return JsonSerializer.Serialize(new
        {
            entryPath = request.EntryPath,
            kind = ext is ".json" or ".mcmeta" ? "json" : "text",
            sizeBytes = bytes.Length,
            content = text.Length <= 64 * 1024 ? text : text[..(64 * 1024)],
            truncated = text.Length > 64 * 1024,
        }, EclJson.Default);
    }

    private static async Task<string> InspectModelAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackEntryRequest>(payload);
        var entries = await ListArchiveEntriesAsync(request, context, cancellationToken).ConfigureAwait(false);
        var entrySet = entries.Select(e => e.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var chain = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textures = new Dictionary<string, string>(StringComparer.Ordinal);
        var missingTextures = new List<string>();
        var warnings = new List<string>();
        var elementCount = 0;
        var currentPath = request.EntryPath;
        var status = "Full";

        for (var depth = 0; depth < MaxInheritanceDepth; depth++)
        {
            if (!visited.Add(currentPath))
            {
                status = "Invalid";
                warnings.Add($"model.inheritance_cycle: 检测到模型继承循环 {currentPath}。");
                break;
            }

            chain.Add(currentPath);
            if (!entrySet.Contains(currentPath))
            {
                status = depth == 0 ? "Invalid" : "Partial";
                warnings.Add($"model.parent_external_or_missing: 父模型 {currentPath} 不在当前资源包中（可能属于原版基准资源缓存）。");
                break;
            }

            var bytes = await ReadFullEntryAsync(request, currentPath, context, cancellationToken).ConfigureAwait(false);
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(bytes);
            }
            catch (JsonException)
            {
                status = "Invalid";
                warnings.Add($"model.invalid_json: {currentPath} JSON 无效。");
                break;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("textures", out var texObj) && texObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in texObj.EnumerateObject())
                    {
                        if (!textures.ContainsKey(prop.Name) && prop.Value.ValueKind == JsonValueKind.String)
                        {
                            textures[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        }
                    }
                }

                if (elementCount == 0 && root.TryGetProperty("elements", out var elArr) && elArr.ValueKind == JsonValueKind.Array)
                {
                    elementCount = elArr.GetArrayLength();
                }

                if (root.TryGetProperty("parent", out var parentProp) && parentProp.ValueKind == JsonValueKind.String)
                {
                    var parentId = parentProp.GetString();
                    if (string.IsNullOrWhiteSpace(parentId) || parentId.StartsWith("builtin/", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    currentPath = ResolveResourcePath(parentId, "models", ".json");
                    if (depth == MaxInheritanceDepth - 1)
                    {
                        status = "Partial";
                        warnings.Add($"model.inheritance_depth_exceeded: 继承深度超过 {MaxInheritanceDepth} 上限。");
                    }

                    continue;
                }

                break;
            }
        }

        // 解析材质变量引用并检查缺失（仅检查本包，原版命名空间标为外部基准）
        foreach (var (slot, rawValue) in textures)
        {
            var resolved = rawValue;
            for (var hop = 0; hop < 8 && resolved.StartsWith('#'); hop++)
            {
                var key = resolved[1..];
                if (!textures.TryGetValue(key, out var next))
                {
                    missingTextures.Add($"{slot} -> {resolved}（未定义材质变量）");
                    resolved = string.Empty;
                    break;
                }

                resolved = next;
            }

            if (!string.IsNullOrWhiteSpace(resolved))
            {
                var texPath = ResolveResourcePath(resolved, "textures", ".png");
                if (!entrySet.Contains(texPath))
                {
                    missingTextures.Add($"{slot} -> {texPath}（不在当前包，需原版基准或缺失）");
                }
            }
        }

        return JsonSerializer.Serialize(new
        {
            entryPath = request.EntryPath,
            parseStatus = status,
            inheritanceChain = chain,
            elementCount,
            textures,
            missingTextures,
            warnings,
            compositionExport = new
            {
                compatibleMode = "A+B",
                modelPath = request.EntryPath,
                resolvedTextureSlots = textures,
            },
        }, EclJson.Default);
    }

    /// <summary>
    /// ADR 0058 §4：完全从资源包 blockstates/*.json 动态发现状态属性、取值与模型映射，
    /// 绝不硬编码红石 power=0..15 或固定连接形态表。
    /// </summary>
    private static async Task<string> InspectBlockStateAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackEntryRequest>(payload);
        var bytes = await ReadFullEntryAsync(request, request.EntryPath, context, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;

        var discoveredProperties = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var variants = new List<object>();
        var multipartRules = new List<object>();

        if (root.TryGetProperty("variants", out var varObj) && varObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in varObj.EnumerateObject())
            {
                var key = prop.Name;
                if (!string.IsNullOrEmpty(key))
                {
                    foreach (var pair in key.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var eq = pair.IndexOf('=');
                        if (eq > 0 && eq < pair.Length - 1)
                        {
                            var name = pair[..eq].Trim();
                            var value = pair[(eq + 1)..].Trim();
                            if (!discoveredProperties.TryGetValue(name, out var values))
                            {
                                values = new HashSet<string>(StringComparer.Ordinal);
                                discoveredProperties[name] = values;
                            }

                            values.Add(value);
                        }
                    }
                }

                variants.Add(new
                {
                    selector = key,
                    models = ExtractModelTargets(prop.Value),
                });
            }
        }

        if (root.TryGetProperty("multipart", out var mpArr) && mpArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in mpArr.EnumerateArray())
            {
                if (part.TryGetProperty("when", out var whenObj))
                {
                    CollectWhenProperties(whenObj, discoveredProperties);
                }

                multipartRules.Add(new
                {
                    when = part.TryGetProperty("when", out var w) ? w.GetRawText() : "always",
                    apply = part.TryGetProperty("apply", out var a) ? ExtractModelTargets(a) : [],
                });
            }
        }

        var kind = variants.Count > 0
            ? "variants"
            : multipartRules.Count > 0
                ? "multipart"
                : "unsupported";

        return JsonSerializer.Serialize(new
        {
            entryPath = request.EntryPath,
            parseStatus = kind == "unsupported" ? "Unsupported" : "Full",
            kind,
            discoveredProperties = discoveredProperties.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.OrderBy(v => v, StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal),
            variantCount = variants.Count,
            multipartRuleCount = multipartRules.Count,
            variants = variants.Take(128).ToArray(),
            multipartRules = multipartRules.Take(128).ToArray(),
            simulationNotice = "状态预览仅展示资源定义声明的视觉映射，不执行红石信号传播或游戏逻辑模拟（ADR 0058 §2/§4）。",
        }, EclJson.Default);
    }

    private static async Task<string> InspectAnimationAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackEntryRequest>(payload);
        var mcmetaPath = request.EntryPath.EndsWith(".mcmeta", StringComparison.OrdinalIgnoreCase)
            ? request.EntryPath
            : $"{request.EntryPath}.mcmeta";
        var texturePath = mcmetaPath[..^7];

        var metaBytes = await ReadFullEntryAsync(request, mcmetaPath, context, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(metaBytes);
        var anim = doc.RootElement.TryGetProperty("animation", out var aObj) && aObj.ValueKind == JsonValueKind.Object
            ? aObj
            : default;

        var frametime = anim.ValueKind == JsonValueKind.Object && anim.TryGetProperty("frametime", out var ft) && ft.ValueKind == JsonValueKind.Number
            ? ft.GetInt32()
            : 1;
        var interpolate = anim.ValueKind == JsonValueKind.Object && anim.TryGetProperty("interpolate", out var interp) && interp.ValueKind == JsonValueKind.True;
        var explicitFrameCount = anim.ValueKind == JsonValueKind.Object && anim.TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.Array
            ? frames.GetArrayLength()
            : 0;

        int? texW = null;
        int? texH = null;
        int? inferredFrames = null;
        var texRead = await context.ExecuteArchiveOperationAsync(
            new AdditionArchiveRequest("read", request.SourceScope, request.InstanceId, request.RelativePath, texturePath, 0, 64),
            cancellationToken).ConfigureAwait(false);
        if (texRead.Success && texRead.Content is { Length: >= 24 })
        {
            var (w, h) = TryReadPngDimensions(texRead.Content);
            texW = w;
            texH = h;
            if (w > 0 && h >= w)
            {
                inferredFrames = h / w;
            }
        }

        return JsonSerializer.Serialize(new
        {
            mcmetaPath,
            texturePath,
            frametimeTicks = frametime,
            interpolate,
            explicitFrameCount,
            textureWidth = texW,
            textureHeight = texH,
            inferredFrameCount = inferredFrames,
        }, EclJson.Default);
    }

    private static async Task<string> DiagnosePackAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<PackSourceRequest>(payload);
        var entries = await ListArchiveEntriesAsync(request, context, cancellationToken).ConfigureAwait(false);
        var entrySet = entries.Select(e => e.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orphanAnimations = entries
            .Where(e => e.RelativePath.EndsWith(".png.mcmeta", StringComparison.OrdinalIgnoreCase))
            .Where(e => !entrySet.Contains(e.RelativePath[..^7]))
            .Select(e => e.RelativePath)
            .ToArray();

        var customEntries = entries
            .Where(e => !e.RelativePath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(e.RelativePath, "pack.mcmeta", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(e.RelativePath, "pack.png", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.RelativePath)
            .Take(50)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            totalEntries = entries.Count,
            hasPackMcMeta = entrySet.Contains("pack.mcmeta"),
            orphanAnimationMetadata = orphanAnimations,
            nonStandardEntriesSample = customEntries,
            nonStandardNote = "非标准目录结构不等于损坏，所有原始条目均可在受控安全边界内继续查看（ADR 0058 §3/§10）。",
        }, EclJson.Default);
    }

    private string BuildNativeUiDocument()
    {
        var children = new List<object>
        {
            new
            {
                type = "text",
                id = "rp-note",
                text = "Resource Pack Studio 经由宿主安全归档网关按需解析材质、模型继承、动画与动态方块状态变体，不模拟 Minecraft 世界逻辑。",
            },
        };
        if (!string.IsNullOrWhiteSpace(_lastPreviewImageUri))
        {
            children.Add(new
            {
                type = "image",
                id = "rp-last-texture",
                source = _lastPreviewImageUri,
                alt = _lastPreviewTitle,
                fit = "contain",
            });
        }

        return JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "资源包工作室（Resource Pack Studio）",
            children,
        }, EclJson.Default);
    }

    private static async Task<IReadOnlyList<ArchiveEntryDto>> ListArchiveEntriesAsync(
        PackSourceRequest request,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var list = await context.ExecuteArchiveOperationAsync(
            new AdditionArchiveRequest("list", request.SourceScope, request.InstanceId, request.RelativePath),
            cancellationToken).ConfigureAwait(false);
        if (!list.Success || string.IsNullOrWhiteSpace(list.PayloadJson))
        {
            throw new InvalidOperationException($"{list.ErrorCode ?? "resource_pack.archive_denied"}: {list.ErrorMessage ?? "归档安全列举失败。"}");
        }

        using var doc = JsonDocument.Parse(list.PayloadJson);
        var items = new List<ArchiveEntryDto>();
        foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
        {
            items.Add(new ArchiveEntryDto(
                item.GetProperty("name").GetString() ?? string.Empty,
                item.GetProperty("relativePath").GetString() ?? string.Empty,
                item.GetProperty("isDirectory").GetBoolean(),
                item.GetProperty("size").GetInt64()));
        }

        return items;
    }

    private static async Task<byte[]> ReadFullEntryAsync(
        PackSourceRequest request,
        string entryPath,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        long offset = 0;
        while (true)
        {
            var chunk = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", request.SourceScope, request.InstanceId, request.RelativePath, entryPath, offset, MaxEntryReadBytes),
                cancellationToken).ConfigureAwait(false);
            if (!chunk.Success || chunk.Content is null)
            {
                throw new InvalidOperationException($"{chunk.ErrorCode ?? "resource_pack.entry_read_failed"}: {chunk.ErrorMessage ?? "无法读取归档条目。"}");
            }

            ms.Write(chunk.Content, 0, chunk.Content.Length);
            offset += chunk.Content.Length;
            var hasMore = false;
            if (!string.IsNullOrWhiteSpace(chunk.PayloadJson))
            {
                using var meta = JsonDocument.Parse(chunk.PayloadJson);
                hasMore = meta.RootElement.TryGetProperty("hasMore", out var hm) && hm.GetBoolean();
            }

            if (!hasMore || chunk.Content.Length == 0 || ms.Length >= 4 * 1024 * 1024)
            {
                break;
            }
        }

        return ms.ToArray();
    }

    private static void CollectWhenProperties(JsonElement element, Dictionary<string, HashSet<string>> properties)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name is "OR" or "AND" && prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in prop.Value.EnumerateArray())
                {
                    CollectWhenProperties(child, properties);
                }

                continue;
            }

            var rawValue = prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString() ?? string.Empty
                : prop.Value.GetRawText();
            foreach (var part in rawValue.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!properties.TryGetValue(prop.Name, out var values))
                {
                    values = new HashSet<string>(StringComparer.Ordinal);
                    properties[prop.Name] = values;
                }

                values.Add(part.Trim());
            }
        }
    }

    private static IReadOnlyList<string> ExtractModelTargets(JsonElement element)
    {
        var targets = new List<string>();
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("model", out var single) && single.ValueKind == JsonValueKind.String)
        {
            targets.Add(single.GetString() ?? string.Empty);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                {
                    targets.Add(m.GetString() ?? string.Empty);
                }
            }
        }

        return targets;
    }

    private static string ResolveResourcePath(string resourceId, string category, string suffix)
    {
        var clean = resourceId.Trim();
        var colon = clean.IndexOf(':');
        var ns = colon > 0 ? clean[..colon] : "minecraft";
        var path = colon > 0 ? clean[(colon + 1)..] : clean;
        return $"assets/{ns}/{category}/{path}{suffix}";
    }

    private static (int Width, int Height) TryReadPngDimensions(byte[] bytes)
    {
        if (bytes.Length >= 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
        }

        return (0, 0);
    }

    private static string InferMinecraftVersionFromPackFormat(int packFormat) =>
        packFormat switch
        {
            <= 3 => "1.12.2 或更早",
            4 => "1.13–1.14.4",
            5 => "1.15–1.16.1",
            6 => "1.16.2–1.16.5",
            7 => "1.17–1.17.1",
            8 => "1.18–1.18.2",
            9 => "1.19–1.19.2",
            12 or 13 => "1.19.3–1.19.4",
            15 => "1.20–1.20.1",
            18 => "1.20.2",
            22 => "1.20.3–1.20.4",
            32 => "1.20.5–1.20.6",
            34 => "1.21–1.21.1",
            42 => "1.21.2–1.21.3",
            46 => "1.21.4",
            >= 55 => "1.21.5+",
            _ => $"pack_format={packFormat}（未精确匹配）",
        };

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("resource_pack.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("resource_pack.payload_invalid: 命令参数无效。");
    }

    private record PackSourceRequest(string SourceScope, string RelativePath, string? InstanceId = null);

    private sealed record PackListRequest(
        string SourceScope,
        string RelativePath,
        string? InstanceId = null,
        string? Prefix = null,
        string? Search = null,
        int Limit = 200) : PackSourceRequest(SourceScope, RelativePath, InstanceId);

    private sealed record PackEntryRequest(
        string SourceScope,
        string RelativePath,
        string EntryPath,
        string? InstanceId = null) : PackSourceRequest(SourceScope, RelativePath, InstanceId);

    private sealed record ArchiveEntryDto(string Name, string RelativePath, bool IsDirectory, long Size);
}
