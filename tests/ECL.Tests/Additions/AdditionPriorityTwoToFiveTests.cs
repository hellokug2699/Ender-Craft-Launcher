// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Diagnostics;
using Ecl.VanillaToolkit;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// P1 排名 2–5：Data Addition 的受控读取、诊断知识库数据、诊断引擎与性能监控隔离模块。
/// </summary>
public sealed class AdditionPriorityTwoToFiveTests
{
    private static readonly AdditionCapabilityDeclaration[] DiagnosticCapabilities =
    [
        new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
        new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
    ];

    private static readonly AdditionCapabilityDeclaration[] PerformanceCapabilities =
    [
        new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
        new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
    ];

    [Fact]
    public async Task DataAdditionInstallsWithoutEntryAssemblyAndIsReadOnlyThroughVerifiedStore()
    {
        using var fixture = new ModuleAdditionFixture();
        var files = new Dictionary<string, byte[]>
        {
            ["data/manifest.json"] = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}"),
            ["data/registry/1.20.1/registry.json"] = Encoding.UTF8.GetBytes("{\"entries\":[]}"),
        };
        var package = AdditionsTestData.CreateDataPackage(
            fixture.PackageDirectory,
            "ecl.data-demo",
            "1.0.0",
            dataSchemaVersion: 1,
            files);
        var installed = await fixture.Installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions");
        Assert.True(installed.IsSuccess, installed.Error?.ToString());
        Assert.True(string.IsNullOrEmpty(installed.Value!.EntryAssembly));
        Assert.Equal(AdditionType.Data, installed.Value.Type);
        Assert.Equal(1, installed.Value.DataSchemaVersion);

        var store = new AdditionDataStore(fixture.StateStore);
        var listed = store.ListInstalled();
        Assert.True(listed.IsSuccess, listed.Error?.ToString());
        var item = Assert.Single(listed.Value!);
        Assert.Equal("ecl.data-demo", item.Id.Value);
        Assert.Equal(1, item.DataSchemaVersion);

        var read = await store.ReadFileAsync(item.Id, "data/manifest.json");
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Equal("{\"schemaVersion\":1}", Encoding.UTF8.GetString(read.Value!));

        Assert.Equal(
            "additions.data_file_not_listed",
            (await store.ReadFileAsync(item.Id, "data/other.json")).Error?.Code);
        Assert.Equal(
            "additions.data_path_invalid",
            (await store.ReadFileAsync(item.Id, "../installed.json")).Error?.Code);

        // 包内容在安装后被修改：按安装清单重新校验哈希，拒绝返回被篡改内容。
        var manifestPath = Path.Combine(installed.Value.Directory, "data", "manifest.json");
        await File.WriteAllBytesAsync(manifestPath, Encoding.UTF8.GetBytes("{\"schemaVersion\":9}"));
        var tampered = await store.ReadFileAsync(item.Id, "data/manifest.json");
        Assert.Equal("additions.data_hash_mismatch", tampered.Error?.Code);

        var runtime = new AdditionRuntime(fixture.StateStore, fixture.AdditionsRoot, ReleaseVersion.Parse("1.0.0"));
        await using var _ = runtime;
        var activated = await runtime.ActivateAsync(item.Id);
        Assert.Equal("additions.data_not_executable", activated.Error?.Code);

        Assert.True((await fixture.Installer.SetEnabledAsync(item.Id, false)).IsSuccess);
        Assert.Equal("additions.disabled", (await store.ReadFileAsync(item.Id, "data/registry/1.20.1/registry.json")).Error?.Code);
        Assert.Empty(store.ListInstalled().Value!);
    }

    [Fact]
    public async Task RepositoryVanillaToolkitDataPackIsValidAndQueryable()
    {
        var root = FindRepositoryRoot();
        Assert.NotNull(root);
        var packDirectory = Path.Combine(root!, "additions", "vanilla-toolkit-data", "data");
        var loaded = await VanillaDataPackLoader.LoadAsync(packDirectory);
        Assert.True(loaded.IsSuccess, loaded.Error?.ToString());
        Assert.Equal("1.0.0", loaded.Value!.Manifest.DataVersion);
        Assert.Equal(["1.20.1"], loaded.Value.Manifest.MinecraftVersions);
        Assert.Equal(30, loaded.Value.Registry.Count);

        // 同一份仓库数据经 Data Addition 打包、安装、逐文件哈希复核后再交给 Vanilla Toolkit 加载。
        using var fixture = new ModuleAdditionFixture();
        var packageFiles = Directory.EnumerateFiles(packDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(
                file => "data/" + Path.GetRelativePath(packDirectory, file).Replace('\\', '/'),
                File.ReadAllBytes,
                StringComparer.Ordinal);
        var package = AdditionsTestData.CreateDataPackage(
            fixture.PackageDirectory,
            "ecl.vanilla-toolkit-data",
            "1.0.0",
            dataSchemaVersion: 1,
            packageFiles);
        var installed = await fixture.Installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions");
        Assert.True(installed.IsSuccess, installed.Error?.ToString());

        var store = new AdditionDataStore(fixture.StateStore);
        var manifestRead = await store.ReadFileAsync(AdditionId.Parse("ecl.vanilla-toolkit-data"), "data/manifest.json");
        Assert.True(manifestRead.IsSuccess, manifestRead.Error?.ToString());
        var extracted = Path.Combine(fixture.Root, "extracted-pack");
        Directory.CreateDirectory(Path.Combine(extracted, "registry", "1.20.1"));
        await File.WriteAllBytesAsync(Path.Combine(extracted, "manifest.json"), manifestRead.Value!);
        var registryRead = await store.ReadFileAsync(
            AdditionId.Parse("ecl.vanilla-toolkit-data"),
            "data/registry/1.20.1/registry.json");
        Assert.True(registryRead.IsSuccess, registryRead.Error?.ToString());
        await File.WriteAllBytesAsync(Path.Combine(extracted, "registry", "1.20.1", "registry.json"), registryRead.Value!);
        var fromInstalledPackage = await VanillaDataPackLoader.LoadAsync(extracted);
        Assert.True(fromInstalledPackage.IsSuccess, fromInstalledPackage.Error?.ToString());
        Assert.Equal(30, fromInstalledPackage.Value!.Registry.Count);

        var query = new RegistryQueryService(fromInstalledPackage.Value, "1.20.1");
        var diamond = query.Query("钻石", preferredLanguage: "zh-CN");
        Assert.True(diamond.IsSuccess, diamond.Error?.ToString());
        var hit = diamond.Value!.Results[0];
        Assert.Equal("minecraft:diamond", hit.Entry.Id);
        Assert.Equal(RegistryMatchKind.ExactName, hit.Match);
        Assert.Equal("钻石", RegistryQueryService.DisplayName(hit.Entry, "zh-CN"));
        Assert.Equal(VanillaDataQuality.Verified, hit.Quality);

        var blocks = query.Query("minecraft:", kind: "block", limit: 100);
        Assert.True(blocks.IsSuccess);
        Assert.Equal(10, blocks.Value!.Results.Count);
        Assert.All(blocks.Value.Results, item => Assert.Equal(VanillaDataQuality.Verified, item.Quality));

        var otherVersion = new RegistryQueryService(loaded.Value, "1.21.1").Query("stone");
        Assert.Equal("toolkit.version_unsupported", otherVersion.Error?.Code);
    }

    [Fact]
    public void RepositoryDiagnosticKnowledgeBaseLoadsAndProducesEvidenceChain()
    {
        var root = FindRepositoryRoot();
        Assert.NotNull(root);
        var path = Path.Combine(root!, "additions", "diagnostic-knowledge-base", "data", "knowledge.json");
        var loaded = KnowledgeBaseLoader.LoadFile(path);
        Assert.True(loaded.IsSuccess, loaded.Error?.ToString());
        var knowledge = loaded.Value!;
        Assert.Equal("1.0.0", knowledge.KnowledgeVersion);
        Assert.Equal(7, knowledge.Rules.Count);
        Assert.Equal(7, knowledge.EnabledRuleCount);
        Assert.Empty(knowledge.Warnings);

        var log = string.Join('\n',
        [
            "[12:00:00] [Server thread/ERROR]: Encountered an unexpected exception",
            "java.lang.OutOfMemoryError: Java heap space",
            "\tat net.minecraft.server.MinecraftServer.tick(MinecraftServer.java:100)",
        ]);
        var parsed = LatestLogParser.Parse("latest.log", log);
        Assert.NotEmpty(parsed.Events);

        var report = new DiagnosticEngine().Analyze(new DiagnosticAnalysisRequest
        {
            Events = parsed.Events,
            KnowledgeBase = knowledge,
        });

        var finding = Assert.Single(report.Findings, item => item.RuleId == "jvm.out-of-memory");
        Assert.Equal("1.0.0", finding.KnowledgeVersion);
        Assert.Equal(DiagnosticSeverity.Critical, finding.Severity);
        Assert.Equal(DiagnosticConfidence.DirectEvidence, finding.Confidence);
        Assert.NotEmpty(finding.Evidence);
        Assert.Equal("latest.log", finding.Evidence[0].File);
        Assert.True(finding.Evidence[0].Line >= 1);
        Assert.Contains("ecl-diagnostics-baseline", finding.SourceIds);
        Assert.Contains("内存", finding.Explanation);
        Assert.NotEmpty(finding.Hypotheses);
        Assert.Equal("1.0.0", report.KnowledgeBase!.KnowledgeVersion);
    }

    [Fact]
    public async Task DiagnosticEngineModuleAnalyzesInlineAndInstanceEvidenceInIsolatedHost()
    {
        using var fixture = new ModuleAdditionFixture();
        var knowledgePath = Path.Combine(
            FindRepositoryRoot()!,
            "additions",
            "diagnostic-knowledge-base",
            "data",
            "knowledge.json");
        var knowledgeJson = await File.ReadAllTextAsync(knowledgePath);
        var gateway = new FakeInstanceGateway();
        gateway.Files["inst-a|logs/latest.log"] = string.Join('\n',
        [
            "[12:00:00] [Render thread/ERROR]: Encountered an unexpected exception",
            "java.lang.OutOfMemoryError: Java heap space",
            "\tat net.minecraft.client.Minecraft.run(Minecraft.java:1)",
        ]);

        var (runtime, _) = await fixture.InstallGrantAndActivateAsync(
            "ecl.diagnostic-engine",
            "0.1.0",
            ModuleAssemblyPath("ECL.DiagnosticEngine.dll"),
            DiagnosticCapabilities,
            new AdditionRuntimeGateways(Instances: gateway));
        await using var _ = runtime;

        var status = await runtime.ExecuteAsync(AdditionId.Parse("ecl.diagnostic-engine"), "status");
        Assert.True(status.IsSuccess, status.Error?.ToString());
        Assert.Contains("\"id\":\"ecl.diagnostic-engine\"", status.Value);
        Assert.Contains("\"engineSchemaVersion\":2", status.Value);

        var inspected = await runtime.ExecuteAsync(AdditionId.Parse("ecl.diagnostic-engine"), "inspect-knowledge", knowledgeJson);
        Assert.True(inspected.IsSuccess, inspected.Error?.ToString());
        Assert.Contains("\"knowledgeVersion\":\"1.0.0\"", inspected.Value);
        Assert.Contains("\"enabledRuleCount\":7", inspected.Value);

        var inlineRequest = JsonSerializer.Serialize(new
        {
            text = string.Join('\n',
            [
                "[12:00:00] [Server thread/ERROR]: Encountered an unexpected exception",
                "java.lang.UnsupportedClassVersionError: mod has been compiled by a more recent version of the Java Runtime",
            ]),
            sourceName = "latest.log",
            knowledgeBaseJson = knowledgeJson,
        });
        var inline = await runtime.ExecuteAsync(AdditionId.Parse("ecl.diagnostic-engine"), "analyze", inlineRequest);
        Assert.True(inline.IsSuccess, inline.Error?.ToString());
        Assert.Contains("\"ruleId\":\"java.unsupported-class-version\"", inline.Value);
        Assert.Contains("\"knowledgeVersion\":\"1.0.0\"", inline.Value);

        var readRequest = JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "logs/latest.log",
            knowledgeBaseJson = knowledgeJson,
        });
        var read = await runtime.ExecuteAsync(AdditionId.Parse("ecl.diagnostic-engine"), "analyze", readRequest);
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Contains("\"ruleId\":\"jvm.out-of-memory\"", read.Value);
        Assert.Contains("\"relativePath\":\"logs/latest.log\"", gateway.LastReadRequest);

        // 调用方不能经由该模块读取未授权路径；撤销授权后后续实例读取立即被父进程拒绝。
        Assert.True(fixture.Manager.RevokeCapability(
            fixture.StateStore.Load().Document.Additions.Single(),
            AdditionCapabilityCatalog.InstanceFilesRead).IsSuccess);
        var revoked = await runtime.ExecuteAsync(AdditionId.Parse("ecl.diagnostic-engine"), "analyze", readRequest);
        Assert.Equal("additions.capability_denied", revoked.Error?.Code);
    }

    [Fact]
    public async Task DataReadCapabilityAllowsDiagnosticEngineToLoadInstalledKnowledgeBase()
    {
        using var fixture = new ModuleAdditionFixture();
        var knowledgeBytes = await File.ReadAllBytesAsync(Path.Combine(
            FindRepositoryRoot()!,
            "additions",
            "diagnostic-knowledge-base",
            "data",
            "knowledge.json"));
        var package = AdditionsTestData.CreateDataPackage(
            fixture.PackageDirectory,
            "ecl.diagnostic-knowledge-base",
            "1.0.0",
            dataSchemaVersion: 1,
            new Dictionary<string, byte[]> { ["data/knowledge.json"] = knowledgeBytes });
        var installedData = await fixture.Installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions");
        Assert.True(installedData.IsSuccess, installedData.Error?.ToString());

        var dataRead = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.AdditionsDataRead,
            "1.0.0",
            Required: false)
        {
            Targets = ["ecl.diagnostic-knowledge-base"],
        };
        var resolved = AdditionCapabilityCatalog.ResolveDeclaration(dataRead);
        Assert.True(resolved.IsSuccess, resolved.Error?.ToString());
        Assert.Equal(AdditionCapabilityTargetKind.AdditionId, resolved.Value!.TargetKind);
        Assert.Equal(
            "additions.capability_target_invalid",
            AdditionCapabilityCatalog.ResolveDeclaration(dataRead with { Targets = ["not a valid id!"] }).Error?.Code);
        Assert.Equal(
            "additions.capability_scope_missing",
            AdditionCapabilityCatalog.ResolveDeclaration(new AdditionCapabilityDeclaration(
                AdditionCapabilityCatalog.AdditionsDataRead,
                "1.0.0",
                Required: false)).Error?.Code);

        var caps = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
            dataRead,
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.diagnostic-engine",
            "0.1.0",
            ModuleAssemblyPath("ECL.DiagnosticEngine.dll"),
            caps,
            new AdditionRuntimeGateways(Data: new AdditionDataStore(fixture.StateStore)));
        await using var _ = runtime;

        var id = AdditionId.Parse("ecl.diagnostic-engine");
        var request = JsonSerializer.Serialize(new
        {
            text = string.Join('\n',
            [
                "[12:00:00] [Server thread/ERROR]: Encountered an unexpected exception",
                "java.lang.OutOfMemoryError: Java heap space",
            ]),
            sourceName = "latest.log",
        });

        // 未传入 knowledgeBaseJson：由模块经受控数据读取能力自行加载已安装知识库。
        var analyzed = await runtime.ExecuteAsync(id, "analyze", request);
        Assert.True(analyzed.IsSuccess, analyzed.Error?.ToString());
        Assert.Contains("\"ruleId\":\"jvm.out-of-memory\"", analyzed.Value);
        Assert.Contains("\"knowledgeVersion\":\"1.0.0\"", analyzed.Value);

        // 撤销数据读取能力：模块不绕过宿主，分析仍完成但明确说明未加载知识库。
        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.AdditionsDataRead).IsSuccess);
        var degraded = await runtime.ExecuteAsync(id, "analyze", request);
        Assert.True(degraded.IsSuccess, degraded.Error?.ToString());
        using (var document = JsonDocument.Parse(degraded.Value!))
        {
            Assert.DoesNotContain(
                document.RootElement.GetProperty("findings").EnumerateArray(),
                item => item.GetProperty("ruleId").GetString() == "jvm.out-of-memory");
            Assert.Contains(
                document.RootElement.GetProperty("warnings").EnumerateArray().Select(item => item.GetString() ?? string.Empty),
                warning => warning.Contains("未获读取已安装诊断知识库的授权", StringComparison.Ordinal));
        }

        // 禁用已安装的数据扩展后，即使重新授权也无法读取其数据。
        Assert.True(fixture.Manager.RegrantCapability(record, AdditionCapabilityCatalog.AdditionsDataRead).IsSuccess);
        Assert.True((await fixture.Installer.SetEnabledAsync(AdditionId.Parse("ecl.diagnostic-knowledge-base"), false)).IsSuccess);
        var disabled = await runtime.ExecuteAsync(id, "analyze", request);
        Assert.True(disabled.IsSuccess, disabled.Error?.ToString());
        using (var document = JsonDocument.Parse(disabled.Value!))
        {
            Assert.DoesNotContain(
                document.RootElement.GetProperty("findings").EnumerateArray(),
                item => item.GetProperty("ruleId").GetString() == "jvm.out-of-memory");
            Assert.Contains(
                document.RootElement.GetProperty("warnings").EnumerateArray().Select(item => item.GetString() ?? string.Empty),
                warning => warning.Contains("没有可用的已安装知识库", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task PerformanceMonitorModuleDistinguishesDegradedStallHangAndTelemetryUnavailable()
    {
        using var fixture = new ModuleAdditionFixture();
        var start = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var gateway = new FakeInstanceGateway();
        gateway.Files["inst-a|.ecl/telemetry/tick.jsonl"] = string.Join('\n',
        [
            JsonSerializer.Serialize(new { timestamp = start, tick = 1, mspt = 300.0, tps = 5.0 }),
            JsonSerializer.Serialize(new { timestamp = start.AddSeconds(5), tick = 2, mspt = 300.0, tps = 5.0 }),
            JsonSerializer.Serialize(new { timestamp = start.AddSeconds(10), tick = 3, mspt = 300.0, tps = 5.0 }),
            JsonSerializer.Serialize(new { timestamp = start.AddSeconds(15), tick = 4, mspt = 300.0, tps = 5.0 }),
        ]);

        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.performance-monitor",
            "0.1.0",
            ModuleAssemblyPath("ECL.PerformanceMonitor.dll"),
            PerformanceCapabilities,
            new AdditionRuntimeGateways(Instances: gateway));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.performance-monitor");

        var status = await runtime.ExecuteAsync(id, "status");
        Assert.True(status.IsSuccess, status.Error?.ToString());
        Assert.Contains("\"id\":\"ecl.performance-monitor\"", status.Value);

        var observations = new object[]
        {
            new { timestamp = start, processAlive = true },
            new { timestamp = start.AddSeconds(5), processAlive = true, tickCount = 1, mspt = 300.0, tps = 5.0 },
            new { timestamp = start.AddSeconds(10), processAlive = true, tickCount = 2, mspt = 300.0, tps = 5.0 },
            new { timestamp = start.AddSeconds(15), processAlive = true, tickCount = 3, mspt = 300.0, tps = 5.0 },
        };
        var assessed = await runtime.ExecuteAsync(id, "assess", JsonSerializer.Serialize(new { observations }));
        Assert.True(assessed.IsSuccess, assessed.Error?.ToString());
        Assert.Contains("\"finalPhase\":\"stalled\"", assessed.Value);
        Assert.Contains("\"requiresAttention\":true", assessed.Value);
        Assert.Contains("\"phase\":\"starting\"", assessed.Value);

        // Tick 长时间不推进但没有退出：疑似 Hang，而不是仅凭进程存在判定健康。
        var hangObservations = new object[]
        {
            new { timestamp = start, processAlive = true, tickCount = 10, mspt = 10.0 },
            new { timestamp = start.AddSeconds(5), processAlive = true, tickCount = 10, mspt = 10.0 },
            new { timestamp = start.AddSeconds(45), processAlive = true, tickCount = 10, mspt = 10.0 },
        };
        var hang = await runtime.ExecuteAsync(id, "assess", JsonSerializer.Serialize(new { observations = hangObservations }));
        Assert.True(hang.IsSuccess, hang.Error?.ToString());
        Assert.Contains("\"finalPhase\":\"suspectedHang\"", hang.Value);

        var telemetry = await runtime.ExecuteAsync(id, "telemetry", JsonSerializer.Serialize(new { instanceId = "inst-a" }));
        Assert.True(telemetry.IsSuccess, telemetry.Error?.ToString());
        using (var document = JsonDocument.Parse(telemetry.Value!))
        {
            Assert.Equal("stalled", document.RootElement.GetProperty("finalPhase").GetString());
            Assert.Equal(4, document.RootElement.GetProperty("sampleCount").GetInt32());
            Assert.Contains("不包含进程/CPU/内存指标", document.RootElement.GetProperty("warning").GetString());
        }

        Assert.True(fixture.Manager.RevokeCapability(
            record,
            AdditionCapabilityCatalog.InstanceFilesRead).IsSuccess);
        var denied = await runtime.ExecuteAsync(id, "telemetry", JsonSerializer.Serialize(new { instanceId = "inst-a" }));
        Assert.Equal("additions.capability_denied", denied.Error?.Code);

        Assert.True(fixture.Manager.RegrantCapability(record, AdditionCapabilityCatalog.InstanceFilesRead).IsSuccess);
        gateway.Files["inst-a|.ecl/telemetry/tick.jsonl"] = string.Empty;
        var unavailable = await runtime.ExecuteAsync(id, "telemetry", JsonSerializer.Serialize(new { instanceId = "inst-a" }));
        Assert.Equal("performance_monitor.telemetry_unavailable", unavailable.Error?.Code);

        var invalid = await runtime.ExecuteAsync(id, "assess", "{\"observations\":[{\"timestamp\":\"2026-12-26T12:00:00Z\",\"processAlive\":true,\"mspt\":-1}]}");
        Assert.Equal("performance_monitor.observation_invalid", invalid.Error?.Code);
    }

    private static string ModuleAssemblyPath(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "additions", fileName);
        if (File.Exists(path))
        {
            return path;
        }

        var root = FindRepositoryRoot();
        var candidates = root is null
            ? []
            : Directory.EnumerateFiles(
                    Path.Combine(root, "additions"),
                    fileName,
                    SearchOption.AllDirectories)
                .Where(item => item.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToArray();
        return candidates.FirstOrDefault() ?? path;
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ECL.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private sealed class FakeInstanceGateway : IAdditionInstanceGateway
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public string LastReadRequest { get; private set; } = string.Empty;

        public Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Result<IReadOnlyList<AdditionInstanceSummary>>>(
                Result<IReadOnlyList<AdditionInstanceSummary>>.Ok([]));

        public Task<Result<byte[]>> ReadFileAsync(
            string instanceId,
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            LastReadRequest = JsonSerializer.Serialize(new { instanceId, relativePath });
            return Task.FromResult(
                Files.TryGetValue($"{instanceId}|{relativePath.Replace('\\', '/')}", out var text)
                    ? Result<byte[]>.Ok(Encoding.UTF8.GetBytes(text))
                    : Result<byte[]>.Fail("additions.instance_file_missing", "missing"));
        }

        public Task<Result> WriteFileAsync(
            string instanceId,
            string relativePath,
            byte[] content,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("additions.instance_read_only", "test gateway is read-only"));

        public Task<Result<AdditionInstanceFileRange>> ReadFileRangeAsync(
            string instanceId,
            string relativePath,
            long offset,
            int length,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionInstanceFileRange>.Fail("additions.instance_stream_unavailable", "测试网关不支持分块读取。"));

        public Task<Result<AdditionInstanceDirectoryListing>> ListDirectoryAsync(
            string instanceId,
            string relativePath,
            int maxEntries,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionInstanceDirectoryListing>.Fail("additions.instance_list_unavailable", "测试网关不支持目录列举。"));
    }
}
