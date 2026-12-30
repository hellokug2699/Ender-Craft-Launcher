// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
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
/// 阶段 3（P3 排名 18–24）端到端隔离运行时与数据扩展验证测试：
/// 覆盖 World Generation Analysis、AI Agent Runtime、ECL AI、ECL Multiplayer、
/// Shader Studio、Publisher Trust Database（Data Addition）与 ECL Browser 的真实隔离执行。
/// </summary>
public sealed class Stage3AdditionsEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ecl-stage3-{Guid.NewGuid():N}");

    public Stage3AdditionsEndToEndTests()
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
    public async Task WorldGenerationAnalysisRunsSeedPredictionDatapackScanAndChunkOverlayInIsolation()
    {
        var instanceDir = Path.Combine(_root, "inst-worldgen");
        var worldDir = Path.Combine(instanceDir, "saves", "DemoWorld");
        Directory.CreateDirectory(Path.Combine(worldDir, "datapacks"));
        Directory.CreateDirectory(Path.Combine(worldDir, "region"));

        // 构造真实 level.dat（含 WorldGenSettings.seed、Version.Name 与 DataPacks.Enabled）
        var enabledList = NbtTag.List("Enabled", NbtTagType.String);
        enabledList.AddTo(NbtTag.Of(NbtTagType.String, string.Empty, "vanilla"));
        enabledList.AddTo(NbtTag.Of(NbtTagType.String, string.Empty, "file/custom_biomes.zip"));

        var dataTag = NbtTag.Compound("Data");
        dataTag.Add("LevelName", NbtTagType.String, "DemoWorld");
        dataTag.Add(NbtTag.Compound("Version").Add("Name", NbtTagType.String, "1.21.4"));
        dataTag.Add(NbtTag.Compound("WorldGenSettings").Add("seed", NbtTagType.Long, 42424242L));
        dataTag.Add(NbtTag.Compound("DataPacks").Add(enabledList));

        var rootTag = NbtTag.Compound().Add(dataTag);
        NbtFile.WriteFile(Path.Combine(worldDir, "level.dat"), rootTag, NbtCompression.Gzip);

        // 构造含 worldgen 覆盖的数据包 ZIP
        var dpZip = Path.Combine(worldDir, "datapacks", "custom_biomes.zip");
        using (var archive = ZipFile.Open(dpZip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("data/custom/worldgen/biome/amber_forest.json");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("{\"temperature\":0.7}");
        }

        // 构造含 1 个已生成区块 (0,0) 的 .mca Region 头
        var regionBytes = new byte[8192];
        regionBytes[2] = 2; // sectorOffset = 2
        regionBytes[3] = 1; // sectorCount = 1
        await File.WriteAllBytesAsync(Path.Combine(worldDir, "region", "r.0.0.mca"), regionBytes);

        var gateways = new AdditionRuntimeGateways
        {
            Instances = new TestInstanceGateway("inst-wg", instanceDir),
            Archive = new HostManagedArchiveGateway(),
        };
        await using var harness = CreateRuntimeHarness(gateways);
        var id = harness.InstallFeature("ecl.world-generation-analysis", "ECL.WorldGenerationAnalysis.dll",
        [
            new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", false, "meta"),
            new(AdditionCapabilityCatalog.InstanceFilesList, "1.0.0", false, "list"),
            new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", false, "read"),
            new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", false, "stream"),
            new(AdditionCapabilityCatalog.ArchiveRead, "1.0.0", false, "archive"),
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", false, "self-r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", false, "self-w"),
        ]);

        var seedRes = await harness.ExecuteAsync(id, "seed.analyze", JsonSerializer.Serialize(new { seed = "ecl-test-seed", minecraftVersion = "1.21.4" }, EclJson.Default));
        Assert.True(seedRes.IsSuccess, seedRes.Error?.Message);
        using (var doc = JsonDocument.Parse(seedRes.Value!))
        {
            Assert.Equal("ExactSupport", doc.RootElement.GetProperty("analysis").GetProperty("supportStatus").GetString());
            Assert.True(doc.RootElement.GetProperty("analysis").GetProperty("structures").GetArrayLength() > 0);
            var uiValidation = NativeUiValidator.Validate(doc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(uiValidation.IsSuccess, uiValidation.Error?.Message);
        }

        // 未支持版本明确返回 Unsupported
        var unsupported = await harness.ExecuteAsync(id, "seed.analyze", JsonSerializer.Serialize(new { seed = "123", minecraftVersion = "1.7.10-modded" }, EclJson.Default));
        Assert.True(unsupported.IsSuccess);
        Assert.Contains("Unsupported", unsupported.Value!, StringComparison.Ordinal);

        // 从 level.dat 读取种子并检测自定义数据包降级
        var worldRes = await harness.ExecuteAsync(id, "world.inspect-seed", JsonSerializer.Serialize(new { instanceId = "inst-wg", worldName = "DemoWorld" }, EclJson.Default));
        Assert.True(worldRes.IsSuccess, worldRes.Error?.Message);
        Assert.Contains("42424242", worldRes.Value!, StringComparison.Ordinal);
        Assert.Contains("LimitedSupport", worldRes.Value!, StringComparison.Ordinal);

        // 数据包静态扫描
        var dpRes = await harness.ExecuteAsync(id, "datapack.analyze", JsonSerializer.Serialize(new { instanceId = "inst-wg", worldName = "DemoWorld" }, EclJson.Default));
        Assert.True(dpRes.IsSuccess, dpRes.Error?.Message);
        Assert.Contains("\"hasWorldGenOverrides\":true", dpRes.Value!, StringComparison.Ordinal);

        // 与已生成区块叠加对比
        var overlayRes = await harness.ExecuteAsync(id, "overlay.compare", JsonSerializer.Serialize(new { instanceId = "inst-wg", worldName = "DemoWorld", seed = "42424242", minecraftVersion = "1.21.4" }, EclJson.Default));
        Assert.True(overlayRes.IsSuccess, overlayRes.Error?.Message);
        Assert.Contains("\"generatedChunkCount\":1", overlayRes.Value!, StringComparison.Ordinal);

        // 精确 Java LCG 史莱姆区块扫描 + Native UI MapView 校验
        var slimeRes = await harness.ExecuteAsync(id, "slime.check", JsonSerializer.Serialize(new { seed = "42424242", centerChunkX = 0, centerChunkZ = 0, radiusChunks = 4 }, EclJson.Default));
        Assert.True(slimeRes.IsSuccess, slimeRes.Error?.Message);
        using (var slimeDoc = JsonDocument.Parse(slimeRes.Value!))
        {
            Assert.True(slimeDoc.RootElement.GetProperty("slimeChunkCount").GetInt32() > 0);
            var uiValidation = NativeUiValidator.Validate(slimeDoc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(uiValidation.IsSuccess, uiValidation.Error?.Message);
        }

        // 1.9+ 128 要塞同心环坐标估算
        var strongholdRes = await harness.ExecuteAsync(id, "stronghold.estimate", JsonSerializer.Serialize(new { seed = "42424242", maxCount = 9 }, EclJson.Default));
        Assert.True(strongholdRes.IsSuccess, strongholdRes.Error?.Message);
        using (var shDoc = JsonDocument.Parse(strongholdRes.Value!))
        {
            var shArr = shDoc.RootElement.GetProperty("strongholds");
            Assert.Equal(9, shArr.GetArrayLength());
            Assert.Equal(1, shArr[0].GetProperty("ring").GetInt32());
            Assert.Equal(2, shArr[3].GetProperty("ring").GetInt32());
        }

        // 主世界 <-> 下界传送门坐标精确换算
        var portalRes = await harness.ExecuteAsync(id, "portal.link", JsonSerializer.Serialize(new { sourceDimension = "overworld", blockX = 800, blockY = 70, blockZ = -160 }, EclJson.Default));
        Assert.True(portalRes.IsSuccess, portalRes.Error?.Message);
        using (var pDoc = JsonDocument.Parse(portalRes.Value!))
        {
            Assert.Equal("the_nether", pDoc.RootElement.GetProperty("targetDimension").GetString());
            Assert.Equal(100, pDoc.RootElement.GetProperty("target").GetProperty("x").GetInt32());
            Assert.Equal(-20, pDoc.RootElement.GetProperty("target").GetProperty("z").GetInt32());
        }
    }

    [Fact]
    public async Task AiAgentRuntimeEnforcesDagAcyclicityReadBeforeWriteBaselineConflictAndChangeSetReview()
    {
        await using var harness = CreateRuntimeHarness();
        var id = harness.InstallFeature("ecl.ai-agent-runtime", "ECL.AiAgentRuntime.dll",
        [
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", true, "r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", true, "w"),
            new(AdditionCapabilityCatalog.EventsPublish, "1.0.0", false, "ev"),
        ]);

        // 1. 拒绝未登记工具
        var badTool = await harness.ExecuteAsync(id, "plan.create", JsonSerializer.Serialize(new
        {
            goal = "test",
            steps = new[] { new { id = "s1", toolId = "shell.exec_arbitrary", resourceKey = "x" } },
        }, EclJson.Default));
        Assert.False(badTool.IsSuccess);
        Assert.Equal("agent_runtime.tool_unregistered", badTool.Error!.Code);

        // 2. 拒绝循环依赖 DAG
        var cyclic = await harness.ExecuteAsync(id, "plan.create", JsonSerializer.Serialize(new
        {
            goal = "cycle",
            steps = new[]
            {
                new { id = "a", toolId = "instance.read_file", resourceKey = "options.txt", dependsOn = new[] { "b" } },
                new { id = "b", toolId = "instance.read_file", resourceKey = "options.txt", dependsOn = new[] { "a" } },
            },
        }, EclJson.Default));
        Assert.False(cyclic.IsSuccess);
        Assert.Equal("agent_runtime.dag_cycle_detected", cyclic.Error!.Code);

        // 3. 拒绝未先读取就写入（Read-Before-Write）
        var writeOnlyPlan = await harness.ExecuteAsync(id, "plan.create", JsonSerializer.Serialize(new
        {
            goal = "write without read",
            steps = new[] { new { id = "w1", toolId = "instance.propose_config_edit", resourceKey = "options.txt" } },
        }, EclJson.Default));
        Assert.True(writeOnlyPlan.IsSuccess, writeOnlyPlan.Error?.Message);
        var writeOnlyPlanId = JsonDocument.Parse(writeOnlyPlan.Value!).RootElement.GetProperty("plan").GetProperty("planId").GetString()!;

        var rbwFail = await harness.ExecuteAsync(id, "task.dispatch", JsonSerializer.Serialize(new { planId = writeOnlyPlanId, stepId = "w1" }, EclJson.Default));
        Assert.False(rbwFail.IsSuccess);
        Assert.Equal("agent_runtime.read_before_write_violation", rbwFail.Error!.Code);

        // 4. 完整 Read -> Propose (PendingApproval) -> Approve -> Verified & Checkpoint Pause/Resume
        var validPlanRes = await harness.ExecuteAsync(id, "plan.create", JsonSerializer.Serialize(new { goal = "update fov" }, EclJson.Default));
        Assert.True(validPlanRes.IsSuccess, validPlanRes.Error?.Message);
        var planId = JsonDocument.Parse(validPlanRes.Value!).RootElement.GetProperty("plan").GetProperty("planId").GetString()!;

        var readStep = await harness.ExecuteAsync(id, "task.dispatch", JsonSerializer.Serialize(new { planId, stepId = "step-read", observedContent = "fov:0.5" }, EclJson.Default));
        Assert.True(readStep.IsSuccess, readStep.Error?.Message);

        // 基线指纹漂移必须报 Conflict
        var conflictStep = await harness.ExecuteAsync(id, "task.dispatch", JsonSerializer.Serialize(new
        {
            planId,
            stepId = "step-propose",
            currentResourceSha256 = new string('f', 64),
        }, EclJson.Default));
        Assert.False(conflictStep.IsSuccess);
        Assert.Equal("agent_runtime.baseline_conflict", conflictStep.Error!.Code);

        // 重新建计划走正常审批流
        var plan2Res = await harness.ExecuteAsync(id, "plan.create", JsonSerializer.Serialize(new { goal = "approve flow" }, EclJson.Default));
        var plan2Id = JsonDocument.Parse(plan2Res.Value!).RootElement.GetProperty("plan").GetProperty("planId").GetString()!;
        await harness.ExecuteAsync(id, "task.dispatch", JsonSerializer.Serialize(new { planId = plan2Id, stepId = "step-read", observedContent = "fov:0.5" }, EclJson.Default));
        var proposeRes = await harness.ExecuteAsync(id, "task.dispatch", JsonSerializer.Serialize(new { planId = plan2Id, stepId = "step-propose", approved = false, beforeContent = "fov:0.5", afterContent = "fov:0.7" }, EclJson.Default));
        Assert.True(proposeRes.IsSuccess, proposeRes.Error?.Message);
        var csId = JsonDocument.Parse(proposeRes.Value!).RootElement.GetProperty("changeSet").GetProperty("changeSetId").GetString()!;

        var approveRes = await harness.ExecuteAsync(id, "changeset.review", JsonSerializer.Serialize(new { changeSetId = csId, decision = "approve" }, EclJson.Default));
        Assert.True(approveRes.IsSuccess, approveRes.Error?.Message);
        Assert.Contains("\"status\":\"Verified\"", approveRes.Value!, StringComparison.Ordinal);

        var pauseRes = await harness.ExecuteAsync(id, "checkpoint.manage", JsonSerializer.Serialize(new { planId = plan2Id, action = "inspect" }, EclJson.Default));
        Assert.True(pauseRes.IsSuccess, pauseRes.Error?.Message);
        Assert.Contains("checkpoints/", pauseRes.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EclAiSupportsThreeModesConversationIsolationSecretRejectionAndStandaloneDiagnostic()
    {
        await using var harness = CreateRuntimeHarness();
        var id = harness.InstallFeature("ecl.ai", "ECL.Ai.dll",
        [
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", true, "r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", true, "w"),
            new(AdditionCapabilityCatalog.AdditionsDataRead, "1.0.0", false, "kb") { Targets = ["ecl.diagnostic-knowledge-base"] },
        ]);

        // 1. 拒绝明文 API Key 传入扩展配置
        var secretReject = await harness.ExecuteAsync(id, "provider.configure", JsonSerializer.Serialize(new
        {
            providerId = "remote-test",
            kind = "remote",
            rawApiKey = "sk-should-be-rejected",
        }, EclJson.Default));
        Assert.False(secretReject.IsSuccess);
        Assert.Equal("ai.secret_rejected", secretReject.Error!.Code);

        // 2. 独立对话隔离 + 显式 Shared Knowledge + Request Inspector
        var skRes = await harness.ExecuteAsync(id, "shared-knowledge.upsert", JsonSerializer.Serialize(new { title = "我的主机配置", content = "Java 21 + 8GB RAM" }, EclJson.Default));
        Assert.True(skRes.IsSuccess, skRes.Error?.Message);

        var inspectWithoutSk = await harness.ExecuteAsync(id, "request.inspect", JsonSerializer.Serialize(new { mode = "chat", prompt = "你好", includeSharedKnowledge = false }, EclJson.Default));
        Assert.True(inspectWithoutSk.IsSuccess);
        Assert.Contains("\"credentialsExposedToModel\":false", inspectWithoutSk.Value!, StringComparison.Ordinal);
        Assert.Contains("\"includedSharedKnowledgeIds\":[]", inspectWithoutSk.Value!, StringComparison.Ordinal);

        var inspectWithSk = await harness.ExecuteAsync(id, "request.inspect", JsonSerializer.Serialize(new { mode = "chat", prompt = "你好", includeSharedKnowledge = true }, EclJson.Default));
        Assert.True(inspectWithSk.IsSuccess);
        Assert.DoesNotContain("\"includedSharedKnowledgeIds\":[]", inspectWithSk.Value!, StringComparison.Ordinal);

        // 3. Diagnostic 模式在不安装 ecl.diagnostic-knowledge-base 时可独立工作
        var diagStandalone = await harness.ExecuteAsync(id, "chat.send", JsonSerializer.Serialize(new
        {
            mode = "diagnostic",
            prompt = "java.lang.UnsupportedClassVersionError: compiled by class file version 65.0",
        }, EclJson.Default));
        Assert.True(diagStandalone.IsSuccess, diagStandalone.Error?.Message);
        Assert.Contains("\"usedOptionalDiagnosticKnowledgeBase\":false", diagStandalone.Value!, StringComparison.Ordinal);
        Assert.Contains("UnsupportedClassVersionError", diagStandalone.Value!, StringComparison.Ordinal);

        // 4. 安装 ecl.diagnostic-knowledge-base 后自动增强诊断
        harness.InstallDataAdditionFromRepo("ecl.diagnostic-knowledge-base", Path.Combine(FindRepoRoot(), "additions", "diagnostic-knowledge-base", "data"));
        var diagEnriched = await harness.ExecuteAsync(id, "chat.send", JsonSerializer.Serialize(new
        {
            mode = "diagnostic",
            prompt = "java.lang.OutOfMemoryError: Java heap space",
        }, EclJson.Default));
        Assert.True(diagEnriched.IsSuccess, diagEnriched.Error?.Message);
        using var enrichedDoc = JsonDocument.Parse(diagEnriched.Value!);
        Assert.True(enrichedDoc.RootElement.GetProperty("usedOptionalDiagnosticKnowledgeBase").GetBoolean());
        Assert.Contains("JVM 内存不足", enrichedDoc.RootElement.GetProperty("reply").GetString() ?? string.Empty, StringComparison.Ordinal);

        // 5. 多模式崩溃特征识别（重复模组 + GLFW 显卡驱动 + 实体刻更新）
        var multiDiag = await harness.ExecuteAsync(id, "chat.send", JsonSerializer.Serialize(new
        {
            mode = "diagnostic",
            prompt = "DuplicateModsFoundException\nGLFW error 65542: WGL: The driver does not appear to support OpenGL\nTicking block entity",
        }, EclJson.Default));
        Assert.True(multiDiag.IsSuccess, multiDiag.Error?.Message);
        Assert.Contains("DuplicateModsFoundException", multiDiag.Value!, StringComparison.Ordinal);
        Assert.Contains("GLFW", multiDiag.Value!, StringComparison.Ordinal);
        Assert.Contains("Ticking Entity", multiDiag.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EclAiProbesOpenAiCompatibleBackendAndRunsLiveInferenceWithFallback()
    {
        var mockNetwork = new FakeAiNetworkGateway();
        await using var harness = CreateRuntimeHarness(new AdditionRuntimeGateways { Network = mockNetwork });
        var id = harness.InstallFeature("ecl.ai", "ECL.Ai.dll",
        [
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", true, "r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", true, "w"),
            new(AdditionCapabilityCatalog.NetworkHttpRequest, "1.0.0", false, "http") { Targets = ["https://api.openai.com"] },
        ]);

        var cfg = await harness.ExecuteAsync(id, "provider.configure", JsonSerializer.Serialize(new
        {
            providerId = "openai-mock",
            kind = "remote",
            endpointUrl = "https://api.openai.com/v1",
            modelName = "gpt-4.1-mini",
        }, EclJson.Default));
        Assert.True(cfg.IsSuccess, cfg.Error?.Message);

        var probe = await harness.ExecuteAsync(id, "provider.probe", JsonSerializer.Serialize(new { providerId = "openai-mock" }, EclJson.Default));
        Assert.True(probe.IsSuccess, probe.Error?.Message);
        using (var probeDoc = JsonDocument.Parse(probe.Value!))
        {
            Assert.True(probeDoc.RootElement.GetProperty("reachable").GetBoolean());
            Assert.Contains("gpt-4.1-mini", probeDoc.RootElement.GetProperty("discoveredModels").GetRawText(), StringComparison.Ordinal);
        }

        var liveChat = await harness.ExecuteAsync(id, "chat.send", JsonSerializer.Serialize(new
        {
            mode = "chat",
            prompt = "如何排查 Fabric 模组冲突？",
            liveInference = true,
        }, EclJson.Default));
        Assert.True(liveChat.IsSuccess, liveChat.Error?.Message);
        using (var chatDoc = JsonDocument.Parse(liveChat.Value!))
        {
            Assert.Equal("live-http", chatDoc.RootElement.GetProperty("inferenceSource").GetString());
            Assert.Contains("OpenAI 模拟实时回复", chatDoc.RootElement.GetProperty("reply").GetString() ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal(42, chatDoc.RootElement.GetProperty("tokenUsage").GetProperty("totalTokens").GetInt32());
        }
    }

    [Fact]
    public async Task MultiplayerEnforcesPrivateSessionsInvitesBoundsAndFiveClassModDiffWithTrustDatabase()
    {
        await using var harness = CreateRuntimeHarness();
        harness.InstallDataAdditionFromRepo("ecl.publisher-trust-database", Path.Combine(FindRepoRoot(), "additions", "publisher-trust-database", "data"));
        var id = harness.InstallFeature("ecl.multiplayer", "ECL.Multiplayer.dll",
        [
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", true, "r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", true, "w"),
            new(AdditionCapabilityCatalog.AdditionsDataRead, "1.0.0", false, "trust") { Targets = ["ecl.publisher-trust-database"] },
        ]);

        // 1. 私人会话创建、加入、版本校验、邀请撤销与关闭清理
        var createRes = await harness.ExecuteAsync(id, "session.create", JsonSerializer.Serialize(new { instanceId = "host-1", minecraftVersion = "1.21.4", loader = "fabric" }, EclJson.Default));
        Assert.True(createRes.IsSuccess, createRes.Error?.Message);
        using var createdDoc = JsonDocument.Parse(createRes.Value!);
        var sessionId = createdDoc.RootElement.GetProperty("session").GetProperty("sessionId").GetString()!;
        var token = createdDoc.RootElement.GetProperty("invite").GetProperty("token").GetString()!;
        Assert.StartsWith("eclmp_", token, StringComparison.Ordinal);

        var wrongVer = await harness.ExecuteAsync(id, "session.join", JsonSerializer.Serialize(new { token, peerName = "Alice", clientMinecraftVersion = "1.20.1" }, EclJson.Default));
        Assert.False(wrongVer.IsSuccess);
        Assert.Equal("multiplayer.version_mismatch", wrongVer.Error!.Code);

        var joinOk = await harness.ExecuteAsync(id, "session.join", JsonSerializer.Serialize(new { token, peerName = "Alice", clientMinecraftVersion = "1.21.4" }, EclJson.Default));
        Assert.True(joinOk.IsSuccess, joinOk.Error?.Message);

        var revoke = await harness.ExecuteAsync(id, "invite.revoke", JsonSerializer.Serialize(new { token }, EclJson.Default));
        Assert.True(revoke.IsSuccess);

        var joinAfterRevoke = await harness.ExecuteAsync(id, "session.join", JsonSerializer.Serialize(new { token, peerName = "Bob", clientMinecraftVersion = "1.21.4" }, EclJson.Default));
        Assert.False(joinAfterRevoke.IsSuccess);
        Assert.Equal("multiplayer.invite_revoked", joinAfterRevoke.Error!.Code);

        // 2. 5 类模组差异分类 + Publisher Trust Database 撤销识别
        var validSha = new string('a', 64);
        var revokedSha = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef";
        var diffRes = await harness.ExecuteAsync(id, "mods.diff", JsonSerializer.Serialize(new
        {
            hostMods = new object[]
            {
                new { modId = "fabric-api", version = "0.110.0", sha256 = validSha, projectId = "P7dR8mSH", sourceOrigin = "https://cdn.modrinth.com" },
                new { modId = "manual-mod", version = "1.0.0", projectId = "custom-proj" },
                new { modId = "unknown-mod", version = "1.0.0" },
                new { modId = "revoked-mod", version = "1.0.0", sha256 = revokedSha, projectId = "ecl-sample-revoked-mod", sourceOrigin = "https://cdn.modrinth.com" },
                new { modId = "sodium", version = "0.6.5", sha256 = validSha },
            },
            localMods = new object[]
            {
                new { modId = "sodium", version = "0.6.0", sha256 = new string('b', 64) },
                new { modId = "iris", version = "1.8.0", side = "client" },
            },
        }, EclJson.Default));
        Assert.True(diffRes.IsSuccess, diffRes.Error?.Message);
        using (var diffDoc = JsonDocument.Parse(diffRes.Value!))
        {
            Assert.True(diffDoc.RootElement.GetProperty("publisherTrustDatabaseAvailable").GetBoolean());
            var summary = diffDoc.RootElement.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("classA").GetInt32());
            Assert.Equal(1, summary.GetProperty("classB").GetInt32());
            Assert.Equal(2, summary.GetProperty("classC").GetInt32()); // unknown-mod + revoked-mod
            Assert.Equal(1, summary.GetProperty("classD").GetInt32());
            Assert.Equal(1, summary.GetProperty("classE").GetInt32());
        }

        // 3. 不可信对端恶意路径模组 ID 拒绝
        var badModId = await harness.ExecuteAsync(id, "mods.diff", JsonSerializer.Serialize(new
        {
            hostMods = new[] { new { modId = "../escape", version = "1.0" } },
        }, EclJson.Default));
        Assert.False(badModId.IsSuccess);
        Assert.Equal("multiplayer.manifest_entry_invalid", badModId.Error!.Code);

        var close = await harness.ExecuteAsync(id, "session.close", JsonSerializer.Serialize(new { sessionId }, EclJson.Default));
        Assert.True(close.IsSuccess);

        // 4. 切换真实局域网 TCP 传输适配器 + 心跳探测 + 移出成员 + 套接字关闭释放
        var sw = await harness.ExecuteAsync(id, "transport.switch", JsonSerializer.Serialize(new { adapterId = "lan-tcp" }, EclJson.Default));
        Assert.True(sw.IsSuccess, sw.Error?.Message);
        Assert.Contains("\"adapterId\":\"lan-tcp\"", sw.Value!, StringComparison.Ordinal);

        var lanCreate = await harness.ExecuteAsync(id, "session.create", JsonSerializer.Serialize(new
        {
            instanceId = "host-lan",
            minecraftVersion = "1.21.4",
            loader = "fabric",
            localGamePort = 0,
        }, EclJson.Default));
        Assert.True(lanCreate.IsSuccess, lanCreate.Error?.Message);
        using var lanDoc = JsonDocument.Parse(lanCreate.Value!);
        var lanSessionId = lanDoc.RootElement.GetProperty("session").GetProperty("sessionId").GetString()!;
        var lanToken = lanDoc.RootElement.GetProperty("invite").GetProperty("token").GetString()!;
        var boundPort = lanDoc.RootElement.GetProperty("session").GetProperty("endpoint").GetProperty("port").GetInt32();
        Assert.True(boundPort > 0);
        Assert.Contains(".", lanToken, StringComparison.Ordinal); // HMAC signed token

        Assert.True((await harness.ExecuteAsync(id, "session.join", JsonSerializer.Serialize(new { token = lanToken, peerName = "Charlie", clientMinecraftVersion = "1.21.4" }, EclJson.Default))).IsSuccess);

        var hb = await harness.ExecuteAsync(id, "session.heartbeat", JsonSerializer.Serialize(new { sessionId = lanSessionId, peerName = "Charlie" }, EclJson.Default));
        Assert.True(hb.IsSuccess, hb.Error?.Message);
        Assert.Contains("\"endpointActive\":true", hb.Value!, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"Online\"", hb.Value!, StringComparison.Ordinal);

        var kick = await harness.ExecuteAsync(id, "session.kick", JsonSerializer.Serialize(new { sessionId = lanSessionId, peerName = "Charlie", reason = "测试移出" }, EclJson.Default));
        Assert.True(kick.IsSuccess, kick.Error?.Message);
        Assert.Contains("\"kicked\":true", kick.Value!, StringComparison.Ordinal);

        var lanClose = await harness.ExecuteAsync(id, "session.close", JsonSerializer.Serialize(new { sessionId = lanSessionId }, EclJson.Default));
        Assert.True(lanClose.IsSuccess, lanClose.Error?.Message);

        var hbAfterClose = await harness.ExecuteAsync(id, "session.heartbeat", JsonSerializer.Serialize(new { sessionId = lanSessionId }, EclJson.Default));
        Assert.True(hbAfterClose.IsSuccess, hbAfterClose.Error?.Message);
        Assert.Contains("\"endpointActive\":false", hbAfterClose.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShaderStudioAnalyzesGlslCyclesListsFreeScenesRendersModel3dAndRejectsBCComposition()
    {
        var instanceDir = Path.Combine(_root, "inst-shader");
        Directory.CreateDirectory(Path.Combine(instanceDir, "shaderpacks"));
        var packZip = Path.Combine(instanceDir, "shaderpacks", "sample-shader.zip");
        using (var archive = ZipFile.Open(packZip, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("shaders/shaders.properties").Open()))
            {
                w.Write("shadow.enabled=true\nprofile.LOW=SHADOW_MAP_RESOLUTION=1024 !BLOOM\nprofile.HIGH=SHADOW_MAP_RESOLUTION=2048 BLOOM\nsliders=SHADOW_MAP_RESOLUTION\niris.features.optional=SEPARATE_HARDWARE_SAMPLERS\n");
            }

            using (var w = new StreamWriter(archive.CreateEntry("shaders/gbuffers_terrain.fsh").Open()))
            {
                w.Write("#version 150\n#include \"a.glsl\"\n#define SHADOW_MAP_RESOLUTION 2048 // [512 1024 2048 4096]\n//#define BLOOM\nuniform float worldTime;\nvoid main(){ /* colortex0 */ }");
            }

            using (var w = new StreamWriter(archive.CreateEntry("shaders/a.glsl").Open()))
            {
                w.Write("#include \"b.glsl\"\n");
            }

            using (var w = new StreamWriter(archive.CreateEntry("shaders/b.glsl").Open()))
            {
                w.Write("#include \"a.glsl\"\n");
            }
        }

        var gateways = new AdditionRuntimeGateways
        {
            Instances = new TestInstanceGateway("inst-sh", instanceDir),
            Archive = new HostManagedArchiveGateway(),
        };
        await using var harness = CreateRuntimeHarness(gateways);
        var id = harness.InstallFeature("ecl.shader-studio", "ECL.ShaderStudio.dll",
        [
            new(AdditionCapabilityCatalog.ArchiveRead, "1.0.0", true, "arch"),
            new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", false, "stream"),
            new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", false, "meta"),
        ]);

        var scenes = await harness.ExecuteAsync(id, "scenes.list");
        Assert.True(scenes.IsSuccess);
        Assert.Contains("\"allOfficialScenesFree\":true", scenes.Value!, StringComparison.Ordinal);
        Assert.Contains("standard-natural", scenes.Value!, StringComparison.Ordinal);
        Assert.Contains("biome-snowy-taiga", scenes.Value!, StringComparison.Ordinal);

        var inspect = await harness.ExecuteAsync(id, "pack.inspect", JsonSerializer.Serialize(new
        {
            archiveScope = "instance",
            instanceId = "inst-sh",
            archiveRelativePath = "shaderpacks/sample-shader.zip",
        }, EclJson.Default));
        Assert.True(inspect.IsSuccess, inspect.Error?.Message);
        using (var doc = JsonDocument.Parse(inspect.Value!))
        {
            var analysis = doc.RootElement.GetProperty("analysis");
            Assert.True(analysis.GetProperty("includeCycles").GetArrayLength() >= 1);
            Assert.Contains("gbuffers_terrain", analysis.GetProperty("passes").GetRawText(), StringComparison.Ordinal);
            Assert.Contains("LOW", doc.RootElement.GetProperty("properties").GetProperty("profiles").GetRawText(), StringComparison.Ordinal);
            Assert.Contains("SHADOW_MAP_RESOLUTION", doc.RootElement.GetProperty("configurableOptions").GetRawText(), StringComparison.Ordinal);
            Assert.True(doc.RootElement.GetProperty("compatibilityMatrix").GetProperty("irisCompatible").GetBoolean());
            var uiValidation = NativeUiValidator.Validate(doc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(uiValidation.IsSuccess, uiValidation.Error?.Message);
        }

        // pack.options 解析配置滑块与兼容矩阵
        var optionsRes = await harness.ExecuteAsync(id, "pack.options", JsonSerializer.Serialize(new
        {
            archiveScope = "instance",
            instanceId = "inst-sh",
            archiveRelativePath = "shaderpacks/sample-shader.zip",
        }, EclJson.Default));
        Assert.True(optionsRes.IsSuccess, optionsRes.Error?.Message);
        Assert.Contains("SHADOW_MAP_RESOLUTION", optionsRes.Value!, StringComparison.Ordinal);
        Assert.Contains("BLOOM", optionsRes.Value!, StringComparison.Ordinal);

        // ADR 0060：允许 C / A+C / A+B+C，拒绝 B+C
        Assert.True((await harness.ExecuteAsync(id, "composition.check", JsonSerializer.Serialize(new { mode = "A+B+C" }, EclJson.Default))).IsSuccess);
        var bc = await harness.ExecuteAsync(id, "composition.check", JsonSerializer.Serialize(new { mode = "B+C" }, EclJson.Default));
        Assert.False(bc.IsSuccess);
        Assert.Equal("shader_studio.bc_unsupported", bc.Error!.Code);

        // OpenGL / Vulkan 图形后端探测
        var renderProbe = await harness.ExecuteAsync(id, "render.probe", JsonSerializer.Serialize(new { preferredBackend = "auto" }, EclJson.Default));
        Assert.True(renderProbe.IsSuccess, renderProbe.Error?.Message);
        Assert.Contains("shaderPreviewSelection", renderProbe.Value!, StringComparison.Ordinal);
        Assert.Contains("general3DSelection", renderProbe.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublisherTrustDatabaseReaderValidatesSchemaAndDetectsTampering()
    {
        var additionsRoot = Path.Combine(_root, "additions-trust");
        var stateStore = new AdditionStateStore(Path.Combine(additionsRoot, "installed.json"));
        var dataStore = new AdditionDataStore(stateStore);
        var reader = new PublisherTrustDatabaseReader(dataStore);

        // 未安装时优雅返回失败（不崩溃）
        var missing = await reader.LoadAsync();
        Assert.False(missing.IsSuccess);
        Assert.Equal("additions.not_installed", missing.Error!.Code);

        // 安装真实仓库数据包
        InstallDataAddition(stateStore, additionsRoot, "ecl.publisher-trust-database", Path.Combine(FindRepoRoot(), "additions", "publisher-trust-database", "data"));
        var loaded = await reader.LoadAsync();
        Assert.True(loaded.IsSuccess, loaded.Error?.Message);
        Assert.Equal(1, loaded.Value!.Metadata.SchemaVersion);
        Assert.Equal("1.0.0", loaded.Value.Metadata.DatabaseVersion);

        var mojang = PublisherTrustDatabaseReader.Lookup(loaded.Value, publisherId: "mojang");
        Assert.Equal(PublisherTrustStatus.VerifiedReference, mojang.Status);

        var revoked = PublisherTrustDatabaseReader.Lookup(loaded.Value, sha256: "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef");
        Assert.Equal(PublisherTrustStatus.Revoked, revoked.Status);
        Assert.False(string.IsNullOrWhiteSpace(revoked.AdvisoryOrRevocationNote));

        // 篡改数据文件后 SHA-256 校验必须立即拦截
        var manifestPath = Path.Combine(additionsRoot, "installed", "ecl.publisher-trust-database", "1.0.0", "data", "manifest.json");
        await File.AppendAllTextAsync(manifestPath, " ");
        var tampered = await reader.LoadAsync();
        Assert.False(tampered.IsSuccess);
        Assert.Equal("additions.data_size_mismatch", tampered.Error!.Code);
    }

    [Fact]
    public async Task BrowserEnforcesFiveLayerProtectionRedirectChainXssSafeBlockPageProfilesAndM138SandboxGuard()
    {
        var mockExport = new FakeFileExportGateway();
        await using var harness = CreateRuntimeHarness(new AdditionRuntimeGateways { FileExport = mockExport });
        var id = harness.InstallFeature("ecl.browser", "ECL.Browser.dll",
        [
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", true, "r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", true, "w"),
            new(AdditionCapabilityCatalog.TempWorkspaceRead, "1.0.0", false, "tmp-r"),
            new(AdditionCapabilityCatalog.TempWorkspaceWrite, "1.0.0", false, "tmp-w"),
            new(AdditionCapabilityCatalog.FileExport, "1.0.0", false, "export"),
        ]);

        // 1. 通用互联网地址正常放行（不设 Minecraft 站点白名单）
        var normal = await harness.ExecuteAsync(id, "protection.evaluate", JsonSerializer.Serialize(new { url = "https://example.org/docs" }, EclJson.Default));
        Assert.True(normal.IsSuccess, normal.Error?.Message);
        Assert.Contains("\"allowed\":true", normal.Value!, StringComparison.Ordinal);

        // 2. 逐跳重定向链拦截恶意落点 + XSS 安全拦截页
        var redirectBlocked = await harness.ExecuteAsync(id, "protection.evaluate", JsonSerializer.Serialize(new
        {
            redirectChain = new[]
            {
                "https://example.org/go",
                "https://phishing-mc-login.invalid/steal?x=<script>alert(1)</script>",
            },
        }, EclJson.Default));
        Assert.True(redirectBlocked.IsSuccess, redirectBlocked.Error?.Message);
        using (var doc = JsonDocument.Parse(redirectBlocked.Value!))
        {
            Assert.False(doc.RootElement.GetProperty("allowed").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("checkedHops").GetInt32());
            var blocked = doc.RootElement.GetProperty("blockedAt");
            Assert.Equal("MaliciousContent", blocked.GetProperty("layer").GetString());
            var html = blocked.GetProperty("blockPageHtml").GetString()!;
            Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        }

        // 3. 运行时最低 Chromium M138+ 校验与禁止关闭沙箱
        var noSandbox = await harness.ExecuteAsync(id, "runtime.check", JsonSerializer.Serialize(new
        {
            detectedChromiumMajor = 138,
            chromiumFlags = new[] { "--no-sandbox" },
        }, EclJson.Default));
        Assert.False(noSandbox.IsSuccess);
        Assert.Equal("browser.sandbox_disable_forbidden", noSandbox.Error!.Code);

        var outdated = await harness.ExecuteAsync(id, "runtime.check", JsonSerializer.Serialize(new { detectedChromiumMajor = 130 }, EclJson.Default));
        Assert.True(outdated.IsSuccess);
        Assert.Contains("BlockedOutdatedRuntime", outdated.Value!, StringComparison.Ordinal);

        // 4. 下载路径遍历拒绝 + 禁止自动执行
        var badDownload = await harness.ExecuteAsync(id, "download.evaluate", JsonSerializer.Serialize(new { fileName = "..\\evil.exe" }, EclJson.Default));
        Assert.False(badDownload.IsSuccess);
        Assert.Equal("browser.download_path_unsafe", badDownload.Error!.Code);

        var jarDownload = await harness.ExecuteAsync(id, "download.evaluate", JsonSerializer.Serialize(new { fileName = "sodium.jar" }, EclJson.Default));
        Assert.True(jarDownload.IsSuccess);
        Assert.Contains("\"autoExecutionBlocked\":true", jarDownload.Value!, StringComparison.Ordinal);
        Assert.Contains("\"handoffToSecurityCenter\":true", jarDownload.Value!, StringComparison.Ordinal);

        // 5. Profile 隔离创建与站点权限控制
        var createProfile = await harness.ExecuteAsync(id, "profile.manage", JsonSerializer.Serialize(new { operation = "create", profileId = "work", displayName = "工作配置" }, EclJson.Default));
        Assert.True(createProfile.IsSuccess);
        Assert.Contains("\"activeProfileId\":\"work\"", createProfile.Value!, StringComparison.Ordinal);

        var perm = await harness.ExecuteAsync(id, "permissions.set", JsonSerializer.Serialize(new { origin = "https://example.org", permission = "camera", decision = "deny" }, EclJson.Default));
        Assert.True(perm.IsSuccess);
        Assert.Contains("\"defaultPolicy\":\"deny\"", perm.Value!, StringComparison.Ordinal);

        // 6. EasyList 规则列表批量导入、例外放行与恶意威胁独立性
        var importList = await harness.ExecuteAsync(id, "protection.import-list", JsonSerializer.Serialize(new
        {
            listId = "easylist-sample",
            sourceName = "EasyList Sample",
            license = "CC-BY-SA-3.0",
            layer = "advertisement",
            rawText = "! comment\n||adbanner.test.invalid^\n@@||safe.adbanner.test.invalid^\n##.ad-box\n",
        }, EclJson.Default));
        Assert.True(importList.IsSuccess, importList.Error?.Message);
        Assert.Contains("\"ruleCount\":2", importList.Value!, StringComparison.Ordinal);
        Assert.Contains("\"skippedCosmeticCount\":1", importList.Value!, StringComparison.Ordinal);

        var blockedAd = await harness.ExecuteAsync(id, "protection.evaluate", JsonSerializer.Serialize(new { url = "https://cdn.adbanner.test.invalid/slot.js" }, EclJson.Default));
        Assert.True(blockedAd.IsSuccess);
        Assert.Contains("\"allowed\":false", blockedAd.Value!, StringComparison.Ordinal);

        var allowedSub = await harness.ExecuteAsync(id, "protection.evaluate", JsonSerializer.Serialize(new { url = "https://safe.adbanner.test.invalid/logo.png" }, EclJson.Default));
        Assert.True(allowedSub.IsSuccess);
        Assert.Contains("\"allowed\":true", allowedSub.Value!, StringComparison.Ordinal);

        // 7. 多标签前进/后退导航与书签/阅读列表持久化（清理历史不误删书签）
        var openTab = await harness.ExecuteAsync(id, "tabs.manage", JsonSerializer.Serialize(new { operation = "open", url = "https://minecraft.wiki/" }, EclJson.Default));
        Assert.True(openTab.IsSuccess, openTab.Error?.Message);
        var tabId = JsonDocument.Parse(openTab.Value!).RootElement.GetProperty("activeTabId").GetString()!;

        var navTab = await harness.ExecuteAsync(id, "tabs.manage", JsonSerializer.Serialize(new { operation = "navigate", tabId, url = "https://modrinth.com/" }, EclJson.Default));
        Assert.True(navTab.IsSuccess, navTab.Error?.Message);
        Assert.Contains("\"canGoBack\":true", navTab.Value!, StringComparison.Ordinal);

        var backTab = await harness.ExecuteAsync(id, "tabs.manage", JsonSerializer.Serialize(new { operation = "back", tabId }, EclJson.Default));
        Assert.True(backTab.IsSuccess, backTab.Error?.Message);
        Assert.Contains("https://minecraft.wiki/", backTab.Value!, StringComparison.Ordinal);
        Assert.Contains("\"canGoForward\":true", backTab.Value!, StringComparison.Ordinal);

        var addBm = await harness.ExecuteAsync(id, "bookmarks.manage", JsonSerializer.Serialize(new { operation = "add", url = "https://minecraft.wiki/", title = "Minecraft Wiki" }, EclJson.Default));
        Assert.True(addBm.IsSuccess, addBm.Error?.Message);

        var clearHist = await harness.ExecuteAsync(id, "profile.manage", JsonSerializer.Serialize(new { operation = "clear", clearCategory = "history" }, EclJson.Default));
        Assert.True(clearHist.IsSuccess, clearHist.Error?.Message);
        var listBm = await harness.ExecuteAsync(id, "bookmarks.manage", JsonSerializer.Serialize(new { operation = "list" }, EclJson.Default));
        Assert.True(listBm.IsSuccess);
        Assert.Contains("Minecraft Wiki", listBm.Value!, StringComparison.Ordinal);

        // 8. 跨平台本机 Chromium 运行时探测 & 下载临时工作区暂存 + 安全导出
        var probeRes = await harness.ExecuteAsync(id, "runtime.probe");
        Assert.True(probeRes.IsSuccess, probeRes.Error?.Message);
        Assert.Contains("\"sandboxRequired\":true", probeRes.Value!, StringComparison.Ordinal);

        var commitDl = await harness.ExecuteAsync(id, "download.commit", JsonSerializer.Serialize(new
        {
            fileName = "iris-shader.jar",
            contentText = "fake-jar-bytes",
            exportToUser = true,
        }, EclJson.Default));
        Assert.True(commitDl.IsSuccess, commitDl.Error?.Message);
        Assert.Contains("\"exported\":true", commitDl.Value!, StringComparison.Ordinal);
        Assert.Contains("\"autoExecutionBlocked\":true", commitDl.Value!, StringComparison.Ordinal);
        Assert.Equal("iris-shader.jar", mockExport.LastSuggestedFileName);

        // 9. 默认搜索引擎为 Bing + 快捷前缀 + 自定义引擎切换 + 仍拦截危险协议
        var statusRes = await harness.ExecuteAsync(id, "status");
        Assert.True(statusRes.IsSuccess);
        Assert.Contains("\"defaultSearchEngineId\":\"bing\"", statusRes.Value!, StringComparison.Ordinal);

        var bingNav = await harness.ExecuteAsync(id, "navigate", JsonSerializer.Serialize(new { url = "Minecraft 史莱姆区块" }, EclJson.Default));
        Assert.True(bingNav.IsSuccess, bingNav.Error?.Message);
        Assert.Contains("https://www.bing.com/search?q=", bingNav.Value!, StringComparison.Ordinal);
        Assert.Contains("\"searchEngineId\":\"bing\"", bingNav.Value!, StringComparison.Ordinal);

        var shortcutNav = await harness.ExecuteAsync(id, "navigate", JsonSerializer.Serialize(new { url = "@mcw 末地传送门" }, EclJson.Default));
        Assert.True(shortcutNav.IsSuccess, shortcutNav.Error?.Message);
        Assert.Contains("https://zh.minecraft.wiki/w/Special:Search?search=", shortcutNav.Value!, StringComparison.Ordinal);

        var switchEngine = await harness.ExecuteAsync(id, "search.engine", JsonSerializer.Serialize(new { operation = "set", engineId = "duckduckgo" }, EclJson.Default));
        Assert.True(switchEngine.IsSuccess, switchEngine.Error?.Message);
        var ddgResolve = await harness.ExecuteAsync(id, "search.engine", JsonSerializer.Serialize(new { operation = "resolve", query = "fabric loader" }, EclJson.Default));
        Assert.True(ddgResolve.IsSuccess);
        Assert.Contains("https://duckduckgo.com/?q=fabric%20loader", ddgResolve.Value!, StringComparison.Ordinal);

        var jsBlocked = await harness.ExecuteAsync(id, "navigate", JsonSerializer.Serialize(new { url = "javascript:alert(1)" }, EclJson.Default));
        Assert.False(jsBlocked.IsSuccess);
        Assert.Equal("browser.url_invalid", jsBlocked.Error!.Code);
    }

    [Fact]
    public async Task RecipeExplorerBuildsL1ModpackIndexMergesL3RuntimeSnapshotAndCalculatesCraftingTree()
    {
        var instanceDir = Path.Combine(_root, "inst-recipes");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "kubejs", "server_scripts"));
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "kubejs", "server_scripts", "tweaks.js"), "// sample kubejs script");

        // 构造含原版标签/配方、中英文译名与自定义模组机器配方的 JAR
        var modJar = Path.Combine(instanceDir, "mods", "sample-tech.jar");
        using (var archive = ZipFile.Open(modJar, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("assets/minecraft/lang/zh_cn.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"block.minecraft.crafting_table\":\"工作台\",\"item.minecraft.oak_planks\":\"橡木木板\",\"item.minecraft.oak_log\":\"橡木原木\"}");
            }

            using (var w = new StreamWriter(archive.CreateEntry("assets/techmod/lang/zh_cn.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"item.techmod.iron_gear\":\"铁齿轮\"}");
            }

            using (var w = new StreamWriter(archive.CreateEntry("data/minecraft/tags/item/planks.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"values\":[\"minecraft:oak_planks\",\"minecraft:spruce_planks\"]}");
            }

            using (var w = new StreamWriter(archive.CreateEntry("data/minecraft/recipes/oak_planks.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"type\":\"minecraft:crafting_shapeless\",\"ingredients\":[{\"item\":\"minecraft:oak_log\"}],\"result\":{\"id\":\"minecraft:oak_planks\",\"count\":4}}");
            }

            using (var w = new StreamWriter(archive.CreateEntry("data/minecraft/recipes/crafting_table.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"type\":\"minecraft:crafting_shaped\",\"pattern\":[\"##\",\"##\"],\"key\":{\"#\":{\"tag\":\"minecraft:planks\"}},\"result\":{\"id\":\"minecraft:crafting_table\",\"count\":1}}");
            }

            using (var w = new StreamWriter(archive.CreateEntry("data/techmod/recipe/iron_gear.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"type\":\"techmod:pressing\",\"ingredients\":[{\"item\":\"minecraft:iron_ingot\",\"count\":4}],\"results\":[{\"id\":\"techmod:iron_gear\",\"count\":1}]}");
            }
        }

        var gateways = new AdditionRuntimeGateways
        {
            Instances = new TestInstanceGateway("inst-rec", instanceDir),
            Archive = new HostManagedArchiveGateway(),
        };
        await using var harness = CreateRuntimeHarness(gateways);
        var id = harness.InstallFeature("ecl.recipe-explorer", "ECL.RecipeExplorer.dll",
        [
            new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", true, "meta"),
            new(AdditionCapabilityCatalog.InstanceFilesList, "1.0.0", true, "list"),
            new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", true, "read"),
            new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", true, "stream"),
            new(AdditionCapabilityCatalog.ArchiveRead, "1.0.0", true, "archive"),
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", false, "self-r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", false, "self-w"),
        ]);

        // 1. L1 离线索引 + KubeJS 魔改检测提示
        var buildRes = await harness.ExecuteAsync(id, "index.build", JsonSerializer.Serialize(new { instanceId = "inst-rec" }, EclJson.Default));
        Assert.True(buildRes.IsSuccess, buildRes.Error?.Message);
        Assert.Contains("\"indexMode\":\"Static-L1-Offline\"", buildRes.Value!, StringComparison.Ordinal);
        Assert.Contains("\"hasKubeJsScripts\":true", buildRes.Value!, StringComparison.Ordinal);
        Assert.Contains("\"recipeCount\":3", buildRes.Value!, StringComparison.Ordinal);

        // 2. 中文检索 + JEI R（合成）+ JEI U（通过 #minecraft:planks 反查用途）
        var searchZh = await harness.ExecuteAsync(id, "recipe.search", JsonSerializer.Serialize(new { query = "铁齿轮" }, EclJson.Default));
        Assert.True(searchZh.IsSuccess, searchZh.Error?.Message);
        Assert.Contains("techmod:iron_gear", searchZh.Value!, StringComparison.Ordinal);

        var usesPlanks = await harness.ExecuteAsync(id, "recipe.uses", JsonSerializer.Serialize(new { itemId = "minecraft:oak_planks" }, EclJson.Default));
        Assert.True(usesPlanks.IsSuccess, usesPlanks.Error?.Message);
        Assert.Contains("minecraft:crafting_table", usesPlanks.Value!, StringComparison.Ordinal);

        // 3. EMI 递归合成树：2 个工作台 -> 8 块橡木木板 -> 2 个橡木原木
        var treeRes = await harness.ExecuteAsync(id, "recipe.tree", JsonSerializer.Serialize(new { itemId = "minecraft:crafting_table", count = 2 }, EclJson.Default));
        Assert.True(treeRes.IsSuccess, treeRes.Error?.Message);
        using (var treeDoc = JsonDocument.Parse(treeRes.Value!))
        {
            var raws = treeDoc.RootElement.GetProperty("rawMaterials");
            Assert.Equal(1, raws.GetArrayLength());
            Assert.Equal("minecraft:oak_log", raws[0].GetProperty("itemId").GetString());
            Assert.Equal(2, raws[0].GetProperty("totalCount").GetInt64());
        }

        // 4. L3 运行时快照导入：移除原版工作台配方并替换为 KubeJS 魔改配方
        var l3Snapshot = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            minecraftVersion = "1.21.4",
            loader = "neoforge",
            removedRecipeIds = new[] { "minecraft:crafting_table" },
            recipes = new[]
            {
                new
                {
                    recipeId = "kubejs:hardcore_crafting_table",
                    recipeType = "minecraft:crafting_shaped",
                    inputs = new[]
                    {
                        new { itemOrTag = "#minecraft:planks", count = 4 },
                        new { itemOrTag = "techmod:iron_gear", count = 1 },
                    },
                    outputs = new[] { new { itemId = "minecraft:crafting_table", count = 1 } },
                },
            },
        }, EclJson.Default);

        var importRes = await harness.ExecuteAsync(id, "snapshot.import", JsonSerializer.Serialize(new { snapshotJson = l3Snapshot }, EclJson.Default));
        Assert.True(importRes.IsSuccess, importRes.Error?.Message);
        Assert.Contains("\"indexMode\":\"Hybrid-L3-RuntimeVerified\"", importRes.Value!, StringComparison.Ordinal);
        Assert.Contains("\"removedRecipes\":1", importRes.Value!, StringComparison.Ordinal);

        // L3 生效后，工作台合成查询与合成树立即反映魔改后的铁齿轮原料
        var lookupL3 = await harness.ExecuteAsync(id, "recipe.lookup", JsonSerializer.Serialize(new { itemId = "minecraft:crafting_table" }, EclJson.Default));
        Assert.True(lookupL3.IsSuccess, lookupL3.Error?.Message);
        Assert.Contains("kubejs:hardcore_crafting_table", lookupL3.Value!, StringComparison.Ordinal);
        Assert.Contains("\"sourceKind\":\"runtime-snapshot\"", lookupL3.Value!, StringComparison.Ordinal);

        var treeL3 = await harness.ExecuteAsync(id, "recipe.tree", JsonSerializer.Serialize(new { itemId = "minecraft:crafting_table", count = 1 }, EclJson.Default));
        Assert.True(treeL3.IsSuccess, treeL3.Error?.Message);
        Assert.Contains("minecraft:iron_ingot", treeL3.Value!, StringComparison.Ordinal);

        // 5. bridge.spec 输出 L3 协议规范
        var bridgeSpec = await harness.ExecuteAsync(id, "bridge.spec");
        Assert.True(bridgeSpec.IsSuccess);
        Assert.Contains(".ecl/recipe-snapshot.json", bridgeSpec.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecipeExplorerHandlesLegacy112CleanroomAnd1710BatchedScanningJerJedCofhModularMachineryAndOres()
    {
        var instanceDir = Path.Combine(_root, "inst-greedy-112");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "scripts", "nested"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "groovy", "postInit"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "cofh", "world"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "jeresources"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "justenoughdimensions"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "modularmachinery", "recipes"));

        await File.WriteAllTextAsync(Path.Combine(instanceDir, "scripts", "nested", "custom.zs"), "recipes.remove(<minecraft:crafting_table>);");
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "groovy", "postInit", "tweaks.groovy"), "// cleanroom groovy");

        // 构造 3 个 1.12.2 风格模组 JAR（验证分批索引 batchSize=2、assets/*/recipes/、_constants.json、forge:ore_shaped、.lang、loot_tables 与暮色森林维度推断）
        var mod1 = Path.Combine(instanceDir, "mods", "alpha-1.12.2.jar");
        using (var archive = ZipFile.Open(mod1, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("assets/alphamod/lang/zh_CN.lang").Open(), Encoding.UTF8))
            {
                w.Write("item.steel_ingot.name=钢锭\ntile.foundry.name=铸造炉\n");
            }

            using (var w = new StreamWriter(archive.CreateEntry("assets/alphamod/recipes/_constants.json").Open(), Encoding.UTF8))
            {
                w.Write("[{\"name\":\"PLANK\",\"ingredient\":{\"type\":\"forge:ore_dict\",\"ore\":\"plankWood\"}}]");
            }

            using (var w = new StreamWriter(archive.CreateEntry("assets/alphamod/recipes/foundry.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"type\":\"forge:ore_shaped\",\"pattern\":[\"PPP\",\"P P\",\"PPP\"],\"key\":{\"P\":{\"item\":\"#PLANK\"}},\"result\":{\"item\":\"alphamod:foundry\",\"count\":1}}");
            }

            using (var w = new StreamWriter(archive.CreateEntry("assets/alphamod/loot_tables/entities/golem.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"pools\":[{\"entries\":[{\"type\":\"item\",\"name\":\"alphamod:steel_ingot\",\"weight\":5}]}]}");
            }
        }

        var mod2 = Path.Combine(instanceDir, "mods", "twilightforest-1.12.2.jar");
        using (var archive = ZipFile.Open(mod2, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("assets/twilightforest/lang/zh_cn.lang").Open(), Encoding.UTF8))
            {
                w.Write("item.ironwood.name=铁木锭\n");
            }
        }

        var mod3 = Path.Combine(instanceDir, "mods", "beta-1.12.2.jar");
        using (var archive = ZipFile.Open(mod3, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("assets/betamod/recipes/plate.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"type\":\"forge:ore_shapeless\",\"ingredients\":[{\"type\":\"forge:ore_dict\",\"ore\":\"ingotIron\"}],\"result\":{\"item\":\"betamod:iron_plate\",\"count\":2}}");
            }
        }

        // 构造真实 CoFH World、JER world-gen.json、JED dimensions.json 与 ModularMachinery 配方
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "cofh", "world", "04_greedycraft_ores.json"), """
        {
            "populate": {
                "manganese": {
                    "distribution": "uniform",
                    "generator": { "block": [{ "name": "additions:manganese_ore", "weight": 100 }], "cluster-size": 4 },
                    "min-height": 3,
                    "max-height": 36,
                    "dimension": { "restriction": "blacklist", "value": [-1, 1] }
                }
            }
        }
        """);

        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "jeresources", "world-gen.json"), """
        [
            { "block": "thermalfoundation:ore:6", "distrib": "5,0.0001;16,0.0042;28,0.0003;", "dim": "§f主世界" }
        ]
        """);

        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "justenoughdimensions", "dimensions.json"), """
        { "dimensions": [ { "dim": 103, "dimensiontype": { "name": "order_island" } } ] }
        """);

        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "modularmachinery", "recipes", "fallen_star.json"), """
        {
            "machine": "fallen_star",
            "registryName": "fallen_star_diamond",
            "recipeTime": 200,
            "requirements": [
                { "type": "item", "io-type": "input", "item": "minecraft:diamond_block" },
                { "type": "item", "io-type": "output", "item": "alphamod:steel_ingot", "amount": 4 }
            ]
        }
        """);

        var gateways = new AdditionRuntimeGateways
        {
            Instances = new TestInstanceGateway("inst-gc2", instanceDir),
            Archive = new HostManagedArchiveGateway(),
        };
        await using var harness = CreateRuntimeHarness(gateways);
        var id = harness.InstallFeature("ecl.recipe-explorer", "ECL.RecipeExplorer.dll",
        [
            new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", true, "meta"),
            new(AdditionCapabilityCatalog.InstanceFilesList, "1.0.0", true, "list"),
            new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", true, "read"),
            new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", true, "stream"),
            new(AdditionCapabilityCatalog.ArchiveRead, "1.0.0", true, "archive"),
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", false, "self-r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", false, "self-w"),
        ]);

        // 1. 分批扫描（batchSize = 2，3 个 JAR 分两批完成）
        var batch1 = await harness.ExecuteAsync(id, "index.build", JsonSerializer.Serialize(new
        {
            instanceId = "inst-gc2",
            minecraftVersion = "1.12.2",
            loader = "cleanroom",
            archiveOffset = 0,
            archiveBatchSize = 2,
        }, EclJson.Default));
        Assert.True(batch1.IsSuccess, batch1.Error?.Message);
        Assert.Contains("\"versionEra\":\"Legacy112\"", batch1.Value!, StringComparison.Ordinal);
        Assert.Contains("\"hasMoreArchives\":true", batch1.Value!, StringComparison.Ordinal);
        Assert.Contains("\"hasCraftTweakerScripts\":true", batch1.Value!, StringComparison.Ordinal);
        Assert.Contains("\"hasGroovyScripts\":true", batch1.Value!, StringComparison.Ordinal);

        var batch2 = await harness.ExecuteAsync(id, "index.build", JsonSerializer.Serialize(new
        {
            instanceId = "inst-gc2",
            minecraftVersion = "1.12.2",
            loader = "cleanroom",
            archiveOffset = 2,
            archiveBatchSize = 2,
        }, EclJson.Default));
        Assert.True(batch2.IsSuccess, batch2.Error?.Message);
        Assert.Contains("\"hasMoreArchives\":false", batch2.Value!, StringComparison.Ordinal);
        Assert.Contains("\"recipeCount\":3", batch2.Value!, StringComparison.Ordinal); // foundry + plate + modularmachinery

        // 2. 验证 JEI 3x3 格网、分类、村民交易与战利品表
        var cats = await harness.ExecuteAsync(id, "recipe.categories");
        Assert.True(cats.IsSuccess);
        Assert.Contains("modularmachinery:fallen_star", cats.Value!, StringComparison.Ordinal);
        Assert.Contains("ecl:villager_trading", cats.Value!, StringComparison.Ordinal);

        var lookupFoundry = await harness.ExecuteAsync(id, "recipe.lookup", JsonSerializer.Serialize(new { itemId = "alphamod:foundry" }, EclJson.Default));
        Assert.True(lookupFoundry.IsSuccess);
        Assert.Contains("\"layoutKind\":\"grid3x3\"", lookupFoundry.Value!, StringComparison.Ordinal);
        Assert.Contains("gridSlots", lookupFoundry.Value!, StringComparison.Ordinal);

        var trades = await harness.ExecuteAsync(id, "villager.trades", JsonSerializer.Serialize(new { query = "图书管理员" }, EclJson.Default));
        Assert.True(trades.IsSuccess);
        Assert.Contains("minecraft:enchanted_book", trades.Value!, StringComparison.Ordinal);

        var loot = await harness.ExecuteAsync(id, "loot.search", JsonSerializer.Serialize(new { query = "钢锭" }, EclJson.Default));
        Assert.True(loot.IsSuccess);
        Assert.Contains("alphamod:entities/golem", loot.Value!, StringComparison.Ordinal);

        // 3. 验证维度 DIM 指引（含 DIM 0/-1/1、暮色森林 DIM 7、JED DIM 103）与 JER/CoFH 矿物峰值
        var dims = await harness.ExecuteAsync(id, "dimension.guide");
        Assert.True(dims.IsSuccess);
        Assert.Contains("\"dimNumber\":7", dims.Value!, StringComparison.Ordinal);
        Assert.Contains("\"dimNumber\":103", dims.Value!, StringComparison.Ordinal);

        var ores = await harness.ExecuteAsync(id, "ore.guide", JsonSerializer.Serialize(new { dimNumber = 0 }, EclJson.Default));
        Assert.True(ores.IsSuccess);
        Assert.Contains("additions:manganese_ore", ores.Value!, StringComparison.Ordinal);
        Assert.Contains("thermalfoundation:ore@6", ores.Value!, StringComparison.Ordinal);
        Assert.Contains("\"bestY\":16", ores.Value!, StringComparison.Ordinal); // JER 实测峰值 Y=16
        Assert.Contains("\"bestY\":11", ores.Value!, StringComparison.Ordinal); // 1.12.2 原版钻石 Y=11

        // 4. 验证 1.7.10 老版本代际（Legacy1710）自动适配
        var legacy1710 = await harness.ExecuteAsync(id, "index.build", JsonSerializer.Serialize(new
        {
            instanceId = "inst-gc2",
            minecraftVersion = "1.7.10",
            loader = "forge",
            archiveOffset = 0,
            archiveBatchSize = 10,
        }, EclJson.Default));
        Assert.True(legacy1710.IsSuccess, legacy1710.Error?.Message);
        Assert.Contains("\"versionEra\":\"Legacy1710\"", legacy1710.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecipeExplorerSupportsCatalystIconsInWorldRecipesExtendedResourcesAndModularMachinery3DPreviewWithSchematicHandoff()
    {
        var instanceDir = Path.Combine(_root, "inst-nova-cross");
        Directory.CreateDirectory(Path.Combine(instanceDir, "mods"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "modularmachinery", "recipes"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "config", "modularmachinery", "machinery"));
        Directory.CreateDirectory(Path.Combine(instanceDir, "schematics"));

        // 最小合法 1x1 透明 PNG 字节（用于验证 JAR 内 JEI 分类催化器纹理提取）
        var samplePng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

        var modJar = Path.Combine(instanceDir, "mods", "thaum-and-vanilla-1.12.2.jar");
        using (var archive = ZipFile.Open(modJar, ZipArchiveMode.Create))
        {
            using (var s = archive.CreateEntry("assets/thaumcraft/textures/blocks/matrix_cost.png").Open())
            {
                s.Write(samplePng, 0, samplePng.Length);
            }

            using (var s = archive.CreateEntry("assets/minecraft/textures/blocks/crafting_table_front.png").Open())
            {
                s.Write(samplePng, 0, samplePng.Length);
            }

            using (var w = new StreamWriter(archive.CreateEntry("assets/novacraft/recipes/frame.json").Open(), Encoding.UTF8))
            {
                w.Write("{\"type\":\"minecraft:crafting_shaped\",\"pattern\":[\"###\",\"# #\",\"###\"],\"key\":{\"#\":{\"item\":\"minecraft:iron_ingot\"}},\"result\":{\"item\":\"novacraft:sim_frame\",\"count\":1}}");
            }
        }

        // Nova Engineering 风格模块化机械配方（含 RF/FE 能量、流体与气体消耗）
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "modularmachinery", "recipes", "biogenic_sim.json"), """
        {
            "machine": "biogenic_sim",
            "registryName": "biogenic_sim_cell",
            "recipeTime": 200,
            "requirements": [
                { "type": "item", "io-type": "input", "item": "novacraft:sim_frame", "amount": 2 },
                { "type": "energy", "io-type": "input", "energyPerTick": 400 },
                { "type": "fluid", "io-type": "input", "fluid": "lifeessence", "amount": 5000000 },
                { "type": "gas", "io-type": "input", "gas": "oxygen", "amount": 2000 },
                { "type": "item", "io-type": "output", "item": "novacraft:biogenic_core", "amount": 1 }
            ]
        }
        """);

        // Nova Engineering 风格模块化机械 3D 结构蓝图（覆盖单坐标、数组坐标、{min,max} 范围坐标、has-factory、selector-tag）
        await File.WriteAllTextAsync(Path.Combine(instanceDir, "config", "modularmachinery", "machinery", "biogenic_sim.json"), """
        {
            "registryname": "biogenic_sim",
            "localizedname": "§b生态模拟计算机",
            "color": "00E5FF",
            "has-factory": true,
            "factory-only": false,
            "parts": [
                {
                    "x": { "min": -1, "max": 1 },
                    "y": -1,
                    "z": { "min": -1, "max": 1 },
                    "elements": ["modularmachinery:blockcasing@0"],
                    "selector-tag": "base_casing"
                },
                {
                    "x": [-1, 1],
                    "y": 0,
                    "z": 0,
                    "elements": ["modularmachinery:blockinputbus@1", "modularmachinery:blockoutputbus@1"]
                },
                {
                    "x": 0,
                    "y": 1,
                    "z": 0,
                    "elements": ["minecraft:glass"]
                }
            ]
        }
        """);

        var gateways = new AdditionRuntimeGateways
        {
            Instances = new TestInstanceGateway("inst-nova", instanceDir),
            Archive = new HostManagedArchiveGateway(),
        };
        await using var harness = CreateRuntimeHarness(gateways);
        var id = harness.InstallFeature("ecl.recipe-explorer", "ECL.RecipeExplorer.dll",
        [
            new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", true, "meta"),
            new(AdditionCapabilityCatalog.InstanceFilesList, "1.0.0", true, "list"),
            new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", true, "read"),
            new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", true, "stream"),
            new(AdditionCapabilityCatalog.ArchiveRead, "1.0.0", true, "archive"),
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", false, "self-r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", false, "self-w"),
        ]);

        // 1. L1 离线索引：提取催化器图标、MM 配方能量/流体/气体消耗与 MM 3D 结构蓝图
        var buildRes = await harness.ExecuteAsync(id, "index.build", JsonSerializer.Serialize(new
        {
            instanceId = "inst-nova",
            minecraftVersion = "1.12.2",
            loader = "cleanroom",
            archiveOffset = 0,
            archiveBatchSize = 16,
        }, EclJson.Default));
        Assert.True(buildRes.IsSuccess, buildRes.Error?.Message);
        using (var bDoc = JsonDocument.Parse(buildRes.Value!))
        {
            Assert.Equal(1, bDoc.RootElement.GetProperty("machineBlueprintCount").GetInt32());
            Assert.True(bDoc.RootElement.GetProperty("catalystIconCount").GetInt32() >= 2);
        }

        // 验证 MM 配方卡片自动携带资源消耗（80000 RF、5000000 mB 流体、2000 mB 气体）与 3D 机器联动标志
        var mmLookup = await harness.ExecuteAsync(id, "recipe.lookup", JsonSerializer.Serialize(new { itemId = "novacraft:biogenic_core" }, EclJson.Default));
        Assert.True(mmLookup.IsSuccess, mmLookup.Error?.Message);
        using (var mmDoc = JsonDocument.Parse(mmLookup.Value!))
        {
            var recipe = mmDoc.RootElement.GetProperty("recipes")[0];
            Assert.True(recipe.GetProperty("hasMachineBlueprint").GetBoolean());
            Assert.Equal("biogenic_sim", recipe.GetProperty("machineId").GetString());
            var costs = recipe.GetProperty("resourceCosts");
            Assert.Equal(3, costs.GetArrayLength());
            Assert.Contains(costs.EnumerateArray(), c => c.GetProperty("kind").GetString() == "energy" && c.GetProperty("amount").GetDouble() == 80000);
            Assert.Contains(costs.EnumerateArray(), c => c.GetProperty("kind").GetString() == "fluid" && c.GetProperty("amount").GetDouble() == 5000000);
            Assert.Contains(costs.EnumerateArray(), c => c.GetProperty("kind").GetString() == "gas" && c.GetProperty("amount").GetDouble() == 2000);
        }

        // 2. L3 快照导入：覆盖神秘时代注魔源质、植物魔法魔力、自然灵气灵气消耗与世界内流体转化（in_world）
        var l3Snapshot = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            minecraftVersion = "1.12.2",
            loader = "cleanroom",
            recipes = new object[]
            {
                new
                {
                    recipeId = "thaumcraft:infusion_boots",
                    recipeType = "thaumcraft:infusion",
                    inputs = new[] { new { itemOrTag = "minecraft:leather_boots", count = 1 } },
                    outputs = new[] { new { itemId = "thaumcraft:traveller_boots", count = 1 } },
                    resourceCosts = new object[]
                    {
                        new { kind = "essentia", id = "thaumcraft:motus", label = "运动源质 (Motus)", amount = 32, unit = "Essentia", detail = "注魔不稳定度：中" },
                        new { kind = "instability", id = "instability", label = "不稳定度", amount = 4, unit = "Lv" },
                    },
                },
                new
                {
                    recipeId = "botania:manasteel_ingot",
                    recipeType = "botania:mana_infusion",
                    inputs = new[] { new { itemOrTag = "minecraft:iron_ingot", count = 1 } },
                    outputs = new[] { new { itemId = "botania:manasteel", count = 1 } },
                    resourceCosts = new object[]
                    {
                        new { kind = "mana", id = "botania:mana", label = "植物魔力", amount = 3000, unit = "Mana" },
                    },
                },
                new
                {
                    recipeId = "naturesaura:infused_iron",
                    recipeType = "naturesaura:altar",
                    inputs = new[] { new { itemOrTag = "minecraft:iron_ingot", count = 1 } },
                    outputs = new[] { new { itemId = "naturesaura:infused_iron", count = 1 } },
                    resourceCosts = new object[]
                    {
                        new { kind = "aura", id = "naturesaura:aura", label = "自然灵气", amount = 15000, unit = "Aura" },
                    },
                },
                new
                {
                    recipeId = "inworldcrafting:water_crystal",
                    recipeType = "inworldcrafting:fluid_to_item",
                    inputs = new[] { new { itemOrTag = "minecraft:quartz", count = 1 } },
                    outputs = new[] { new { itemId = "novacraft:aqua_crystal", count = 1 } },
                    inWorld = new
                    {
                        actionType = "fluid_drop",
                        mediumId = "minecraft:water",
                        mediumName = "水",
                        consumesMedium = false,
                        summary = "将下界石英投入水中等待转化（不消耗水源）",
                    },
                },
            },
        }, EclJson.Default);

        var snapRes = await harness.ExecuteAsync(id, "snapshot.import", JsonSerializer.Serialize(new { snapshotJson = l3Snapshot }, EclJson.Default));
        Assert.True(snapRes.IsSuccess, snapRes.Error?.Message);

        // 验证 JEI 分类催化器图标（神秘时代注魔矩阵 PNG Data URI + 催化器 ID）
        var catsRes = await harness.ExecuteAsync(id, "recipe.categories");
        Assert.True(catsRes.IsSuccess, catsRes.Error?.Message);
        using (var cDoc = JsonDocument.Parse(catsRes.Value!))
        {
            var cats = cDoc.RootElement.GetProperty("categories").EnumerateArray().ToList();
            var tcInfusion = Assert.Single(cats, c => c.GetProperty("categoryId").GetString() == "thaumcraft:infusion");
            Assert.Equal("thaumcraft:infusion_matrix", tcInfusion.GetProperty("catalystItemId").GetString());
            Assert.StartsWith("data:image/png;base64,", tcInfusion.GetProperty("iconDataUri").GetString(), StringComparison.Ordinal);

            var inWorldCat = Assert.Single(cats, c => c.GetProperty("categoryId").GetString() == "inworldcrafting:fluid_to_item");
            Assert.Equal("in_world", inWorldCat.GetProperty("layoutKind").GetString());
        }

        // 验证世界内流体配方布局 + 源质/魔力/灵气资源消耗字段
        var inWorldLookup = await harness.ExecuteAsync(id, "recipe.lookup", JsonSerializer.Serialize(new { itemId = "novacraft:aqua_crystal" }, EclJson.Default));
        Assert.True(inWorldLookup.IsSuccess);
        using (var iwDoc = JsonDocument.Parse(inWorldLookup.Value!))
        {
            var iwRecipe = Assert.Single(iwDoc.RootElement.GetProperty("recipes").EnumerateArray());
            Assert.Equal("in_world", iwRecipe.GetProperty("layoutKind").GetString());
            Assert.Contains("将下界石英投入水中等待转化", iwRecipe.GetProperty("inWorld").GetProperty("summary").GetString(), StringComparison.Ordinal);
        }

        var auraLookup = await harness.ExecuteAsync(id, "recipe.lookup", JsonSerializer.Serialize(new { itemId = "naturesaura:infused_iron" }, EclJson.Default));
        Assert.True(auraLookup.IsSuccess);
        Assert.Contains("\"kind\":\"aura\"", auraLookup.Value!, StringComparison.Ordinal);
        Assert.Contains("15000", auraLookup.Value!, StringComparison.Ordinal);

        // 3. 模块化机械 3D 结构列表、Native UI v1.2 voxel3d 预览与原版 Structure .nbt 导出
        var mList = await harness.ExecuteAsync(id, "machine.list");
        Assert.True(mList.IsSuccess, mList.Error?.Message);
        using (var mlDoc = JsonDocument.Parse(mList.Value!))
        {
            var m = Assert.Single(mlDoc.RootElement.GetProperty("machines").EnumerateArray());
            Assert.Equal("biogenic_sim", m.GetProperty("machineId").GetString());
            Assert.Equal("生态模拟计算机", m.GetProperty("displayName").GetString());
            Assert.True(m.GetProperty("hasFactory").GetBoolean());
            Assert.Equal(3, m.GetProperty("sizeX").GetInt32());
            Assert.Equal(3, m.GetProperty("sizeY").GetInt32());
            Assert.Equal(3, m.GetProperty("sizeZ").GetInt32());
            Assert.Equal(13, m.GetProperty("totalBlockCount").GetInt32()); // 9 base + 2 buses + 1 glass + 1 auto controller at (0,0,0)
            Assert.Equal(1, m.GetProperty("linkedRecipeCount").GetInt32());
        }

        var mPreview = await harness.ExecuteAsync(id, "machine.preview", JsonSerializer.Serialize(new { machineId = "biogenic_sim" }, EclJson.Default));
        Assert.True(mPreview.IsSuccess, mPreview.Error?.Message);
        using (var mpDoc = JsonDocument.Parse(mPreview.Value!))
        {
            Assert.True(mpDoc.RootElement.GetProperty("materials").GetArrayLength() >= 4);
            var uiValidation = NativeUiValidator.Validate(mpDoc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(uiValidation.IsSuccess, uiValidation.Error?.Message);
        }

        var mExport = await harness.ExecuteAsync(id, "machine.export-nbt", JsonSerializer.Serialize(new { machineId = "biogenic_sim" }, EclJson.Default));
        Assert.True(mExport.IsSuccess, mExport.Error?.Message);
        byte[] exportedNbtBytes;
        using (var exDoc = JsonDocument.Parse(mExport.Value!))
        {
            Assert.True(exDoc.RootElement.GetProperty("schematicPreviewCompatible").GetBoolean());
            exportedNbtBytes = Convert.FromBase64String(exDoc.RootElement.GetProperty("nbtBase64").GetString()!);
        }

        // 4. 直接验证导出的 .nbt 可被 NbtFile 解析，并且可直接交给 ecl.schematic-preview 做分层切片与 3D 预览联动
        using (var nbtMs = new MemoryStream(exportedNbtBytes))
        {
            var rootTag = NbtFile.Read(nbtMs);
            Assert.Equal(3, rootTag.Child("size")!.Children.Count);
            Assert.True(rootTag.Child("palette")!.Children.Count >= 4);
            Assert.Equal(13, rootTag.Child("blocks")!.Children.Count);
        }

        await File.WriteAllBytesAsync(Path.Combine(instanceDir, "schematics", "biogenic_sim.nbt"), exportedNbtBytes);
        await using var schemHarness = CreateRuntimeHarness(gateways);
        var schemId = schemHarness.InstallFeature("ecl.schematic-preview", "ECL.SchematicPreview.dll",
        [
            new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", true, "meta"),
            new(AdditionCapabilityCatalog.InstanceFilesList, "1.0.0", true, "list"),
            new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", true, "stream"),
            new(AdditionCapabilityCatalog.TempWorkspaceRead, "1.0.0", false, "tmp-r"),
            new(AdditionCapabilityCatalog.TempWorkspaceWrite, "1.0.0", false, "tmp-w"),
            new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", false, "self-r"),
            new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", false, "self-w"),
        ]);

        var inspected = await schemHarness.ExecuteAsync(schemId, "inspect", JsonSerializer.Serialize(new { instanceId = "inst-nova", relativePath = "schematics/biogenic_sim.nbt" }, EclJson.Default));
        Assert.True(inspected.IsSuccess, inspected.Error?.Message);
        using (var insDoc = JsonDocument.Parse(inspected.Value!))
        {
            Assert.Equal("nbt-structure", insDoc.RootElement.GetProperty("formatId").GetString());
            Assert.Equal("Complete", insDoc.RootElement.GetProperty("completeness").GetString());
            var docId = insDoc.RootElement.GetProperty("documentId").GetString()!;

            var sliceRes = await schemHarness.ExecuteAsync(schemId, "slice", JsonSerializer.Serialize(new { documentId = docId, axis = "y", index = 0 }, EclJson.Default));
            Assert.True(sliceRes.IsSuccess, sliceRes.Error?.Message);
            Assert.Contains("data:image/png;base64,", sliceRes.Value!, StringComparison.Ordinal);

            var voxelRes = await schemHarness.ExecuteAsync(schemId, "voxel3d", JsonSerializer.Serialize(new { documentId = docId }, EclJson.Default));
            Assert.True(voxelRes.IsSuccess, voxelRes.Error?.Message);
            using var vxDoc = JsonDocument.Parse(voxelRes.Value!);
            var vxValid = NativeUiValidator.Validate(vxDoc.RootElement.GetProperty("nativeUiDocument").GetRawText());
            Assert.True(vxValid.IsSuccess, vxValid.Error?.Message);
        }
    }

    private RuntimeHarness CreateRuntimeHarness(AdditionRuntimeGateways? gateways = null) =>
        new(Path.Combine(_root, "rt-" + Guid.NewGuid().ToString("N")[..6]), gateways);

    private static void InstallDataAddition(AdditionStateStore stateStore, string additionsRoot, string id, string sourceDataDir)
    {
        var installDir = Path.Combine(additionsRoot, "installed", id, "1.0.0");
        var targetDataDir = Path.Combine(installDir, "data");
        Directory.CreateDirectory(targetDataDir);

        var files = new List<InstalledAdditionFile>();
        foreach (var src in Directory.EnumerateFiles(sourceDataDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDataDir, src).Replace('\\', '/');
            var dst = Path.Combine(targetDataDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            var bytes = File.ReadAllBytes(src);
            File.WriteAllBytes(dst, bytes);
            files.Add(new InstalledAdditionFile($"data/{rel}", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }

        var load = stateStore.Load();
        load.Document.Additions.RemoveAll(a => a.Id.Value == id);
        load.Document.Additions.Add(new InstalledAddition(
            AdditionId.Parse(id),
            AdditionType.Data,
            ReleaseVersion.Parse("1.0.0"),
            installDir,
            EntryAssembly: null,
            Enabled: true,
            DataSchemaVersion: 1,
            files,
            DateTimeOffset.UtcNow)
        {
            PublisherKeyId = "ecl-additions",
        });
        stateStore.Save(load.Document);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ECL.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing ECL.sln.");
    }

    private sealed class RuntimeHarness : IAsyncDisposable
    {
        private readonly ModuleAdditionFixture _fixture = new();
        private readonly AdditionRuntimeGateways _gateways;
        private AdditionRuntime? _runtime;

        public RuntimeHarness(string root, AdditionRuntimeGateways? gateways)
        {
            _ = root;
            var dataStore = new AdditionDataStore(_fixture.StateStore);
            _gateways = gateways is null
                ? new AdditionRuntimeGateways { Data = dataStore }
                : gateways with { Data = gateways.Data ?? dataStore };
        }

        public AdditionId InstallFeature(string id, string assemblyFileName, AdditionCapabilityDeclaration[] capabilities)
        {
            var sourceDll = Path.Combine(AppContext.BaseDirectory, assemblyFileName);
            if (!File.Exists(sourceDll))
            {
                sourceDll = Path.Combine(AppContext.BaseDirectory, "additions", assemblyFileName);
            }

            Assert.True(File.Exists(sourceDll), $"Missing compiled module DLL: {sourceDll}");
            var (runtime, record) = _fixture
                .InstallGrantAndActivateAsync(id, "0.1.0", sourceDll, capabilities, _gateways)
                .GetAwaiter()
                .GetResult();
            _runtime = runtime;
            return record.Id;
        }

        public void InstallDataAdditionFromRepo(string id, string sourceDataDir) =>
            InstallDataAddition(_fixture.StateStore, _fixture.AdditionsRoot, id, sourceDataDir);

        public Task<Result<string?>> ExecuteAsync(AdditionId id, string command, string? payload = null) =>
            _runtime!.ExecuteAsync(id, command, payload);

        public async ValueTask DisposeAsync()
        {
            if (_runtime is not null)
            {
                await _runtime.DisposeAsync();
            }

            _fixture.Dispose();
        }
    }

    private sealed class TestInstanceGateway(string instanceId, string rootDir) : IAdditionInstanceGateway
    {
        public Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdditionInstanceSummary>>.Ok([new(instanceId, "Stage3 Test Instance", "1.21.4", "Fabric", null)]));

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

    private sealed class FakeAiNetworkGateway : IAdditionNetworkGateway
    {
        public Task<AdditionHttpResponse> SendAsync(AdditionHttpRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) && request.Url.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                var body = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-4.1-mini\"},{\"id\":\"qwen2.5:7b\"}]}");
                return Task.FromResult(new AdditionHttpResponse(true, 200, "application/json", body, null, null, null));
            }

            if (request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) && request.Url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                var body = Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OpenAI 模拟实时回复：建议先核对 Fabric API 与模组依赖版本。\"}}],\"usage\":{\"prompt_tokens\":18,\"completion_tokens\":24,\"total_tokens\":42}}");
                return Task.FromResult(new AdditionHttpResponse(true, 200, "application/json", body, null, null, null));
            }

            return Task.FromResult(new AdditionHttpResponse(false, 404, null, null, null, "http.not_found", "not found"));
        }
    }

    private sealed class FakeFileExportGateway : IAdditionFileExportGateway
    {
        public string? LastSuggestedFileName { get; private set; }

        public Task<Result<string>> ExportAsync(
            AdditionId caller,
            string action,
            string workspaceFileAbsolutePath,
            string? suggestedFileName,
            string? title,
            string? expectedSourceSha256,
            bool confirmDestructiveReplace,
            CancellationToken cancellationToken = default)
        {
            LastSuggestedFileName = suggestedFileName;
            return Task.FromResult(Result<string>.Ok(JsonSerializer.Serialize(new { exported = true, file = suggestedFileName })));
        }
    }
}
