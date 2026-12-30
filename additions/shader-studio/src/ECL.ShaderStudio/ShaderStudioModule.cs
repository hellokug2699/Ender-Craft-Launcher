// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecl.Additions;
using Ecl.Core.Graphics;
using Ecl.Core.Json;

namespace Ecl.ShaderStudio;

/// <summary>
/// 隔离的 Shader Studio 扩展模块（ADR 0059 / ADR 0060）：
/// 提供安全的光影包归档浏览、有界 GLSL 静态分析（include 环检测、pass/uniform/buffer 提取与加载器兼容推断）、
/// 统一免费交付的官方标准自然场景与高级原版群系场景、确定性时间光照/相机基线重置，以及 C / A+C / A+B+C 组合契约校验。
/// </summary>
public sealed partial class ShaderStudioModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string StudioVersion = "1.0.0";
    private const int MaxGlslFilesToScan = 64;
    private const int MaxIncludeDepth = 8;

    private static readonly OfficialScenePreset[] OfficialScenes =
    [
        new("standard-natural", "官方标准自然场景", "Standard", "包含河流、草地、森林与山地的统一对比参考地形。", ["river", "meadow", "forest", "mountains"], 45, 22, 18),
        new("biome-snowy-taiga", "高级场景：积雪针叶林", "Advanced", "测试冷色调高反光雪地、霜雾与冷暖光源对比。", ["snow", "taiga", "ice"], 35, 18, 16),
        new("biome-desert", "高级场景：沙漠神殿与沙丘", "Advanced", "测试强日照高光、沙尘大气散射与暖色阴影。", ["desert", "sandstone", "oasis"], 50, 20, 17),
        new("biome-lush-caves", "高级场景：繁茂洞穴", "Advanced", "测试低环境光、发光浆果/水体次表面与点光源衰减。", ["cave", "glow_berries", "water"], 25, 12, 14),
        new("biome-jungle", "高级场景：热带丛林", "Advanced", "测试浓密树冠体积光、半透明树叶透光与湿润反射。", ["jungle", "canopy", "vines"], 40, 24, 19),
    ];

    private static readonly LightingPreset[] LightingPresets =
    [
        new("sunrise", "日出", 23000, 12.0, "#F97316", "#FDE68A"),
        new("day", "正午", 6000, 78.0, "#38BDF8", "#FFFFFF"),
        new("sunset", "日落", 12500, 14.0, "#EA580C", "#FDBA74"),
        new("night", "夜晚", 18000, -45.0, "#1E293B", "#93C5FD"),
    ];

    private PreviewState _previewState = new("standard-natural", "day", 45, 22, 18, "C");

    [GeneratedRegex(@"^\s*#include\s+""([^""]+)""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex IncludeRegex();

    [GeneratedRegex(@"\buniform\s+\w+\s+(\w+)\s*;", RegexOptions.CultureInvariant)]
    private static partial Regex UniformRegex();

    [GeneratedRegex(@"\b(colortex\d+|depthtex\d+|shadowtex\d+|gcolor|gdepth|gnormal|composite\d*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex BufferRegex();

    [GeneratedRegex(@"^\s*#version\s+(\d+)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex GlslVersionRegex();

    [GeneratedRegex(@"^\s*(//\s*)?#define\s+([A-Z][A-Z0-9_]{1,63})(?:[ \t]+([^\r\n/]+))?(?:\s*//\s*\[([^\]]+)\])?", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex GlslDefineOptionRegex();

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
            var code = sep > 0 ? exception.Message[..sep] : "shader_studio.error";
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
            "status" => JsonSerializer.Serialize(new
            {
                additionId = context.Id.Value,
                studioVersion = StudioVersion,
                allOfficialScenesFree = true,
                officialSceneCount = OfficialScenes.Length,
                lightingPresetCount = LightingPresets.Length,
                supportedCompositionModes = new[] { "C", "A+C", "A+B+C" },
                rejectedCompositionModes = new[] { "B+C" },
                currentPreview = _previewState,
            }, EclJson.Default),
            "scenes.list" => JsonSerializer.Serialize(new
            {
                allOfficialScenesFree = true,
                scenes = OfficialScenes,
                lightingPresets = LightingPresets,
            }, EclJson.Default),
            "pack.inspect" => await InspectPackAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "pack.options" => await InspectPackOptionsAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "shader.analyze" => AnalyzeInlineGlsl(payload),
            "preview.render" => RenderPreview(payload),
            "render.probe" => ProbeGraphicsBackends(payload),
            "composition.check" => CheckComposition(payload),
            "native-ui" => BuildNativeUiJson(),
            _ => throw new InvalidOperationException($"shader_studio.unknown_command: 未知的 Shader Studio 命令：{command}"),
        };
    }

    private async Task<string> InspectPackAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<InspectPackRequest>(payload);
        var scope = string.IsNullOrWhiteSpace(req.ArchiveScope) ? "instance" : req.ArchiveScope.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(req.ArchiveRelativePath))
        {
            throw new InvalidOperationException("shader_studio.path_missing: 必须提供光影包归档相对路径。");
        }

        var listing = await context.ExecuteArchiveOperationAsync(
            new AdditionArchiveRequest("list", scope, req.InstanceId, req.ArchiveRelativePath.Trim()),
            cancellationToken).ConfigureAwait(false);
        if (!listing.Success || string.IsNullOrWhiteSpace(listing.PayloadJson))
        {
            throw new InvalidOperationException($"{listing.ErrorCode ?? "shader_studio.archive_unreadable"}: {listing.ErrorMessage ?? "无法读取光影包归档。"}");
        }

        var allPaths = new List<string>();
        using (var doc = JsonDocument.Parse(listing.PayloadJson))
        {
            foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
            {
                var isDir = item.GetProperty("isDirectory").GetBoolean();
                var relPath = item.GetProperty("relativePath").GetString() ?? string.Empty;
                if (!isDir && !string.IsNullOrWhiteSpace(relPath))
                {
                    allPaths.Add(relPath);
                }
            }
        }

        var shaderFiles = allPaths
            .Where(IsShaderSourcePath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(MaxGlslFilesToScan)
            .ToArray();

        var propertiesPath = allPaths.FirstOrDefault(p => p.EndsWith("shaders.properties", StringComparison.OrdinalIgnoreCase));
        var hasShadersProperties = propertiesPath is not null;
        string? propertiesText = null;
        if (propertiesPath is not null)
        {
            var propRead = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", scope, req.InstanceId, req.ArchiveRelativePath.Trim(), propertiesPath, 0, 131072),
                cancellationToken).ConfigureAwait(false);
            if (propRead.Success && propRead.Content is { Length: > 0 })
            {
                propertiesText = Encoding.UTF8.GetString(propRead.Content);
            }
        }

        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entryPath in shaderFiles.Take(24))
        {
            var read = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("read", scope, req.InstanceId, req.ArchiveRelativePath.Trim(), entryPath, 0, 262144),
                cancellationToken).ConfigureAwait(false);
            if (read.Success && read.Content is { Length: > 0 })
            {
                sources[entryPath.Replace('\\', '/')] = Encoding.UTF8.GetString(read.Content);
            }
        }

        var analysis = AnalyzeGlslFiles(sources, hasShadersProperties);
        var propertiesSummary = ParseShadersProperties(propertiesText);
        var configurableOptions = ExtractConfigurableDefines(sources, propertiesSummary.Sliders);
        var compatibilityMatrix = BuildCompatibilityMatrix(analysis, propertiesSummary);
        return JsonSerializer.Serialize(new
        {
            archiveRelativePath = req.ArchiveRelativePath.Trim(),
            totalEntries = allPaths.Count,
            shaderFileCount = shaderFiles.Length,
            hasShadersProperties,
            properties = propertiesSummary,
            configurableOptions,
            compatibilityMatrix,
            analysis,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> InspectPackOptionsAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<InspectOptionsRequest>(payload);
        string? propertiesText = req.ShadersPropertiesText;
        var sources = req.Files is { Count: > 0 }
            ? new Dictionary<string, string>(req.Files, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(req.ArchiveRelativePath))
        {
            var scope = string.IsNullOrWhiteSpace(req.ArchiveScope) ? "instance" : req.ArchiveScope.Trim().ToLowerInvariant();
            var listing = await context.ExecuteArchiveOperationAsync(
                new AdditionArchiveRequest("list", scope, req.InstanceId, req.ArchiveRelativePath.Trim()),
                cancellationToken).ConfigureAwait(false);
            if (!listing.Success || string.IsNullOrWhiteSpace(listing.PayloadJson))
            {
                throw new InvalidOperationException($"{listing.ErrorCode ?? "shader_studio.archive_unreadable"}: {listing.ErrorMessage ?? "无法读取光影包归档。"}");
            }

            var allPaths = new List<string>();
            using (var doc = JsonDocument.Parse(listing.PayloadJson))
            {
                foreach (var item in doc.RootElement.GetProperty("entries").EnumerateArray())
                {
                    if (!item.GetProperty("isDirectory").GetBoolean())
                    {
                        var relPath = item.GetProperty("relativePath").GetString();
                        if (!string.IsNullOrWhiteSpace(relPath))
                        {
                            allPaths.Add(relPath);
                        }
                    }
                }
            }

            var propPath = allPaths.FirstOrDefault(p => p.EndsWith("shaders.properties", StringComparison.OrdinalIgnoreCase));
            if (propPath is not null)
            {
                var propRead = await context.ExecuteArchiveOperationAsync(
                    new AdditionArchiveRequest("read", scope, req.InstanceId, req.ArchiveRelativePath.Trim(), propPath, 0, 131072),
                    cancellationToken).ConfigureAwait(false);
                if (propRead.Success && propRead.Content is { Length: > 0 })
                {
                    propertiesText = Encoding.UTF8.GetString(propRead.Content);
                }
            }

            foreach (var entryPath in allPaths.Where(IsShaderSourcePath).Take(24))
            {
                var read = await context.ExecuteArchiveOperationAsync(
                    new AdditionArchiveRequest("read", scope, req.InstanceId, req.ArchiveRelativePath.Trim(), entryPath, 0, 131072),
                    cancellationToken).ConfigureAwait(false);
                if (read.Success && read.Content is { Length: > 0 })
                {
                    sources[entryPath.Replace('\\', '/')] = Encoding.UTF8.GetString(read.Content);
                }
            }
        }
        else if (sources.Count == 0 && string.IsNullOrWhiteSpace(propertiesText))
        {
            propertiesText = "profile.LOW=SHADOW_MAP_RESOLUTION=1024 !VOLUMETRIC_CLOUDS\nprofile.HIGH=SHADOW_MAP_RESOLUTION=2048 VOLUMETRIC_CLOUDS\nsliders=SHADOW_MAP_RESOLUTION\nclouds=fancy\noldLighting=false\niris.features.optional=SEPARATE_HARDWARE_SAMPLERS";
            sources["shaders/lib/settings.glsl"] = "#define SHADOW_MAP_RESOLUTION 2048 // [512 1024 2048 4096]\n//#define VOLUMETRIC_CLOUDS\n#define BLOOM";
        }

        var properties = ParseShadersProperties(propertiesText);
        var options = ExtractConfigurableDefines(sources, properties.Sliders);
        var analysis = AnalyzeGlslFiles(sources, !string.IsNullOrWhiteSpace(propertiesText));
        var compatibilityMatrix = BuildCompatibilityMatrix(analysis, properties);

        return JsonSerializer.Serialize(new
        {
            properties,
            optionCount = options.Count,
            configurableOptions = options,
            compatibilityMatrix,
        }, EclJson.Default);
    }

    private string AnalyzeInlineGlsl(string? payload)
    {
        var req = ParsePayload<AnalyzeGlslRequest>(payload);
        var files = req.Files is { Count: > 0 }
            ? new Dictionary<string, string>(req.Files, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["shaders/gbuffers_terrain.fsh"] = "#version 150\n#include \"common.glsl\"\nuniform float worldTime;\nuniform vec3 sunPosition;\nvoid main() { /* colortex0 */ }",
                ["shaders/common.glsl"] = "// shared helper\nuniform float rainStrength;",
            };

        var analysis = AnalyzeGlslFiles(files, req.HasShadersProperties);
        return JsonSerializer.Serialize(new { analysis }, EclJson.Default);
    }

    private string RenderPreview(string? payload)
    {
        var req = ParsePayload<RenderPreviewRequest>(payload);
        var scene = OfficialScenes.FirstOrDefault(s => string.Equals(s.SceneId, req.SceneId?.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? OfficialScenes[0];
        var lighting = LightingPresets.FirstOrDefault(l => string.Equals(l.LightingId, req.LightingId?.Trim(), StringComparison.OrdinalIgnoreCase))
                       ?? LightingPresets[1];

        var yaw = req.ResetToBaseline ? scene.DefaultYaw : (req.Yaw ?? scene.DefaultYaw);
        var pitch = req.ResetToBaseline ? scene.DefaultPitch : Math.Clamp(req.Pitch ?? scene.DefaultPitch, -85, 85);
        var distance = req.ResetToBaseline ? scene.DefaultDistance : Math.Clamp(req.Distance ?? scene.DefaultDistance, 4, 80);
        var mode = NormalizeCompositionMode(req.CompositionMode);

        _previewState = new PreviewState(scene.SceneId, lighting.LightingId, yaw, pitch, distance, mode);

        return JsonSerializer.Serialize(new
        {
            scene,
            lighting,
            camera = new { yaw, pitch, distance, resetToBaseline = req.ResetToBaseline },
            compositionMode = mode,
            renderBackendDecoupled = true,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private static string ProbeGraphicsBackends(string? payload)
    {
        var req = ParsePayload<RenderProbeRequest>(payload);
        var report = req.Refresh ? GraphicsCapabilityProbe.ProbeFresh() : GraphicsCapabilityProbe.ProbeCached();
        var pref = GraphicsBackendSelector.ParsePreference(req.PreferredBackend);
        var shaderSelection = GraphicsBackendSelector.Select(report, GraphicsWorkloadKind.ShaderPreview, pref);
        var generalSelection = GraphicsBackendSelector.Select(report, GraphicsWorkloadKind.General3D, pref);
        return JsonSerializer.Serialize(new
        {
            report,
            shaderPreviewSelection = shaderSelection,
            general3DSelection = generalSelection,
        }, EclJson.Default);
    }

    private static string CheckComposition(string? payload)
    {
        var req = ParsePayload<CompositionCheckRequest>(payload);
        var raw = (req.Mode ?? "C").Trim().ToUpperInvariant();
        if (raw is "B+C" or "RESOURCEPACKWITHSHADER")
        {
            throw new InvalidOperationException("shader_studio.bc_unsupported: B+C（Resource Pack + Shader）缺少场景主体，ADR 0060 仅支持独立 C、A+C 与 A+B+C。");
        }

        var normalized = NormalizeCompositionMode(raw);
        return JsonSerializer.Serialize(new
        {
            mode = normalized,
            supported = true,
            fallbackMode = normalized == "C" ? null : "C",
            participants = normalized switch
            {
                "A+C" => new[] { "ecl.schematic-preview", "ecl.shader-studio" },
                "A+B+C" => new[] { "ecl.schematic-preview", "ecl.resource-pack-studio", "ecl.shader-studio" },
                _ => new[] { "ecl.shader-studio" },
            },
        }, EclJson.Default);
    }

    private static GlslStaticAnalysis AnalyzeGlslFiles(Dictionary<string, string> files, bool hasShadersProperties)
    {
        var passes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniforms = new HashSet<string>(StringComparer.Ordinal);
        var buffers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var includeEdges = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var maxGlslVersion = 0;

        foreach (var (path, source) in files)
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            if (fileName.StartsWith("gbuffers_", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("composite", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("deferred", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("shadow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "final", StringComparison.OrdinalIgnoreCase))
            {
                passes.Add(fileName);
            }

            foreach (Match m in GlslVersionRegex().Matches(source))
            {
                if (int.TryParse(m.Groups[1].Value, out var v) && v > maxGlslVersion)
                {
                    maxGlslVersion = v;
                }
            }

            foreach (Match m in UniformRegex().Matches(source))
            {
                uniforms.Add(m.Groups[1].Value);
            }

            foreach (Match m in BufferRegex().Matches(source))
            {
                buffers.Add(m.Groups[1].Value);
            }

            var includes = new List<string>();
            var dir = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? string.Empty;
            foreach (Match m in IncludeRegex().Matches(source))
            {
                var inc = m.Groups[1].Value.TrimStart('/');
                var resolved = string.IsNullOrEmpty(dir) || inc.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase)
                    ? inc
                    : $"{dir}/{inc}";
                includes.Add(resolved);
            }

            includeEdges[path] = includes;
        }

        // 有界 DFS 环检测
        var cycles = DetectIncludeCycles(includeEdges);
        var irisCompatible = maxGlslVersion >= 150 || hasShadersProperties || buffers.Any(b => b.StartsWith("colortex", StringComparison.OrdinalIgnoreCase));
        var optifineHint = maxGlslVersion is > 0 and <= 330 ? "兼容 OptiFine / Iris" : "优先推荐 Iris（现代 OpenGL Core Profile）";

        return new GlslStaticAnalysis(
            files.Count,
            maxGlslVersion,
            passes.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(),
            uniforms.OrderBy(u => u, StringComparer.Ordinal).Take(64).ToArray(),
            buffers.OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToArray(),
            cycles,
            irisCompatible,
            optifineHint);
    }

    private static List<string> DetectIncludeCycles(Dictionary<string, List<string>> edges)
    {
        var cycles = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string node, int depth)
        {
            if (depth > MaxIncludeDepth || !edges.TryGetValue(node, out var nexts))
            {
                return;
            }

            stack.Add(node);
            foreach (var next in nexts)
            {
                if (stack.Contains(next))
                {
                    cycles.Add($"{node} -> {next}");
                }
                else if (visited.Add(next))
                {
                    Visit(next, depth + 1);
                }
            }

            stack.Remove(node);
        }

        foreach (var node in edges.Keys)
        {
            if (visited.Add(node))
            {
                Visit(node, 0);
            }
        }

        return cycles;
    }

    private static ShadersPropertiesSummary ParseShadersProperties(string? rawText)
    {
        var profiles = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var sliders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var screens = new List<string>();
        var directives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var irisRequired = new List<string>();
        var irisOptional = new List<string>();

        if (!string.IsNullOrWhiteSpace(rawText))
        {
            using var reader = new StringReader(rawText);
            string? rawLine;
            while ((rawLine = reader.ReadLine()) is not null)
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (key.StartsWith("profile.", StringComparison.OrdinalIgnoreCase))
                {
                    var name = key["profile.".Length..];
                    profiles[name] = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                }
                else if (string.Equals(key, "sliders", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var s in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        sliders.Add(s);
                    }
                }
                else if (key.StartsWith("screen", StringComparison.OrdinalIgnoreCase))
                {
                    screens.Add(key);
                }
                else if (string.Equals(key, "iris.features.required", StringComparison.OrdinalIgnoreCase))
                {
                    irisRequired.AddRange(value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                }
                else if (string.Equals(key, "iris.features.optional", StringComparison.OrdinalIgnoreCase))
                {
                    irisOptional.AddRange(value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                }
                else if (key is "clouds" or "oldLighting" or "oldHandLight" or "shadowHardwareFiltering" or "shadow.enabled" or "vignette" or "weather" or "rain.depth")
                {
                    directives[key] = value;
                }
            }
        }

        return new ShadersPropertiesSummary(
            profiles,
            sliders.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            screens.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            directives,
            irisRequired.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            irisOptional.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static List<ShaderDefineOption> ExtractConfigurableDefines(
        Dictionary<string, string> files,
        IReadOnlyList<string> sliders)
    {
        var sliderSet = new HashSet<string>(sliders, StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, ShaderDefineOption>(StringComparer.OrdinalIgnoreCase);

        foreach (var (path, source) in files)
        {
            foreach (Match m in GlslDefineOptionRegex().Matches(source))
            {
                var commentedOut = m.Groups[1].Success;
                var name = m.Groups[2].Value;
                if (name.EndsWith("_GLSL", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("INCLUDE_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var defaultValue = m.Groups[3].Success ? m.Groups[3].Value.Trim() : (commentedOut ? "false" : "true");
                var choices = m.Groups[4].Success
                    ? m.Groups[4].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    : Array.Empty<string>();
                var kind = choices.Length > 0 || sliderSet.Contains(name)
                    ? "SliderOrEnum"
                    : (!m.Groups[3].Success ? "BooleanToggle" : "Constant");

                if (!found.ContainsKey(name) || choices.Length > 0)
                {
                    found[name] = new ShaderDefineOption(
                        name,
                        kind,
                        !commentedOut,
                        defaultValue,
                        choices,
                        sliderSet.Contains(name),
                        path);
                }

                if (found.Count >= 128)
                {
                    break;
                }
            }
        }

        return found.Values.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static ShaderCompatibilityMatrix BuildCompatibilityMatrix(
        GlslStaticAnalysis analysis,
        ShadersPropertiesSummary properties)
    {
        var requiresIrisOnly = properties.IrisRequiredFeatures.Count > 0 ||
                               analysis.MaxGlslVersion >= 400 ||
                               analysis.Passes.Any(p => p.StartsWith("dh_", StringComparison.OrdinalIgnoreCase));
        var hasDistantHorizons = analysis.Passes.Any(p => p.StartsWith("dh_", StringComparison.OrdinalIgnoreCase)) ||
                                 analysis.Uniforms.Any(u => u.StartsWith("dh", StringComparison.Ordinal));
        return new ShaderCompatibilityMatrix(
            IrisCompatible: analysis.IrisCompatibleHint || properties.IrisRequiredFeatures.Count > 0,
            OptiFineCompatible: !requiresIrisOnly && analysis.IncludeCycles.Count == 0,
            DistantHorizonsDetected: hasDistantHorizons,
            RequiredIrisFeatures: properties.IrisRequiredFeatures,
            OptionalIrisFeatures: properties.IrisOptionalFeatures,
            Summary: requiresIrisOnly
                ? "检测到 Iris 专属特性或高版本 GLSL，推荐在 Iris 环境下运行。"
                : "标准 OptiFine / Iris 兼容结构。");
    }

    private static bool IsShaderSourcePath(string path) =>
        path.EndsWith(".vsh", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".fsh", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".gsh", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".csh", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".glsl", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeCompositionMode(string? mode) =>
        mode?.Trim().ToUpperInvariant() switch
        {
            "A+C" or "SCHEMATICWITHSHADER" => "A+C",
            "A+B+C" or "SCHEMATICWITHRESOURCEPACKANDSHADER" => "A+B+C",
            _ => "C",
        };

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject()
    {
        var scene = OfficialScenes.FirstOrDefault(s => s.SceneId == _previewState.SceneId) ?? OfficialScenes[0];
        var light = LightingPresets.FirstOrDefault(l => l.LightingId == _previewState.LightingId) ?? LightingPresets[1];
        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "Shader Studio",
            children = new object[]
            {
                new { type = "text", text = $"场景：{scene.DisplayName} · 光照：{light.DisplayName}（Tick {light.WorldTimeTicks}） · 组合模式：{_previewState.CompositionMode}" },
                new
                {
                    type = "voxel3d",
                    id = "shader-scene-preview",
                    sizeX = 6,
                    sizeY = 4,
                    sizeZ = 6,
                    caption = $"{scene.DisplayName}（{light.DisplayName}）",
                    yaw = _previewState.Yaw,
                    pitch = _previewState.Pitch,
                    zoom = 1.0,
                    palette = new[] { "#4ADE80", light.SkyColorHex, "#64748B", light.AccentHex },
                    voxels = new[]
                    {
                        new[] { 0, 0, 0, 0 },
                        new[] { 1, 0, 0, 0 },
                        new[] { 2, 0, 1, 1 },
                        new[] { 3, 0, 1, 1 },
                        new[] { 4, 1, 4, 2 },
                        new[] { 4, 2, 4, 2 },
                        new[] { 5, 3, 5, 3 },
                    },
                },
            },
        };
    }

    private static T ParsePayload<T>(string? payload) where T : new()
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, EclJson.Default) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"shader_studio.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed record OfficialScenePreset(string SceneId, string DisplayName, string Tier, string Description, IReadOnlyList<string> Features, double DefaultYaw, double DefaultPitch, double DefaultDistance);
    private sealed record LightingPreset(string LightingId, string DisplayName, int WorldTimeTicks, double SunAltitudeDeg, string SkyColorHex, string AccentHex);
    private sealed record PreviewState(string SceneId, string LightingId, double Yaw, double Pitch, double Distance, string CompositionMode);

    private sealed record GlslStaticAnalysis(
        int FilesAnalyzed,
        int MaxGlslVersion,
        IReadOnlyList<string> Passes,
        IReadOnlyList<string> Uniforms,
        IReadOnlyList<string> Buffers,
        IReadOnlyList<string> IncludeCycles,
        bool IrisCompatibleHint,
        string CompatibilitySummary);

    private sealed record ShadersPropertiesSummary(
        IReadOnlyDictionary<string, string[]> Profiles,
        IReadOnlyList<string> Sliders,
        IReadOnlyList<string> Screens,
        IReadOnlyDictionary<string, string> Directives,
        IReadOnlyList<string> IrisRequiredFeatures,
        IReadOnlyList<string> IrisOptionalFeatures);

    private sealed record ShaderDefineOption(
        string Name,
        string Kind,
        bool EnabledByDefault,
        string DefaultValue,
        IReadOnlyList<string> Choices,
        bool IsSlider,
        string SourceFile);

    private sealed record ShaderCompatibilityMatrix(
        bool IrisCompatible,
        bool OptiFineCompatible,
        bool DistantHorizonsDetected,
        IReadOnlyList<string> RequiredIrisFeatures,
        IReadOnlyList<string> OptionalIrisFeatures,
        string Summary);

    private sealed class InspectPackRequest
    {
        public string? ArchiveScope { get; set; }
        public string? InstanceId { get; set; }
        public string? ArchiveRelativePath { get; set; }
    }

    private sealed class InspectOptionsRequest
    {
        public string? ArchiveScope { get; set; }
        public string? InstanceId { get; set; }
        public string? ArchiveRelativePath { get; set; }
        public string? ShadersPropertiesText { get; set; }
        public Dictionary<string, string>? Files { get; set; }
    }

    private sealed class AnalyzeGlslRequest
    {
        public Dictionary<string, string>? Files { get; set; }
        public bool HasShadersProperties { get; set; }
    }

    private sealed class RenderPreviewRequest
    {
        public string? SceneId { get; set; }
        public string? LightingId { get; set; }
        public double? Yaw { get; set; }
        public double? Pitch { get; set; }
        public double? Distance { get; set; }
        public bool ResetToBaseline { get; set; }
        public string? CompositionMode { get; set; }
    }

    private sealed class CompositionCheckRequest
    {
        public string? Mode { get; set; }
    }

    private sealed class RenderProbeRequest
    {
        public string? PreferredBackend { get; set; }
        public bool Refresh { get; set; }
    }
}
