// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Deployment;
using Ecl.World.Nbt;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// 阶段 2（P2 排名 10–17）端到端隔离运行时与平台协调测试：
/// 覆盖 8 个阶段 2 扩展的真实隔离宿主执行、ADR 0060 组合预览协调器与 ADR 0067 Audio Bridge。
/// </summary>
public sealed class Stage2AdditionsEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ecl-stage2-{Guid.NewGuid():N}");

    public Stage2AdditionsEndToEndTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void PreviewCompositionCoordinatorSupportsValidModesAndRejectsBC()
    {
        var additionsRoot = Path.Combine(_root, "additions");
        var stateStore = new AdditionStateStore(Path.Combine(additionsRoot, "installed.json"));
        var grants = new AdditionCapabilityManager(new AdditionGrantStore(Path.Combine(additionsRoot, "grants.json")));
        var coordinator = new PreviewCompositionCoordinator(stateStore, grants);

        var bc = coordinator.CreateSession(new PreviewCompositionRequest(PreviewCompositionMode.ResourcePackWithShader));
        Assert.False(bc.IsSuccess);
        Assert.Equal("preview.composition.bc_unsupported", bc.Error!.Code);

        InstallDummyRecord(stateStore, grants, "ecl.schematic-preview", [AdditionCapabilityCatalog.SelfDataRead]);
        InstallDummyRecord(stateStore, grants, "ecl.resource-pack-studio", [AdditionCapabilityCatalog.ArchiveRead]);
        InstallDummyRecord(stateStore, grants, "ecl.map-art-studio", [AdditionCapabilityCatalog.SelfDataRead]);

        var ab = coordinator.CreateSession(new PreviewCompositionRequest(
            PreviewCompositionMode.SchematicWithResourcePack,
            TargetMinecraftVersion: "1.21.4",
            SchematicReference: "house.litematic",
            ResourcePackReference: "pack.zip"));
        Assert.True(ab.IsSuccess, ab.Error?.Message);
        Assert.Equal(2, ab.Value!.Participants.Count);
        Assert.Equal(PreviewCompositionMode.SchematicOnly, ab.Value.FallbackMode);

        var invalidated = coordinator.InvalidateCache(ab.Value.SessionId, "resource-pack-changed");
        Assert.True(invalidated.IsSuccess);
        Assert.NotEqual(ab.Value.CacheEpoch, invalidated.Value!.CacheEpoch);

        var failed = coordinator.HandleParticipantFailure(ab.Value.SessionId, PreviewCompositionCoordinator.ResourcePackStudioId);
        Assert.True(failed.IsSuccess);
        Assert.False(failed.Value!.IsCompositionActive);
        Assert.Equal(PreviewCompositionMode.SchematicOnly, failed.Value.FallbackMode);

        var ad = coordinator.CreateSession(new PreviewCompositionRequest(PreviewCompositionMode.MapArtWithSchematic, "1.21.4"));
        Assert.True(ad.IsSuccess, ad.Error?.Message);

        // 未安装 Shader Studio 时 A+B+C 必须拒绝，不静默安装
        var abc = coordinator.CreateSession(new PreviewCompositionRequest(PreviewCompositionMode.SchematicWithResourcePackAndShader, "1.21.4"));
        Assert.False(abc.IsSuccess);
        Assert.Equal("preview.composition.participant_unavailable", abc.Error!.Code);
    }

    [Fact]
    public async Task AudioBridgeCoordinatorEnforcesIntegrityAndDispatchesVolumeCommands()
    {
        var agentJar = Path.Combine(AppContext.BaseDirectory, "ecl-audio-bridge-agent.jar");
        Assert.True(File.Exists(agentJar), $"Missing compiled Java agent JAR at {agentJar}");
        var actualSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(agentJar)));

        await using var bridge = new HostManagedAudioBridgeGateway();
        var caller = AdditionId.Parse("ecl.music-player");

        // SHA-256 不匹配必须拒绝注入（ADR 0067 §6）
        var bad = await bridge.ExecuteAsync(caller, "configure", "inst-music", agentJar, new string('0', 64), null);
        Assert.False(bad.IsSuccess);
        Assert.Equal("audio_bridge.agent_integrity_failed", bad.Error!.Code);

        var ok = await bridge.ExecuteAsync(caller, "configure", "inst-music", agentJar, actualSha, null);
        Assert.True(ok.IsSuccess, ok.Error?.Message);
        var jvmArg = bridge.TryGetLaunchJvmArgument("inst-music");
        Assert.NotNull(jvmArg);
        Assert.StartsWith("-javaagent:", jvmArg, StringComparison.Ordinal);

        // 解析端口与令牌并模拟已注入的 Java Agent 回环连接
        var eqIdx = jvmArg!.IndexOf("=port=", StringComparison.Ordinal);
        var kv = jvmArg[(eqIdx + 1)..].Split(';').ToDictionary(p => p.Split('=')[0], p => p.Split('=')[1]);
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", int.Parse(kv["port"]));
        await using var stream = client.GetStream();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync($"AUTH {kv["token"]} inst-music");
        await writer.FlushAsync();

        var initial = await reader.ReadLineAsync();
        Assert.Equal("SET_MUSIC_VOLUME 1.0", initial);

        await bridge.BroadcastMusicVolumeAsync(0.0);
        var muted = await reader.ReadLineAsync();
        Assert.Equal("SET_MUSIC_VOLUME 0.0", muted);

        await bridge.BroadcastMusicVolumeAsync(1.0);
        var resumed = await reader.ReadLineAsync();
        Assert.Equal("SET_MUSIC_VOLUME 1.0", resumed);
    }

    [Fact]
    public async Task WorldRegionSelectorRunsIsolatedReadOnlyDiscoveryAndMapPreview()
    {
        var instanceDir = Path.Combine(_root, "inst-world");
        var worldRegionDir = Path.Combine(instanceDir, "saves", "DemoWorld", "region");
        Directory.CreateDirectory(worldRegionDir);
        Directory.CreateDirectory(Path.Combine(instanceDir, "saves", "DemoWorld", "DIM-1", "region"));
        await File.WriteAllBytesAsync(Path.Combine(instanceDir, "saves", "DemoWorld", "level.dat"), BuildLevelDat("My Demo World"));

        // 构造合法 r.0.0.mca（含 1 个有效区块）和损坏 r.1.0.mca（不足 8 KiB）
        var validMca = new byte[12288];
        validMca[0] = 0;
        validMca[1] = 0;
        validMca[2] = 2; // sector offset 2
        validMca[3] = 1; // 1 sector
        await File.WriteAllBytesAsync(Path.Combine(worldRegionDir, "r.0.0.mca"), validMca);
        await File.WriteAllBytesAsync(Path.Combine(worldRegionDir, "r.1.0.mca"), new byte[100]);

        await using var harness = CreateIsolatedRuntime(
            "ecl.world-region-selector",
            "ECL.WorldRegionSelector.dll",
            [
                AdditionCapabilityCatalog.InstanceMetadataRead,
                AdditionCapabilityCatalog.InstanceFilesList,
                AdditionCapabilityCatalog.InstanceFilesStreamRead,
                AdditionCapabilityCatalog.InstanceFilesRead,
                AdditionCapabilityCatalog.SelfDataRead,
                AdditionCapabilityCatalog.SelfDataWrite,
                AdditionCapabilityCatalog.TempWorkspaceRead,
                AdditionCapabilityCatalog.TempWorkspaceWrite,
            ],
            new AdditionRuntimeGateways(Instances: new SimpleInstanceGateway("inst-world", instanceDir)));

        var worlds = await harness.ExecuteAsync("worlds.list", """{"instanceId":"inst-world"}""");
        Assert.Contains("My Demo World", worlds, StringComparison.Ordinal);
        Assert.Contains("the_nether", worlds, StringComparison.Ordinal);

        var preview = await harness.ExecuteAsync("preview.render", """{"instanceId":"inst-world","worldId":"DemoWorld","dimensionKey":"overworld"}""");
        using var doc = JsonDocument.Parse(preview);
        var uiJson = doc.RootElement.GetProperty("nativeUiDocument").GetRawText();
        var validated = NativeUiValidator.Validate(uiJson);
        Assert.True(validated.IsSuccess, validated.Error?.Message);
        Assert.Contains("Corrupt", preview, StringComparison.Ordinal);

        var sel = await harness.ExecuteAsync(
            "selection.set",
            """{"instanceId":"inst-world","worldId":"DemoWorld","dimensionKey":"overworld","mode":"Region","ranges":[{"minChunkX":0,"maxChunkX":31,"minChunkZ":0,"maxChunkZ":31}]}""");
        Assert.Contains("\"chunkCount\":1024", sel, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchematicPreviewParsesFourFormatsSlicesAndBuildsVoxel3D()
    {
        var instanceDir = Path.Combine(_root, "inst-schem");
        var schemDir = Path.Combine(instanceDir, "schematics");
        Directory.CreateDirectory(schemDir);
        await File.WriteAllBytesAsync(Path.Combine(schemDir, "tower.nbt"), BuildVanillaStructureNbt());
        await File.WriteAllBytesAsync(Path.Combine(schemDir, "box.schem"), BuildSpongeV2Schematic());
        await File.WriteAllBytesAsync(Path.Combine(schemDir, "house.litematic"), BuildLitematicaSchematic());
        await File.WriteAllBytesAsync(Path.Combine(schemDir, "old.schematic"), BuildMcEditSchematic());
        await File.WriteAllBytesAsync(Path.Combine(schemDir, "bad.bp"), "axiom"u8.ToArray());

        await using var harness = CreateIsolatedRuntime(
            "ecl.schematic-preview",
            "ECL.SchematicPreview.dll",
            [
                AdditionCapabilityCatalog.InstanceMetadataRead,
                AdditionCapabilityCatalog.InstanceFilesList,
                AdditionCapabilityCatalog.InstanceFilesStreamRead,
                AdditionCapabilityCatalog.TempWorkspaceRead,
                AdditionCapabilityCatalog.TempWorkspaceWrite,
                AdditionCapabilityCatalog.SelfDataRead,
                AdditionCapabilityCatalog.SelfDataWrite,
            ],
            new AdditionRuntimeGateways(Instances: new SimpleInstanceGateway("inst-schem", instanceDir)));

        foreach (var (file, expectedFormat) in new[]
                 {
                     ("schematics/tower.nbt", "nbt-structure"),
                     ("schematics/box.schem", "sponge-schematic"),
                     ("schematics/house.litematic", "litematica"),
                     ("schematics/old.schematic", "mcedit-schematic"),
                 })
        {
            var inspected = await harness.ExecuteAsync("inspect", JsonSerializer.Serialize(new { instanceId = "inst-schem", relativePath = file }, EclJson.Default));
            using var doc = JsonDocument.Parse(inspected);
            Assert.Equal(expectedFormat, doc.RootElement.GetProperty("formatId").GetString());
            Assert.Equal("Complete", doc.RootElement.GetProperty("completeness").GetString());
            var docId = doc.RootElement.GetProperty("documentId").GetString()!;

            var slice = await harness.ExecuteAsync("slice", JsonSerializer.Serialize(new { documentId = docId, axis = "y", index = 0 }, EclJson.Default));
            Assert.Contains("data:image/png;base64,", slice, StringComparison.Ordinal);

            var voxel = await harness.ExecuteAsync("voxel3d", JsonSerializer.Serialize(new { documentId = docId }, EclJson.Default));
            using var vDoc = JsonDocument.Parse(voxel);
            var validated = NativeUiValidator.Validate(vDoc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(validated.IsSuccess, validated.Error?.Message);
        }

        // Axiom .bp 必须明确拒绝
        var bpRes = await harness.ExecuteRawAsync("inspect", """{"instanceId":"inst-schem","relativePath":"schematics/bad.bp"}""");
        Assert.False(bpRes.IsSuccess);
        Assert.Contains("format_unsupported", bpRes.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResourcePackStudioDiscoversDynamicBlockstatesAndModelCyclesViaHostArchiveGateway()
    {
        var instanceDir = Path.Combine(_root, "inst-rp");
        var rpDir = Path.Combine(instanceDir, "resourcepacks");
        Directory.CreateDirectory(rpDir);
        var zipPath = Path.Combine(rpDir, "sample-pack.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipText(zip, "pack.mcmeta", """{"pack":{"pack_format":34,"description":"Stage 2 Test Pack"}}""");
            WriteZipText(zip, "assets/minecraft/blockstates/redstone_wire.json",
                """{"multipart":[{"when":{"north":"side|up","power":"15"},"apply":{"model":"minecraft:block/redstone_dust_side0"}}]}""");
            WriteZipText(zip, "assets/minecraft/models/block/cycle_a.json", """{"parent":"minecraft:block/cycle_b"}""");
            WriteZipText(zip, "assets/minecraft/models/block/cycle_b.json", """{"parent":"minecraft:block/cycle_a"}""");
            WriteZipText(zip, "assets/minecraft/textures/block/water.png.mcmeta", """{"animation":{"frametime":2,"interpolate":true}}""");
        }

        await using var harness = CreateIsolatedRuntime(
            "ecl.resource-pack-studio",
            "ECL.ResourcePackStudio.dll",
            [
                AdditionCapabilityCatalog.ArchiveRead,
                AdditionCapabilityCatalog.InstanceFilesStreamRead,
            ],
            new AdditionRuntimeGateways(
                Instances: new SimpleInstanceGateway("inst-rp", instanceDir),
                Archive: new HostManagedArchiveGateway()));

        var opened = await harness.ExecuteAsync("pack.open", """{"sourceScope":"instance","instanceId":"inst-rp","relativePath":"resourcepacks/sample-pack.zip"}""");
        Assert.Contains("\"parseStatus\":\"Full\"", opened, StringComparison.Ordinal);
        Assert.Contains("1.21", opened, StringComparison.Ordinal);

        var bs = await harness.ExecuteAsync("pack.inspect-blockstate", """{"sourceScope":"instance","instanceId":"inst-rp","relativePath":"resourcepacks/sample-pack.zip","entryPath":"assets/minecraft/blockstates/redstone_wire.json"}""");
        Assert.Contains("\"north\"", bs, StringComparison.Ordinal);
        Assert.Contains("\"side\"", bs, StringComparison.Ordinal);
        Assert.Contains("\"15\"", bs, StringComparison.Ordinal);

        var model = await harness.ExecuteAsync("pack.inspect-model", """{"sourceScope":"instance","instanceId":"inst-rp","relativePath":"resourcepacks/sample-pack.zip","entryPath":"assets/minecraft/models/block/cycle_a.json"}""");
        Assert.Contains("inheritance_cycle", model, StringComparison.Ordinal);

        var anim = await harness.ExecuteAsync("pack.inspect-animation", """{"sourceScope":"instance","instanceId":"inst-rp","relativePath":"resourcepacks/sample-pack.zip","entryPath":"assets/minecraft/textures/block/water.png"}""");
        Assert.Contains("\"frametimeTicks\":2", anim, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppearanceEnhanceEnforcesAccountMatrixAndManagesLocalWardrobe()
    {
        var skin64 = CreateTinySkinPng(64, 64);
        var appearance = new StubAppearanceGateway("third-party", "available", "slim", skin64);
        var documents = new AdditionDocumentService(AppPaths.Create(_root));

        await using var harness = CreateIsolatedRuntime(
            "ecl.appearance-enhance",
            "ECL.AppearanceEnhance.dll",
            [
                AdditionCapabilityCatalog.AccountAppearanceRead,
                AdditionCapabilityCatalog.SelfDataRead,
                AdditionCapabilityCatalog.SelfDataWrite,
                AdditionCapabilityCatalog.DocumentEdit,
            ],
            new AdditionRuntimeGateways(Appearance: appearance, Documents: documents));

        var read = await harness.ExecuteAsync("appearance.read", "{}");
        using (var doc = JsonDocument.Parse(read))
        {
            var matrix = doc.RootElement.GetProperty("capabilityMatrix");
            Assert.True(matrix.GetProperty("canReadAppearance").GetBoolean());
            Assert.False(matrix.GetProperty("canAssociateWardrobe").GetBoolean());
            Assert.False(matrix.GetProperty("canUploadSkin").GetBoolean());
            var validated = NativeUiValidator.Validate(doc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(validated.IsSuccess, validated.Error?.Message);
        }

        // 导入有效 64x64 皮肤 + 重复去重 + 拒绝非法尺寸
        var imp1 = await harness.ExecuteAsync("wardrobe.import", JsonSerializer.Serialize(new { skinPngBase64 = Convert.ToBase64String(skin64), displayName = "Alex Custom", model = "slim", tags = new[] { "main" } }, EclJson.Default));
        Assert.Contains("\"deduplicated\":false", imp1, StringComparison.Ordinal);

        var imp2 = await harness.ExecuteAsync("wardrobe.import", JsonSerializer.Serialize(new { skinPngBase64 = Convert.ToBase64String(skin64), displayName = "Alex Copy", model = "slim" }, EclJson.Default));
        Assert.Contains("\"deduplicated\":true", imp2, StringComparison.Ordinal);

        var badSkin = CreateTinySkinPng(32, 32);
        var badRes = await harness.ExecuteRawAsync("wardrobe.import", JsonSerializer.Serialize(new { skinPngBase64 = Convert.ToBase64String(badSkin), displayName = "Invalid" }, EclJson.Default));
        Assert.False(badRes.IsSuccess);
        Assert.Contains("unsupported_dimensions", badRes.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MapArtStudioHandlesUnifiedMultiMapAndNativeMapDatReverseImport()
    {
        await using var harness = CreateIsolatedRuntime(
            "ecl.map-art-studio",
            "ECL.MapArtStudio.dll",
            [AdditionCapabilityCatalog.SelfDataRead, AdditionCapabilityCatalog.SelfDataWrite],
            new AdditionRuntimeGateways());

        var created = await harness.ExecuteAsync("canvas.create", """{"name":"Mural","mapColumns":2,"mapRows":2,"zoomLevel":1,"mappingMode":"adaptive","staircased3D":true}""");
        Assert.Contains("\"totalMaps\":4", created, StringComparison.Ordinal);
        Assert.Contains("\"width\":512", created, StringComparison.Ordinal); // 2*128*(1<<1)

        var rendered = await harness.ExecuteAsync("render.map", null);
        using (var rDoc = JsonDocument.Parse(rendered))
        {
            var validated = NativeUiValidator.Validate(rDoc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(validated.IsSuccess, validated.Error?.Message);
        }

        var materials = await harness.ExecuteAsync("materials.analyze", null);
        Assert.Contains("CandidateInference", materials, StringComparison.Ordinal);

        var mapDat = BuildNativeMapDat();
        var imported = await harness.ExecuteAsync("import.map-dat", JsonSerializer.Serialize(new { name = "Map #0", mapDatBase64 = Convert.ToBase64String(mapDat) }, EclJson.Default));
        Assert.Contains("DirectFact", imported, StringComparison.Ordinal);
        Assert.Contains("CandidateInference", imported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MusicPlayerUsesCoreAudioAndDegradesWhenBridgeUnauthorized()
    {
        var fakeAudio = new FakeAudioPlaybackGateway();
        await using var harness = CreateIsolatedRuntime(
            "ecl.music-player",
            "ECL.MusicPlayer.dll",
            [
                AdditionCapabilityCatalog.AudioPlayback,
                AdditionCapabilityCatalog.SelfDataRead,
                AdditionCapabilityCatalog.SelfDataWrite,
                AdditionCapabilityCatalog.TempWorkspaceRead,
                AdditionCapabilityCatalog.TempWorkspaceWrite,
            ],
            new AdditionRuntimeGateways(AudioPlayback: fakeAudio));

        // 写入样例 WAV 至工作区后导入
        var wsDir = Path.Combine(harness.AdditionsRoot, "workspaces", "ecl.music-player", "imports");
        Directory.CreateDirectory(wsDir);
        await File.WriteAllBytesAsync(Path.Combine(wsDir, "bgm.wav"), CreateSampleWav(8000, 1, 2000));

        var imported = await harness.ExecuteAsync("library.import", """{"workspaceRelativePath":"imports/bgm.wav","title":"Overworld BGM"}""");
        using var impDoc = JsonDocument.Parse(imported);
        var trackId = impDoc.RootElement.GetProperty("track").GetProperty("id").GetString()!;

        var played = await harness.ExecuteAsync("playback.play", JsonSerializer.Serialize(new { trackId }, EclJson.Default));
        Assert.Contains("\"state\":\"playing\"", played, StringComparison.Ordinal);

        // 未授予 ecl.minecraft.audio-bridge 时必须优雅降级为本地播放
        var bridgeStatus = await harness.ExecuteAsync("bridge.status", "{}");
        Assert.Contains("\"degradedToLocalOnly\":true", bridgeStatus, StringComparison.Ordinal);

        var ui = await harness.ExecuteAsync("native-ui", null);
        var validated = NativeUiValidator.Validate(ui);
        Assert.True(validated.IsSuccess, validated.Error?.Message);
    }

    [Fact]
    public async Task MediaEngineProtectsSourceFilesProcessesBmpAndWavAndRejectsNcmDrm()
    {
        await using var harness = CreateIsolatedRuntime(
            "ecl.media-engine",
            "ECL.MediaEngine.dll",
            [
                AdditionCapabilityCatalog.TempWorkspaceRead,
                AdditionCapabilityCatalog.TempWorkspaceWrite,
            ],
            new AdditionRuntimeGateways());

        var wsDir = Path.Combine(harness.AdditionsRoot, "workspaces", "ecl.media-engine", "imports");
        Directory.CreateDirectory(wsDir);
        var bmpPath = Path.Combine(wsDir, "pic.bmp");
        var bmpBytes = CreateSampleBmp24(8, 6);
        await File.WriteAllBytesAsync(bmpPath, bmpBytes);
        await File.WriteAllBytesAsync(Path.Combine(wsDir, "clip.wav"), CreateSampleWav(8000, 1, 16000));
        await File.WriteAllBytesAsync(Path.Combine(wsDir, "locked.ncm"), "CTENFDAM\0\0\0\0"u8.ToArray());

        var ncmProbe = await harness.ExecuteAsync("media.probe", """{"workspaceRelativePath":"imports/locked.ncm"}""");
        Assert.Contains("UnsupportedDrm", ncmProbe, StringComparison.Ordinal);

        var resized = await harness.ExecuteAsync("image.process", """{"sourceWorkspacePath":"imports/pic.bmp","operation":"resize","width":4,"height":4,"outputFormat":"png"}""");
        Assert.Contains("\"sourceUntouched\":true", resized, StringComparison.Ordinal);
        Assert.Equal(bmpBytes, await File.ReadAllBytesAsync(bmpPath));

        var split = await harness.ExecuteAsync("audio.process", """{"sourceWorkspacePath":"imports/clip.wav","operation":"split","segmentDurationMs":1000}""");
        Assert.Contains("\"atomicTransaction\":false", split, StringComparison.Ordinal);
        Assert.Contains("part-002.wav", split, StringComparison.Ordinal);

        // 未确认破坏性替换必须拒绝
        var unconfirmed = await harness.ExecuteRawAsync("delivery.replace", """{"outputWorkspacePath":"imports/pic.bmp","confirmDestructiveReplace":false}""");
        Assert.False(unconfirmed.IsSuccess);
        Assert.Contains("replace_unconfirmed", unconfirmed.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlayerWorkspaceRunsTopicAgnosticWithFormulaSafeCsvAndExplainableProgress()
    {
        var documents = new AdditionDocumentService(AppPaths.Create(_root));
        await using var harness = CreateIsolatedRuntime(
            "ecl.player-workspace",
            "ECL.PlayerWorkspace.dll",
            [
                AdditionCapabilityCatalog.SelfDataRead,
                AdditionCapabilityCatalog.SelfDataWrite,
                AdditionCapabilityCatalog.DocumentEdit,
            ],
            new AdditionRuntimeGateways(Documents: documents));

        var proj = await harness.ExecuteAsync("project.upsert", """{"name":"考研英语复习计划","description":"非游戏个人事务，验证不限 Minecraft 主题"}""");
        using var pDoc = JsonDocument.Parse(proj);
        var projectId = pDoc.RootElement.GetProperty("project").GetProperty("id").GetString()!;

        var goal = await harness.ExecuteAsync("goal.upsert", JsonSerializer.Serialize(new { title = "完成核心词汇", projectId }, EclJson.Default));
        using var gDoc = JsonDocument.Parse(goal);
        var goalId = gDoc.RootElement.GetProperty("goal").GetProperty("id").GetString()!;

        await harness.ExecuteAsync("task.upsert", JsonSerializer.Serialize(new { title = "Unit 1", goalId, completed = true }, EclJson.Default));
        await harness.ExecuteAsync("task.upsert", JsonSerializer.Serialize(new { title = "Unit 2", goalId, completed = false }, EclJson.Default));

        var imported = await harness.ExecuteAsync("table.import-csv", """{"tableName":"预算表","content":"Item,Formula\nNote,=CMD|' /C calc'!A0\nBook,120","format":"csv"}""");
        using var tDoc = JsonDocument.Parse(imported);
        var tableId = tDoc.RootElement.GetProperty("tableId").GetString()!;

        var exported = await harness.ExecuteAsync("table.export-csv", JsonSerializer.Serialize(new { tableId, format = "csv" }, EclJson.Default));
        using var expDoc = JsonDocument.Parse(exported);
        Assert.Contains("'=CMD", expDoc.RootElement.GetProperty("content").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("\"formulaInjectionProtected\":true", exported, StringComparison.Ordinal);

        var summary = await harness.ExecuteAsync("workspace.summary", null);
        Assert.Contains("\"derivedProgressRatio\":0.5", summary, StringComparison.Ordinal);
        Assert.Contains("\"minecraftRequired\":false", summary, StringComparison.Ordinal);
    }

    private IsolatedHarness CreateIsolatedRuntime(
        string additionId,
        string assemblyName,
        IReadOnlyList<string> capabilities,
        AdditionRuntimeGateways gateways)
    {
        var fixture = new ModuleAdditionFixture();
        var sourceDll = Path.Combine(AppContext.BaseDirectory, assemblyName);
        Assert.True(File.Exists(sourceDll), $"Missing test addition assembly: {sourceDll}");
        var decls = capabilities.Select(c => new AdditionCapabilityDeclaration(c, "1.0.0", true, "stage2 test")).ToArray();
        var (runtime, record) = fixture
            .InstallGrantAndActivateAsync(additionId, "0.1.0", sourceDll, decls, gateways)
            .GetAwaiter()
            .GetResult();
        return new IsolatedHarness(fixture, runtime, record.Id);
    }

    private static void InstallDummyRecord(
        AdditionStateStore stateStore,
        AdditionCapabilityManager grants,
        string idText,
        IReadOnlyList<string> capabilities)
    {
        var load = stateStore.Load();
        var id = AdditionId.Parse(idText);
        var decls = capabilities.Select(c => new AdditionCapabilityDeclaration(c, "1.0.0", true, "test")).ToArray();
        var digest = AdditionCapabilityCatalog.ComputePermissionsDigest(decls);
        var record = new InstalledAddition(
            id,
            AdditionType.Feature,
            ReleaseVersion.Parse("0.1.0"),
            Path.GetTempPath(),
            null,
            true,
            null,
            [],
            DateTimeOffset.UtcNow)
        {
            PublisherKeyId = "ecl-additions",
            PermissionsDigest = digest,
            Capabilities = decls,
        };
        var doc = new InstalledAdditionsDocument();
        doc.Additions.AddRange(load.Document.Additions);
        doc.Additions.Add(record);
        stateStore.Save(doc);

        var entry = new AdditionEntry(
            id,
            AdditionType.Feature,
            idText,
            "test",
            ReleaseVersion.Parse("0.1.0"),
            new AdditionPackage("https://example.invalid/pkg.zip", 10, new string('b', 64)),
            new AdditionCoreApiRange(ReleaseVersion.Parse("1.0.0"), ReleaseVersion.Parse("1.0.0")),
            [],
            [],
            null,
            ["windows"],
            false)
        {
            Capabilities = decls,
        };
        AdditionsTestData.GrantAll(grants, entry, record, "ecl-additions");
    }

    private static byte[] BuildLevelDat(string levelName)
    {
        var root = NbtTag.Compound();
        var data = NbtTag.Compound("Data");
        data.Add("LevelName", NbtTagType.String, levelName);
        root.Add(data);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            NbtFile.Write(gz, root);
        }

        return ms.ToArray();
    }

    private static byte[] BuildVanillaStructureNbt()
    {
        var root = NbtTag.Compound();
        root.Add("DataVersion", NbtTagType.Int, 3953);
        var size = NbtTag.List("size", NbtTagType.Int);
        size.AddTo(NbtTag.Of(NbtTagType.Int, "", 2));
        size.AddTo(NbtTag.Of(NbtTagType.Int, "", 2));
        size.AddTo(NbtTag.Of(NbtTagType.Int, "", 2));
        root.Add(size);

        var pal = NbtTag.List("palette", NbtTagType.Compound);
        var air = NbtTag.Compound();
        air.Add("Name", NbtTagType.String, "minecraft:air");
        var stone = NbtTag.Compound();
        stone.Add("Name", NbtTagType.String, "minecraft:stone");
        pal.AddTo(air);
        pal.AddTo(stone);
        root.Add(pal);

        var blocks = NbtTag.List("blocks", NbtTagType.Compound);
        var b0 = NbtTag.Compound();
        var pos = NbtTag.List("pos", NbtTagType.Int);
        pos.AddTo(NbtTag.Of(NbtTagType.Int, "", 0));
        pos.AddTo(NbtTag.Of(NbtTagType.Int, "", 0));
        pos.AddTo(NbtTag.Of(NbtTagType.Int, "", 0));
        b0.Add(pos);
        b0.Add("state", NbtTagType.Int, 1);
        blocks.AddTo(b0);
        root.Add(blocks);
        return WriteGzippedNbt(root);
    }

    private static byte[] BuildSpongeV2Schematic()
    {
        var root = NbtTag.Compound("Schematic");
        root.Add("Version", NbtTagType.Int, 2);
        root.Add("DataVersion", NbtTagType.Int, 3465);
        root.Add("Width", NbtTagType.Short, (short)2);
        root.Add("Height", NbtTagType.Short, (short)1);
        root.Add("Length", NbtTagType.Short, (short)2);
        var pal = NbtTag.Compound("Palette");
        pal.Add("minecraft:air", NbtTagType.Int, 0);
        pal.Add("minecraft:oak_planks", NbtTagType.Int, 1);
        root.Add(pal);
        root.Add("BlockData", NbtTagType.ByteArray, new byte[] { 1, 0, 1, 1 });
        return WriteGzippedNbt(root);
    }

    private static byte[] BuildLitematicaSchematic()
    {
        var root = NbtTag.Compound();
        root.Add("Version", NbtTagType.Int, 6);
        root.Add("MinecraftDataVersion", NbtTagType.Int, 3465);
        var regions = NbtTag.Compound("Regions");
        var r = NbtTag.Compound("Main");
        var size = NbtTag.Compound("Size");
        size.Add("x", NbtTagType.Int, 2);
        size.Add("y", NbtTagType.Int, 1);
        size.Add("z", NbtTagType.Int, 2);
        r.Add(size);
        var pal = NbtTag.List("BlockStatePalette", NbtTagType.Compound);
        var air = NbtTag.Compound();
        air.Add("Name", NbtTagType.String, "minecraft:air");
        var brick = NbtTag.Compound();
        brick.Add("Name", NbtTagType.String, "minecraft:bricks");
        pal.AddTo(air);
        pal.AddTo(brick);
        r.Add(pal);
        r.Add("BlockStates", NbtTagType.LongArray, new long[] { 0b01_00_01_01 });
        regions.Add(r);
        root.Add(regions);
        return WriteGzippedNbt(root);
    }

    private static byte[] BuildMcEditSchematic()
    {
        var root = NbtTag.Compound("Schematic");
        root.Add("Width", NbtTagType.Short, (short)2);
        root.Add("Height", NbtTagType.Short, (short)1);
        root.Add("Length", NbtTagType.Short, (short)2);
        root.Add("Blocks", NbtTagType.ByteArray, new byte[] { 1, 0, 4, 1 });
        root.Add("Data", NbtTagType.ByteArray, new byte[] { 0, 0, 0, 0 });
        return WriteGzippedNbt(root);
    }

    private static byte[] BuildNativeMapDat()
    {
        var root = NbtTag.Compound();
        var data = NbtTag.Compound("data");
        data.Add("scale", NbtTagType.Byte, (sbyte)0);
        data.Add("xCenter", NbtTagType.Int, 0);
        data.Add("zCenter", NbtTagType.Int, 0);
        data.Add("locked", NbtTagType.Byte, (sbyte)1);
        data.Add("dimension", NbtTagType.String, "minecraft:overworld");
        var colors = new byte[16384];
        Array.Fill(colors, (byte)5); // GRASS shade 1
        data.Add("colors", NbtTagType.ByteArray, colors);
        root.Add(data);
        return WriteGzippedNbt(root);
    }

    private static byte[] WriteGzippedNbt(NbtTag root)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            NbtFile.Write(gz, root);
        }

        return ms.ToArray();
    }

    private static void WriteZipText(ZipArchive zip, string path, string text)
    {
        var entry = zip.CreateEntry(path);
        using var s = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    private static byte[] CreateTinySkinPng(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, 13);
        ms.Write(len);
        ms.Write("IHDR"u8);
        ms.Write(ihdr);
        ms.Write([0, 0, 0, 0]);
        ms.Write([0, 0, 0, 0]);
        ms.Write("IEND"u8);
        ms.Write([0xAE, 0x42, 0x60, 0x82]);
        return ms.ToArray();
    }

    private static byte[] CreateSampleBmp24(int w, int h)
    {
        var stride = ((w * 3) + 3) & ~3;
        var bytes = new byte[54 + (stride * h)];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2, 4), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22, 4), h);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28, 2), 24);
        for (var i = 54; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        return bytes;
    }

    private static byte[] CreateSampleWav(int sampleRate, int channels, int sampleCount)
    {
        var dataBytes = sampleCount * 2;
        var bytes = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32, 2), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40, 4), dataBytes);
        for (var i = 0; i < sampleCount; i++)
        {
            var s = (short)(Math.Sin(i * 0.1) * 16000);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + (i * 2), 2), s);
        }

        return bytes;
    }

    private sealed class IsolatedHarness(ModuleAdditionFixture fixture, AdditionRuntime runtime, AdditionId id) : IAsyncDisposable
    {
        public string AdditionsRoot => fixture.AdditionsRoot;

        public async Task<string> ExecuteAsync(string command, string? payload)
        {
            var res = await ExecuteRawAsync(command, payload);
            Assert.True(res.IsSuccess, $"{command} failed: {res.Error?.Code} {res.Error?.Message}");
            return res.Value ?? string.Empty;
        }

        public Task<Result<string?>> ExecuteRawAsync(string command, string? payload) =>
            runtime.ExecuteAsync(id, command, payload);

        public async ValueTask DisposeAsync()
        {
            await runtime.DisposeAsync();
            fixture.Dispose();
        }
    }

    private sealed class SimpleInstanceGateway(string instanceId, string rootDir) : IAdditionInstanceGateway
    {
        public Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdditionInstanceSummary>>.Ok([new(instanceId, "Test Instance", "1.21.4", "Vanilla", null)]));

        public async Task<Result<byte[]>> ReadFileAsync(string id, string relativePath, CancellationToken cancellationToken = default)
        {
            var full = Path.Combine(rootDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full)
                ? Result<byte[]>.Ok(await File.ReadAllBytesAsync(full, cancellationToken))
                : Result<byte[]>.Fail("files.not_found", "not found");
        }

        public async Task<Result<AdditionInstanceFileRange>> ReadFileRangeAsync(string id, string relativePath, long offset, int length, CancellationToken cancellationToken = default)
        {
            var full = Path.Combine(rootDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
            {
                return Result<AdditionInstanceFileRange>.Fail("files.not_found", "not found");
            }

            var all = await File.ReadAllBytesAsync(full, cancellationToken);
            var take = (int)Math.Min(length, Math.Max(0, all.Length - offset));
            var buf = new byte[take];
            Buffer.BlockCopy(all, (int)offset, buf, 0, take);
            return Result<AdditionInstanceFileRange>.Ok(new AdditionInstanceFileRange(buf, all.Length, offset, File.GetLastWriteTimeUtc(full)));
        }

        public Task<Result<AdditionInstanceDirectoryListing>> ListDirectoryAsync(string id, string relativePath, int maxEntries, CancellationToken cancellationToken = default)
        {
            var dir = string.IsNullOrEmpty(relativePath)
                ? rootDir
                : Path.Combine(rootDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir))
            {
                return Task.FromResult(Result<AdditionInstanceDirectoryListing>.Fail("files.not_found", "dir not found"));
            }

            var entries = new List<AdditionInstanceDirectoryEntry>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var isDir = Directory.Exists(entry);
                var rel = Path.GetRelativePath(rootDir, entry).Replace('\\', '/');
                entries.Add(new AdditionInstanceDirectoryEntry(
                    Path.GetFileName(entry),
                    rel,
                    isDir,
                    isDir ? null : new FileInfo(entry).Length,
                    File.GetLastWriteTimeUtc(entry),
                    isDir ? "directory" : "file",
                    IsLink: false));
            }

            return Task.FromResult(Result<AdditionInstanceDirectoryListing>.Ok(new AdditionInstanceDirectoryListing(entries, false)));
        }

        public Task<Result> WriteFileAsync(string id, string relativePath, byte[] content, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("additions.readonly_test", "readonly"));

        public Task<Result<string>> ResolveFilePathAsync(string id, string relativePath, CancellationToken cancellationToken = default)
        {
            var full = Path.Combine(rootDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            return Task.FromResult(File.Exists(full)
                ? Result<string>.Ok(full)
                : Result<string>.Fail("files.not_found", "not found"));
        }
    }

    private sealed class StubAppearanceGateway(string accountType, string state, string model, byte[] skin) : IAdditionAppearanceGateway
    {
        public Task<Result<string>> ReadAsync(AdditionId caller, string? accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Ok(JsonSerializer.Serialize(new
            {
                accountId = "acc-1",
                accountName = "PlayerOne",
                accountType,
                state,
                source = accountType,
                model,
                reasonCode = (string?)null,
                skinPngBase64 = Convert.ToBase64String(skin),
            }, AdditionRuntimeProtocol.JsonOptions)));
    }

    private sealed class FakeAudioPlaybackGateway : IAdditionAudioPlaybackGateway
    {
        private string _state = "stopped";
        private string? _title;
        private double _vol = 0.8;

        public Task<Result<string>> ExecuteAsync(
            AdditionId caller,
            string action,
            string? resolvedAbsoluteAudioPath,
            double? volume,
            long? positionMs,
            string? trackTitle,
            CancellationToken cancellationToken = default)
        {
            if (trackTitle is not null)
            {
                _title = trackTitle;
            }

            if (volume is { } v)
            {
                _vol = v;
            }

            _state = action switch
            {
                "play" => "playing",
                "pause" => "paused",
                "stop" => "stopped",
                _ => _state,
            };
            return Task.FromResult(Result<string>.Ok(JsonSerializer.Serialize(new
            {
                state = _state,
                trackTitle = _title,
                volume = _vol,
                positionMs = positionMs ?? 0,
                durationMs = 1000,
                hasTrack = true,
            }, AdditionRuntimeProtocol.JsonOptions)));
        }
    }
}
