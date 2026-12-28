// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Core;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Diagnostics;
using Ecl.Minecraft.Performance;
using Xunit;

namespace Ecl.App.Tests.Tools;

/// <summary>
/// P1 优先级 2–5 的扩展原生页面：页面入口始终存在，未安装/禁用/缺权限时如实提示扩展管理；
/// 就绪时只通过 IAdditionFeatureService 读取已校验数据或调用隔离运行时命令，并展示真实结果。
/// </summary>
public sealed class AdditionPagesTests
{
    [Fact]
    public async Task VanillaToolkitPageRequiresInstalledDataAndQueriesInstalledPack()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        var page = new VanillaToolkitPageViewModel(service, localizer);

        await page.ActivateAsync();
        Assert.False(page.IsReady);
        Assert.True(page.ShowInstallHint);
        Assert.Contains("未安装", page.AvailabilityText, StringComparison.Ordinal);
        await page.QueryCommand.ExecuteAsync(null);
        Assert.Contains("扩展尚未就绪", page.Status, StringComparison.Ordinal);
        Assert.Empty(page.Results);

        service.States["ecl.vanilla-toolkit-data"] = new AdditionFeatureState(
            true,
            true,
            true,
            "1.0.0",
            1,
            []);
        foreach (var pair in ReadRepositoryData("additions/vanilla-toolkit-data/data"))
        {
            service.Files[("ecl.vanilla-toolkit-data", "data/" + pair.Key)] = pair.Value;
        }

        await page.ActivateAsync();

        Assert.True(page.IsReady);
        Assert.False(page.ShowInstallHint);
        Assert.Contains("1.0.0", page.DataVersionText, StringComparison.Ordinal);
        Assert.Contains("1.20.1", page.MinecraftVersionText, StringComparison.Ordinal);
        Assert.Contains("30", page.EntryCountText, StringComparison.Ordinal);
        Assert.Contains("已安装并可用", page.AvailabilityText, StringComparison.Ordinal);

        page.QueryText = "钻石";
        await page.QueryCommand.ExecuteAsync(null);
        Assert.True(page.HasResults);
        var diamond = page.Results.First();
        Assert.Equal("minecraft:diamond", diamond.Id);
        Assert.Equal("钻石", diamond.Name);
        Assert.Equal("精确名称", diamond.MatchText);
        Assert.Equal("已核对", diamond.QualityText);
        Assert.Equal("official-registry-1.20.1", diamond.SourceId);

        page.SelectedKind = page.Kinds.Single(option => option.Value == "block");
        page.QueryText = "minecraft:";
        await page.QueryCommand.ExecuteAsync(null);
        Assert.Equal(10, page.Results.Count);
        Assert.All(page.Results, row => Assert.Equal("方块", row.KindText));
    }

    [Fact]
    public async Task VanillaToolkitPageRejectsTamperedOrMissingDataFile()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.vanilla-toolkit-data"] = new AdditionFeatureState(true, true, true, "1.0.0", 1, []);
        service.Files[("ecl.vanilla-toolkit-data", "data/manifest.json")] = Encoding.UTF8.GetBytes(
            """{"schemaVersion":1,"domains":[{"name":"registry","file":"registry/1.20.1/registry.json"}]}""");

        var page = new VanillaToolkitPageViewModel(service, localizer);
        await page.ActivateAsync();

        Assert.False(page.IsReady);
        Assert.Contains("读取数据包失败", page.Status, StringComparison.Ordinal);
        Assert.Empty(page.Results);
    }

    [Fact]
    public async Task DiagnosticEnginePagePassesKnowledgeBaseAndRendersReportEvidence()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.diagnostic-engine"] = new AdditionFeatureState(true, true, true, "0.1.0", null, [])
        {
            GrantedCapabilities = [DiagnosticEnginePageViewModel.DataReadCapabilityId],
        };
        service.Files[("ecl.diagnostic-knowledge-base", "data/knowledge.json")] =
            ReadRepositoryData("additions/diagnostic-knowledge-base/data")["knowledge.json"];
        var report = new DiagnosticReport
        {
            SchemaVersion = DiagnosticReport.CurrentSchemaVersion,
            ReportId = "r1",
            GeneratedAtUtc = DateTimeOffset.Parse("2026-12-26T12:00:00Z"),
            KnowledgeBase = new KnowledgeBaseReference
            {
                SchemaVersion = 1,
                KnowledgeVersion = "1.0.0",
                PublishedAtUtc = DateTimeOffset.Parse("2026-12-26T00:00:00Z"),
                RuleCount = 7,
                EnabledRuleCount = 7,
            },
            Findings =
            [
                new DiagnosticFinding
                {
                    RuleId = "jvm.out-of-memory",
                    RuleVersion = 1,
                    KnowledgeVersion = "1.0.0",
                    Title = "JVM 内存不足",
                    Severity = DiagnosticSeverity.Critical,
                    Confidence = DiagnosticConfidence.DirectEvidence,
                    Category = "jvm",
                    Evidence = [new DiagnosticEvidence { File = "latest.log", Line = 2, Excerpt = "java.lang.OutOfMemoryError" }],
                    SuggestedActions = ["调整实例内存分配"],
                    Explanation = "日志出现 JVM 内存不足错误。",
                    Hypotheses = [new DiagnosticHypothesis("内存不足", DiagnosticConfidence.DirectEvidence, [], [])],
                },
            ],
            OverallConfidence = DiagnosticConfidence.DirectEvidence,
        };
        service.CommandResults[("ecl.diagnostic-engine", "analyze")] =
            Result<string?>.Ok(JsonSerializer.Serialize(report, EclJson.Default));

        var instances = new FakeInstanceService();
        instances.Instances.Add(new Ecl.Minecraft.Instances.GameInstance
        {
            Id = "demo",
            Name = "Demo",
            GameVersion = "1.20.1",
            VersionId = "1.20.1",
        });
        var page = new DiagnosticEnginePageViewModel(instances, service, localizer);

        await page.ActivateAsync();

        Assert.True(page.IsReady);
        Assert.Single(page.Instances);
        Assert.Equal("demo", page.SelectedInstance!.Id);
        Assert.Contains("1.0.0", page.KnowledgeBaseStatus, StringComparison.Ordinal);
        Assert.Contains("7", page.KnowledgeBaseStatus, StringComparison.Ordinal);

        await page.AnalyzeCommand.ExecuteAsync(null);

        var command = Assert.Single(service.Commands);
        Assert.Equal(("ecl.diagnostic-engine", "analyze"), (command.Id.Value, command.Command));
        Assert.Contains("\"instanceId\":\"demo\"", command.Payload, StringComparison.Ordinal);
        Assert.Contains("\"relativePath\":\"logs/latest.log\"", command.Payload, StringComparison.Ordinal);
        // 页面不得代读知识库并注入 knowledgeBaseJson；必须由隔离模块按 ecl.additions.data.read 自读。
        Assert.DoesNotContain("knowledgeBaseJson", command.Payload, StringComparison.Ordinal);

        Assert.Single(page.Findings);
        Assert.Equal("JVM 内存不足", page.Findings[0].Title);
        Assert.Equal("严重", page.Findings[0].SeverityText);
        Assert.Equal("直接证据", page.Findings[0].ConfidenceText);
        Assert.Contains("直接证据", page.Summary, StringComparison.Ordinal);
        Assert.Contains("诊断完成", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiagnosticEnginePageDoesNotInjectKnowledgeBaseWhenDataReadCapabilityRevoked()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.diagnostic-engine"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        service.Files[("ecl.diagnostic-knowledge-base", "data/knowledge.json")] =
            ReadRepositoryData("additions/diagnostic-knowledge-base/data")["knowledge.json"];
        service.CommandResults[("ecl.diagnostic-engine", "analyze")] = Result<string?>.Ok(
            """
            {"schemaVersion":2,"reportId":"r1","generatedAtUtc":"2026-12-26T12:00:00Z","findings":[],"overallConfidence":"undetermined",
             "warnings":["未获读取已安装诊断知识库的授权，仅完成日志解析与环境/事实整理。"]}
            """);
        var instances = new FakeInstanceService();
        instances.Instances.Add(new Ecl.Minecraft.Instances.GameInstance
        {
            Id = "demo",
            Name = "Demo",
            GameVersion = "1.20.1",
            VersionId = "1.20.1",
        });
        var page = new DiagnosticEnginePageViewModel(instances, service, localizer);

        await page.ActivateAsync();
        Assert.Contains("1.0.0", page.KnowledgeBaseStatus, StringComparison.Ordinal);
        Assert.Contains("ecl.additions.data.read", page.KnowledgeBaseStatus, StringComparison.Ordinal);
        Assert.Contains("不会使用知识库", page.KnowledgeBaseStatus, StringComparison.Ordinal);

        await page.AnalyzeCommand.ExecuteAsync(null);

        var command = Assert.Single(service.Commands);
        Assert.Equal("analyze", command.Command);
        Assert.Contains("\"instanceId\":\"demo\"", command.Payload, StringComparison.Ordinal);
        Assert.DoesNotContain("knowledgeBaseJson", command.Payload, StringComparison.Ordinal);
        Assert.Contains("未获读取已安装诊断知识库的授权", page.Warnings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiagnosticEnginePageShowsInstallHintWhenNotReadyAndReportsCommandFailure()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        var page = new DiagnosticEnginePageViewModel(new FakeInstanceService(), service, localizer);
        await page.ActivateAsync();

        Assert.False(page.IsReady);
        Assert.True(page.ShowInstallHint);
        Assert.Contains("未安装", page.AvailabilityText, StringComparison.Ordinal);
        await page.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains("扩展尚未就绪", page.Status, StringComparison.Ordinal);
        Assert.Empty(service.Commands);

        service.States["ecl.diagnostic-engine"] = new AdditionFeatureState(true, true, false, "0.1.0", null, ["ecl.instance.files.read"]);
        await page.ActivateAsync();
        Assert.False(page.IsReady);
        Assert.True(page.ShowInstallHint);
        Assert.Contains("缺少必需权限授权", page.AvailabilityText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeBasePageDisplaysValidatedRulesAndRejectsCorruptData()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.diagnostic-knowledge-base"] = new AdditionFeatureState(true, true, true, "1.0.0", 1, []);
        service.Files[("ecl.diagnostic-knowledge-base", "data/knowledge.json")] =
            ReadRepositoryData("additions/diagnostic-knowledge-base/data")["knowledge.json"];
        var page = new KnowledgeBasePageViewModel(service, localizer);

        await page.ActivateAsync();

        Assert.True(page.IsReady);
        Assert.Contains("1.0.0", page.VersionText, StringComparison.Ordinal);
        Assert.Contains("7", page.RuleCountText, StringComparison.Ordinal);
        Assert.Equal(7, page.Rules.Count);
        Assert.Equal("java.unsupported-class-version", page.Rules[0].Id);
        Assert.Equal("已启用", page.Rules[0].StateText);
        Assert.Single(page.Sources);
        Assert.Contains("已通过校验", page.Status, StringComparison.Ordinal);

        service.Files[("ecl.diagnostic-knowledge-base", "data/knowledge.json")] = Encoding.UTF8.GetBytes("{}");
        await page.ActivateAsync();
        Assert.False(page.IsReady);
        Assert.Contains("读取知识库失败", page.Status, StringComparison.Ordinal);
        Assert.Empty(page.Rules);

        service.States.Clear();
        await page.ActivateAsync();
        Assert.True(page.ShowInstallHint);
        Assert.Contains("未安装", page.AvailabilityText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PerformanceMonitorPageRunsTelemetryCommandAndShowsPhaseRows()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.performance-monitor"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        service.CommandResults[("ecl.performance-monitor", "telemetry")] = Result<string?>.Ok(
            """
            {"instanceId":"demo","relativePath":".ecl/telemetry/tick.jsonl","sampleCount":4,
             "warning":"telemetry 只包含游戏侧采样，不包含进程/CPU/内存指标；结论仅覆盖已记录的 Tick 观测窗口。",
             "assessments":[
               {"index":0,"phase":"starting","reason":"检测到游戏进程，处于启动/加载阶段。","evidence":["尚无稳定 Tick 数据"],"requiresAttention":false,"evidenceConfidence":"inferred"},
               {"index":3,"phase":"stalled","reason":"MSPT 持续超过 Stall 阈值。","evidence":["MSPT 300.0ms"],"requiresAttention":true,"evidenceConfidence":"confirmed"}
             ],
             "finalPhase":"stalled","requiresAttention":true,"lastReason":"MSPT 持续超过 Stall 阈值。"}
            """);
        var instances = new FakeInstanceService();
        instances.Instances.Add(new Ecl.Minecraft.Instances.GameInstance
        {
            Id = "demo",
            Name = "Demo",
            GameVersion = "1.20.1",
            VersionId = "1.20.1",
        });
        var page = new PerformanceMonitorPageViewModel(instances, service, localizer);

        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.Equal("demo", page.SelectedInstance!.Id);

        await page.AssessCommand.ExecuteAsync(null);

        var command = Assert.Single(service.Commands);
        Assert.Equal(("ecl.performance-monitor", "telemetry"), (command.Id.Value, command.Command));
        Assert.Contains("\"instanceId\":\"demo\"", command.Payload, StringComparison.Ordinal);
        Assert.Contains(".ecl/telemetry/tick.jsonl", command.Payload, StringComparison.Ordinal);

        Assert.Equal(2, page.Assessments.Count);
        Assert.Equal("启动/加载中", page.Assessments[0].PhaseText);
        Assert.Equal("无需关注", page.Assessments[0].AttentionText);
        Assert.Equal("持续 Stall", page.Assessments[1].PhaseText);
        Assert.Equal("需要关注", page.Assessments[1].AttentionText);
        Assert.True(page.Assessments[1].HasEvidence);
        Assert.Contains("持续 Stall", page.Summary, StringComparison.Ordinal);
        Assert.Contains("4", page.Summary, StringComparison.Ordinal);
        Assert.Contains("注意", page.Warning, StringComparison.Ordinal);
        Assert.Contains("评估完成", page.Status, StringComparison.Ordinal);

        service.CommandResults[("ecl.performance-monitor", "telemetry")] =
            Result<string?>.Fail("performance_monitor.telemetry_unavailable", "实例未提供游戏侧 Tick telemetry；TPS/MSPT 保持不可用。");
        await page.AssessCommand.ExecuteAsync(null);
        Assert.Empty(page.Assessments);
        Assert.Contains("评估失败", page.Status, StringComparison.Ordinal);
        Assert.Contains("不可用", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PerformanceMonitorPageCollectsGameTicksThroughHostCollector()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.performance-monitor"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        var instances = new FakeInstanceService();
        instances.Instances.Add(new Ecl.Minecraft.Instances.GameInstance
        {
            Id = "demo",
            Name = "Demo",
            GameVersion = "1.20.1",
            VersionId = "1.20.1",
        });
        var collector = new FakeTickCollector();
        var page = new PerformanceMonitorPageViewModel(instances, service, localizer, collector);

        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.True(page.CanCollectTicks);

        await page.CollectTicksCommand.ExecuteAsync(null);

        Assert.Equal("demo", collector.RequestedInstanceId);
        Assert.Equal(5, collector.RequestedDurationSeconds);
        Assert.Empty(service.Commands);
        Assert.Contains("2 个游戏侧 Tick 样本", page.TickStatus, StringComparison.Ordinal);
        Assert.Contains("12.50", page.TickStatus, StringComparison.Ordinal);
        Assert.Contains("20.00", page.TickStatus, StringComparison.Ordinal);
        Assert.Contains("minecraft.ServerTickTime", page.TickStatus, StringComparison.Ordinal);

        collector.Failure = Result<GameTickTelemetryCollectionResult>.Fail(
            "telemetry.no_tick_samples",
            "未采集到 minecraft.ServerTickTime 事件");
        await page.CollectTicksCommand.ExecuteAsync(null);
        Assert.Contains("采集失败", page.TickStatus, StringComparison.Ordinal);
        Assert.Contains("ServerTickTime", page.TickStatus, StringComparison.Ordinal);
    }

    private sealed class FakeTickCollector : IGameTickTelemetryCollector
    {
        public string? RequestedInstanceId { get; private set; }

        public int RequestedDurationSeconds { get; private set; }

        public Result<GameTickTelemetryCollectionResult>? Failure { get; set; }

        public Task<Result<GameTickTelemetryCollectionResult>> CollectAsync(
            string instanceId,
            int durationSeconds = 5,
            CancellationToken cancellationToken = default)
        {
            RequestedInstanceId = instanceId;
            RequestedDurationSeconds = durationSeconds;
            return Task.FromResult(Failure ?? Result<GameTickTelemetryCollectionResult>.Ok(
                new GameTickTelemetryCollectionResult(
                    instanceId,
                    ".ecl/telemetry/tick.jsonl",
                    2,
                    12.5,
                    20.0,
                    MinecraftJfrTickTelemetryCollector.SourceName,
                    DateTimeOffset.UtcNow)));
        }
    }

    [Fact]
    public async Task NativeUiHostLoadsDeclarativeDocumentAndRoutesButtonInputs()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.demo"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        service.CommandResults[("ecl.demo", "native-ui")] = Result<string?>.Ok(
            """
            {"type":"page","title":"Demo Native UI","children":[
              {"type":"section","title":"Greeting","children":[
                {"type":"text","text":"Enter a name"},
                {"type":"input","id":"name","label":"Name","placeholder":"Your name","value":"Alice"},
                {"type":"list","items":["a","b"]},
                {"type":"button","label":"Submit","command":"submit-greeting"}
              ]}
            ]}
            """);
        service.CommandResults[("ecl.demo", "submit-greeting")] = Result<string?>.Ok("{\"accepted\":true}");
        var page = new NativeUiHostViewModel(service, localizer);

        await page.ActivateAsync("ecl.demo");

        Assert.Equal("Demo Native UI", page.Title);
        Assert.Contains("原生界面块", page.Status, StringComparison.Ordinal);
        var section = Assert.Single(page.Blocks, block => block.IsSection);
        Assert.Equal("Greeting", section.Title);
        var input = Assert.Single(page.Blocks, block => block.IsInput);
        Assert.Equal("name", input.InputId);
        Assert.Equal("Alice", input.Value);
        Assert.Contains(page.Blocks, block => block.IsList && block.Text.Contains("b", StringComparison.Ordinal));
        var button = Assert.Single(page.Blocks, block => block.IsButton);
        input.Value = "Bob";

        await page.ExecuteBlockAsync(button);

        var command = Assert.Single(service.Commands, item => item.Command == "submit-greeting");
        Assert.Contains("\"name\":\"Bob\"", command.Payload, StringComparison.Ordinal);
        Assert.Equal("{\"accepted\":true}", page.ResultText);
        Assert.Contains("已完成", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdditionPagesShowInstallHintWithoutTouchingRuntimeWhenMissing()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        var toolkit = new VanillaToolkitPageViewModel(service, localizer);
        var performance = new PerformanceMonitorPageViewModel(new FakeInstanceService(), service, localizer);

        await toolkit.ActivateAsync();
        await performance.ActivateAsync();

        Assert.True(toolkit.ShowInstallHint);
        Assert.True(performance.ShowInstallHint);
        Assert.Equal("未安装", performance.AvailabilityText);
        Assert.Empty(service.Commands);
        Assert.Equal(0, service.ReadCalls);
    }

    [Fact]
    public void ToolsCenterRegistersAllFourAdditionPagesAndNativeTemplates()
    {
        var catalog = ReadSource("src/ECL.App/ViewModels/ToolsCenterCatalog.cs");
        Assert.Contains("\"vanilla-toolkit-data\"", catalog, StringComparison.Ordinal);
        Assert.Contains("\"diagnostic-engine-addition\"", catalog, StringComparison.Ordinal);
        Assert.Contains("\"diagnostic-knowledge-base\"", catalog, StringComparison.Ordinal);
        Assert.Contains("\"performance-monitor-addition\"", catalog, StringComparison.Ordinal);
        Assert.Contains("tools.entry.status.addition", catalog, StringComparison.Ordinal);

        var xaml = ReadSource("src/ECL.App/Views/ToolsView.xaml");
        Assert.Contains("DataType=\"{x:Type vm:VanillaToolkitPageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataType=\"{x:Type vm:DiagnosticEnginePageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataType=\"{x:Type vm:KnowledgeBasePageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataType=\"{x:Type vm:PerformanceMonitorPageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("additions.page.installHint", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding QueryCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding AnalyzeCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding Rules}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding AssessCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("ManageAdditionsCommand", xaml, StringComparison.Ordinal);

        var app = ReadSource("src/ECL.App/App.xaml.cs");
        Assert.Contains("IAdditionFeatureService, AdditionFeatureService", app, StringComparison.Ordinal);
        Assert.Contains("VanillaToolkitPageViewModel", app, StringComparison.Ordinal);
        Assert.Contains("DiagnosticEnginePageViewModel", app, StringComparison.Ordinal);
        Assert.Contains("KnowledgeBasePageViewModel", app, StringComparison.Ordinal);
        Assert.Contains("PerformanceMonitorPageViewModel", app, StringComparison.Ordinal);
    }

    private static Dictionary<string, byte[]> ReadRepositoryData(string relativeDirectory)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ECL.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var directory = Path.Combine(root!.FullName, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(
                file => Path.GetRelativePath(directory, file).Replace('\\', '/'),
                File.ReadAllBytes,
                StringComparer.Ordinal);
    }

    private static string ReadSource(string relativePath)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ECL.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"找不到源文件：{path}");
        return File.ReadAllText(path);
    }

    private sealed class FakeAdditionFeatureService : IAdditionFeatureService
    {
        public Dictionary<string, AdditionFeatureState> States { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string Id, string Path), byte[]> Files { get; } = [];

        public Dictionary<(string Id, string Command), Result<string?>> CommandResults { get; } = [];

        public List<(AdditionId Id, string Command, string? Payload)> Commands { get; } = [];

        public int ReadCalls { get; private set; }

        public Task<Result<AdditionFeatureState>> GetStateAsync(
            AdditionId id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionFeatureState>.Ok(
                States.TryGetValue(id.Value, out var state)
                    ? state
                    : new AdditionFeatureState(false, false, false, null, null, [])));

        public Task<Result<string?>> ExecuteCommandAsync(
            AdditionId id,
            string command,
            string? payload = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add((id, command, payload));
            return Task.FromResult(
                CommandResults.TryGetValue((id.Value, command), out var result)
                    ? result
                    : Result<string?>.Fail("additions.command_failed", "command not configured"));
        }

        public Task<Result<byte[]>> ReadDataFileAsync(
            AdditionId id,
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            return Task.FromResult(
                Files.TryGetValue((id.Value, relativePath), out var bytes)
                    ? Result<byte[]>.Ok(bytes)
                    : Result<byte[]>.Fail("additions.data_file_missing", $"missing {relativePath}"));
        }
    }
}
