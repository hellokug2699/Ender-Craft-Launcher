// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Text.Json;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Minecraft.GitHub;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Network;
using Xunit;

namespace Ecl.App.Tests.Tools;

/// <summary>P1 优先级 6–9 的扩展原生页面：性能分析、网络诊断、NBT 浏览器与 GitHub 项目中心。</summary>
public sealed class AdditionPagesSixToNineTests
{
    [Fact]
    public async Task PerformanceProfilerPageRendersHotspotsThreadsAndCallTreeFromCommand()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        var instances = new FakeInstanceService();
        instances.Instances.Add(DemoInstance());
        var page = new PerformanceProfilerPageViewModel(instances, service, localizer);
        await page.ActivateAsync();
        Assert.False(page.IsReady);
        Assert.True(page.ShowInstallHint);

        service.States["ecl.performance-profiler"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        service.CommandResults[("ecl.performance-profiler", "analyze")] = Result<string?>.Ok(
            """
            {
              "sampleCount": 3,
              "mspt": { "sampleCount": 3, "average": 46.67, "minimum": 30, "maximum": 60 },
              "hotspots": [
                { "frame": "net.minecraft.world.World.tick", "totalSamples": 3, "selfSamples": 3, "totalPercent": 100, "selfPercent": 100 }
              ],
              "threads": [
                { "name": "Server thread", "samples": 2, "percent": 66.67, "topFrame": "net.minecraft.world.World.tick" }
              ],
              "callTree": [
                { "frame": "net.minecraft.world.World.tick", "samples": 3, "children": [ { "frame": "net.minecraft.A.update", "samples": 1, "children": [] } ] }
              ],
              "note": "导入证据只聚合文件中的样本。"
            }
            """);
        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.Equal("demo", page.SelectedInstance!.Id);
        Assert.Contains("Spark", page.BackendNote, StringComparison.Ordinal);
        Assert.False(page.CanUseLiveSession);
        Assert.Contains("未授予", page.LiveNote, StringComparison.Ordinal);
        await page.StartLiveCommand.ExecuteAsync(null);
        Assert.Contains("未授予", page.LiveStatusText, StringComparison.Ordinal);

        await page.AnalyzeCommand.ExecuteAsync(null);

        var command = Assert.Single(service.Commands);
        Assert.Equal(("ecl.performance-profiler", "analyze"), (command.Id.Value, command.Command));
        Assert.Contains(".ecl/profiler/profile.json", command.Payload, StringComparison.Ordinal);
        Assert.Single(page.Hotspots);
        Assert.Equal("net.minecraft.world.World.tick", page.Hotspots[0].Frame);
        Assert.Contains("100", page.Hotspots[0].TotalText, StringComparison.Ordinal);
        Assert.Single(page.Threads);
        Assert.Contains("Server thread", page.Threads[0].Name, StringComparison.Ordinal);
        Assert.Equal(2, page.CallTreeLines.Count);
        Assert.Contains("MSPT", page.Summary, StringComparison.Ordinal);
        Assert.Contains("46.67", page.Summary, StringComparison.Ordinal);
        Assert.Contains("分析完成", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PerformanceProfilerPageRunsHostManagedLiveSessionAndRendersAnalysis()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.performance-profiler"] = new AdditionFeatureState(true, true, true, "0.1.0", null, [])
        {
            GrantedCapabilities = [PerformanceProfilerPageViewModel.ProfilerSessionCapabilityId],
        };
        service.CommandResults[("ecl.performance-profiler", "live-backends")] = Result<string?>.Ok(
            """
            {"backends":[{"id":"jfr","displayName":"JVM Flight Recorder (JFR)","available":true,"liveCapture":true,"note":"需要目标 JDK 包含 jcmd/jfr"}]}
            """);
        service.CommandResults[("ecl.performance-profiler", "live-start")] = Result<string?>.Ok(
            """
            {"sessionId":"s-live-1","backendId":"jfr","instanceId":"demo","state":"running","startedAt":"2026-12-27T15:00:00Z"}
            """);
        service.CommandResults[("ecl.performance-profiler", "live-stop")] = Result<string?>.Ok(
            """
            {"sessionId":"s-live-1","backendId":"jfr","instanceId":"demo","state":"completed","startedAt":"2026-12-27T15:00:00Z","completedAt":"2026-12-27T15:00:30Z","outputBytes":2048,"outputSha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}
            """);
        service.CommandResults[("ecl.performance-profiler", "live-analyze")] = Result<string?>.Ok(
            """
            {
              "sampleCount": 2,
              "hotspots": [
                { "frame": "net.minecraft.server.MinecraftServer.tick", "totalSamples": 2, "selfSamples": 2, "totalPercent": 100, "selfPercent": 100 }
              ],
              "threads": [
                { "name": "Server thread", "samples": 2, "percent": 100, "topFrame": "net.minecraft.server.MinecraftServer.tick" }
              ],
              "callTree": [
                { "frame": "net.minecraft.server.MinecraftServer.tick", "samples": 2, "children": [] }
              ],
              "sampling": { "source": "jfr", "totalEvents": 2, "retainedSamples": 2, "truncated": false },
              "note": "JFR 实时采样证据只代表本次会话窗口内的线程 CPU 样本。"
            }
            """);
        var instances = new FakeInstanceService();
        instances.Instances.Add(DemoInstance());
        var page = new PerformanceProfilerPageViewModel(instances, service, localizer);

        await page.ActivateAsync();
        Assert.True(page.CanUseLiveSession);
        var backend = Assert.Single(page.LiveBackends);
        Assert.Equal("jfr", backend.Id);
        Assert.Equal("jfr", page.SelectedLiveBackend!.Id);
        Assert.Contains("JFR", page.LiveNote, StringComparison.Ordinal);

        page.LiveDurationSeconds = "30";
        await page.StartLiveCommand.ExecuteAsync(null);
        var start = Assert.Single(service.Commands, item => item.Command == "live-start");
        Assert.Contains("\"instanceId\":\"demo\"", start.Payload, StringComparison.Ordinal);
        Assert.Contains("\"backendId\":\"jfr\"", start.Payload, StringComparison.Ordinal);
        Assert.Contains("\"durationSeconds\":30", start.Payload, StringComparison.Ordinal);
        Assert.True(page.IsLiveRunning);
        Assert.Contains("实时采样已开始", page.LiveStatusText, StringComparison.Ordinal);

        await page.StopLiveCommand.ExecuteAsync(null);
        var stop = Assert.Single(service.Commands, item => item.Command == "live-stop");
        Assert.Contains("\"sessionId\":\"s-live-1\"", stop.Payload, StringComparison.Ordinal);
        var analyze = Assert.Single(service.Commands, item => item.Command == "live-analyze");
        Assert.Contains("\"sessionId\":\"s-live-1\"", analyze.Payload, StringComparison.Ordinal);
        Assert.False(page.IsLiveRunning);
        Assert.Single(page.Hotspots);
        Assert.Equal("net.minecraft.server.MinecraftServer.tick", page.Hotspots[0].Frame);
        Assert.Single(page.Threads);
        Assert.Single(page.CallTreeLines);
        Assert.Contains("2", page.Summary, StringComparison.Ordinal);
        Assert.Contains("实时分析完成", page.LiveStatusText, StringComparison.Ordinal);
        Assert.Contains("分析完成", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NetworkDiagnosticsPageProbesSelectedTargetsAndManagesLocalHistory()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.network-diagnostics"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        service.CommandResults[("ecl.network-diagnostics", "targets")] = Result<string?>.Ok(
            """
            {"targets":[
              {"id":"mojang","displayName":"Mojang 版本元数据","host":"launchermeta.mojang.com","origin":"https://launchermeta.mojang.com","category":"minecraft"},
              {"id":"github","displayName":"GitHub API","host":"api.github.com","origin":"https://api.github.com","category":"project"}
            ]}
            """);
        service.CommandResults[("ecl.network-diagnostics", "history")] = Result<string?>.Ok(
            """
            {"entries":[{"runId":"run1","startedAt":"2026-12-27T00:00:00Z","results":[{"targetId":"github"}]}],"count":1}
            """);
        service.CommandResults[("ecl.network-diagnostics", "probe")] = Result<string?>.Ok(
            """
            {
              "runId":"run2",
              "path":{"kind":"host-https-gateway","label":"ECL 宿主 HTTPS 网关（沿用当前代理配置）"},
              "privacyNote":"结果默认只保存在本扩展数据目录，不上传。",
              "results":[
                {"targetId":"github","displayName":"GitHub API","host":"api.github.com","origin":"https://api.github.com","category":"project",
                 "path":"host-https-gateway","pathLabel":"ECL 宿主 HTTPS 网关（沿用当前代理配置）","reachedApplication":true,"statusCode":200,"latencyMs":123.4,
                 "summary":"已到达应用层（HTTP 200）。","stages":[
                   {"stage":"dns","status":"notApplicable","detail":"由宿主网关执行"},
                   {"stage":"http","status":"success","milliseconds":123.4,"detail":"HTTP 200"}
                 ]},
                {"targetId":"mojang","displayName":"Mojang 版本元数据","host":"launchermeta.mojang.com","origin":"https://launchermeta.mojang.com","category":"minecraft",
                 "path":"host-https-gateway","pathLabel":"ECL 宿主 HTTPS 网关（沿用当前代理配置）","reachedApplication":true,"statusCode":403,"latencyMs":80,
                 "summary":"已连接服务端并收到 HTTP 403（网络已连通，服务端返回应用层状态）。","stages":[
                   {"stage":"dns","status":"notApplicable","detail":"由宿主网关执行"},
                   {"stage":"http","status":"success","milliseconds":80,"detail":"HTTP 403"}
                 ]}
              ],
              "historySaved":true
            }
            """);
        service.CommandResults[("ecl.network-diagnostics", "clear-history")] = Result<string?>.Ok("{\"cleared\":true}");
        var native = new FakeNativeNetworkDiagnostics();
        var page = new NetworkDiagnosticsPageViewModel(service, localizer, native);

        await page.ActivateAsync();

        Assert.True(page.IsReady);
        // 未发起对比前不显示原生分阶段/对比区（直连或未勾选时不出现空区块）。
        Assert.False(page.ShowNativeStages);
        Assert.Contains("DNS", page.NativeNote, StringComparison.Ordinal);
        Assert.Equal(2, page.Targets.Count);
        Assert.All(page.Targets, target => Assert.True(target.IsSelected));
        Assert.Single(page.History);

        Assert.Contains("代理", page.CurrentPathNote, StringComparison.Ordinal);
        Assert.True(page.CanComparePaths);
        Assert.False(page.CompareDirect);

        // 未勾选对比时，只执行经宿主 HTTPS 网关的探测，不额外发起直连探测。
        await page.ProbeCommand.ExecuteAsync(null);

        var probe = Assert.Single(service.Commands, item => item.Command == "probe");
        Assert.Contains("\"targetIds\":[\"mojang\",\"github\"]", probe.Payload, StringComparison.Ordinal);
        Assert.Equal(2, page.Results.Count);
        Assert.Contains("已到达应用层", page.Results[0].OutcomeText, StringComparison.Ordinal);
        Assert.Contains("403", page.Results[1].OutcomeText, StringComparison.Ordinal);
        Assert.Contains("123.4", page.Results[0].LatencyText, StringComparison.Ordinal);
        Assert.Contains("网络已连通", page.Results[1].Summary, StringComparison.Ordinal);
        Assert.Contains("http: success", page.Results[0].StagesText, StringComparison.Ordinal);
        Assert.Contains("ECL 宿主 HTTPS 网关", page.PathNote, StringComparison.Ordinal);
        Assert.Contains("不上传", page.PrivacyNote, StringComparison.Ordinal);
        Assert.Empty(page.NativeResults);
        Assert.Empty(native.RequestedTargetIds);
        Assert.False(page.ShowNativeStages);
        Assert.Contains("未发起直连对比", page.NativeStatus, StringComparison.Ordinal);

        // 由用户明确勾选对比后，分别探测当前业务路径与直连，两条路径的结果分开展示。
        page.CompareDirect = true;
        await page.ProbeCommand.ExecuteAsync(null);

        Assert.Equal(2, page.NativeResults.Count);
        Assert.Equal(2, page.DirectResults.Count);
        Assert.Equal(2, page.ComparisonRows.Count);
        Assert.True(page.ShowNativeStages);
        var nativeRow = page.NativeResults[0];
        Assert.Contains("代理", nativeRow.PathText, StringComparison.Ordinal);
        Assert.Contains("dns: success (4.2 ms)", nativeRow.StagesText, StringComparison.Ordinal);
        Assert.Contains("直连", page.DirectResults[0].PathText, StringComparison.Ordinal);
        Assert.Contains("总耗时差", page.ComparisonRows[0].DeltaText, StringComparison.Ordinal);
        Assert.Contains("路径对比完成", page.NativeStatus, StringComparison.Ordinal);
        Assert.Contains("代理", page.NativeNote, StringComparison.Ordinal);
        Assert.Contains("mojang", native.RequestedTargetIds);
        Assert.Contains("github", native.RequestedTargetIds);

        // 对比失败时仍显示原生分阶段区域与失败原因，而不是把错误藏在隐藏区块里。
        native.FailComparison = true;
        await page.ProbeCommand.ExecuteAsync(null);
        Assert.Empty(page.NativeResults);
        Assert.Empty(page.ComparisonRows);
        Assert.True(page.ShowNativeStages);
        Assert.Contains("原生分阶段探测失败", page.NativeStatus, StringComparison.Ordinal);

        await page.ClearHistoryCommand.ExecuteAsync(null);
        Assert.Empty(page.History);
        Assert.Contains("已清除", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NbtExplorerPageInspectsAndFiltersNodesAndShowsReadOnlyBoundary()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        const string fileHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        service.States["ecl.nbt-explorer"] = new AdditionFeatureState(true, true, true, "0.1.0", null, [])
        {
            GrantedCapabilities = [NbtExplorerPageViewModel.WriteCapabilityId],
        };
        service.CommandResults[("ecl.nbt-explorer", "inspect")] = Result<string?>.Ok(
            """
            {
              "input":{"instanceId":"demo","relativePath":"saves/New World/level.dat","bytes":120,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
              "summary":{"rootType":"Compound","rootName":"","totalNodes":3,"matchedNodes":3,"returnedNodes":3,"truncated":false,"search":null},
              "nodes":[
                {"path":"","name":"","type":"Compound","value":"<复合，2 项>","depth":0},
                {"path":"LevelName","name":"LevelName","type":"String","value":"Demo World","depth":1},
                {"path":"Items[0]/id","name":"id","type":"String","value":"minecraft:stone","depth":3}
              ]
            }
            """);
        service.CommandResults[("ecl.nbt-explorer", "edit")] = Result<string?>.Ok(
            """
            {
              "input":{"instanceId":"demo","relativePath":"saves/New World/level.dat","bytesBefore":120,"bytesAfter":126,"sha256Before":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","sha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
              "applied":[{"op":"set","path":"LevelName","type":"String"}],
              "written":true,
              "unchanged":false
            }
            """);
        var instances = new FakeInstanceService();
        instances.Instances.Add(DemoInstance());
        var page = new NbtExplorerPageViewModel(instances, service, localizer);

        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.Contains("只读", page.ReadOnlyNote, StringComparison.Ordinal);
        Assert.True(page.CanEdit);
        Assert.Contains("已获写入授权", page.EditPermissionNote, StringComparison.Ordinal);
        Assert.Equal("String", page.SelectedEditType!.Type);

        await page.InspectCommand.ExecuteAsync(null);
        var inspect = Assert.Single(service.Commands, item => item.Command == "inspect");
        Assert.Contains("\"relativePath\":\"saves/New World/level.dat\"", inspect.Payload, StringComparison.Ordinal);
        Assert.Equal(3, page.Nodes.Count);
        Assert.Contains("3", page.Summary, StringComparison.Ordinal);
        Assert.Contains("已解析", page.Status, StringComparison.Ordinal);

        page.EditPath = "LevelName";
        page.EditValue = "Changed World";
        page.ConfirmEdit = false;
        await page.SetValueCommand.ExecuteAsync(null);
        Assert.Contains("勾选确认", page.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(service.Commands, item => item.Command == "edit");

        page.ConfirmEdit = true;
        await page.SetValueCommand.ExecuteAsync(null);
        var edit = Assert.Single(service.Commands, item => item.Command == "edit");
        Assert.Contains($"\"expectedSha256\":\"{fileHash}\"", edit.Payload, StringComparison.Ordinal);
        Assert.Contains("\"op\":\"set\"", edit.Payload, StringComparison.Ordinal);
        Assert.Contains("\"path\":\"LevelName\"", edit.Payload, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"String\"", edit.Payload, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"Changed World\"", edit.Payload, StringComparison.Ordinal);
        Assert.Contains("已应用 1 项修改", page.Status, StringComparison.Ordinal);
        Assert.False(page.ConfirmEdit);

        page.SearchText = "stone";
        page.SearchCommand.Execute(null);
        var match = Assert.Single(page.Nodes);
        Assert.Equal("Items[0]/id", match.Path);
        Assert.Equal("minecraft:stone", match.Value);

        page.ClearSearchCommand.Execute(null);
        Assert.Equal(3, page.Nodes.Count);

        service.States["ecl.nbt-explorer"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        await page.ActivateAsync();
        Assert.False(page.CanEdit);
        Assert.Contains("未获授权", page.EditPermissionNote, StringComparison.Ordinal);
        page.ConfirmEdit = true;
        await page.SetValueCommand.ExecuteAsync(null);
        Assert.Contains("编辑已禁用", page.Status, StringComparison.Ordinal);
        Assert.Equal(1, service.Commands.Count(item => item.Command == "edit"));

        service.CommandResults[("ecl.nbt-explorer", "inspect")] =
            Result<string?>.Fail("nbt_explorer.invalid_nbt", "无法解析 NBT：bad data");
        await page.InspectCommand.ExecuteAsync(null);
        Assert.Contains("读取 NBT 失败", page.Status, StringComparison.Ordinal);
        Assert.Empty(page.Nodes);
    }

    [Fact]
    public async Task GitHubProjectCenterPageLoadsReleasesIssuesAndResolvesReferences()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.github-project-center"] = new AdditionFeatureState(true, true, true, "0.1.0", null, []);
        service.CommandResults[("ecl.github-project-center", "releases")] = Result<string?>.Ok(
            """
            {"repository":"hellokug2699/Ender-Craft-Launcher","releases":[
              {"id":10,"tagName":"v1.0.0","name":"Release 1.0.0","draft":false,"prerelease":false,"publishedAt":"2026-12-26T00:00:00Z","htmlUrl":"https://github.com/hellokug2699/Ender-Craft-Launcher/releases/tag/v1.0.0","bodyPreview":"Notes body"}
            ]}
            """);
        service.CommandResults[("ecl.github-project-center", "issues")] = Result<string?>.Ok(
            """
            {"repository":"hellokug2699/Ender-Craft-Launcher","state":"open","issues":[
              {"id":20,"number":7,"title":"Bug report","state":"open","author":"alice","isPullRequest":false,"createdAt":"2026-12-26T00:00:00Z","updatedAt":"2026-12-26T01:00:00Z","htmlUrl":"https://github.com/hellokug2699/Ender-Craft-Launcher/issues/7","bodyPreview":"Steps"}
            ]}
            """);
        service.CommandResults[("ecl.github-project-center", "pulls")] = Result<string?>.Ok(
            """
            {"repository":"hellokug2699/Ender-Craft-Launcher","state":"open","pulls":[
              {"id":40,"number":12,"title":"Improve diagnostics","state":"open","draft":true,"merged":false,"author":"carol","headRef":"feature/diag","baseRef":"main","createdAt":"2026-12-26T03:00:00Z","updatedAt":"2026-12-26T04:00:00Z","htmlUrl":"https://github.com/hellokug2699/Ender-Craft-Launcher/pull/12","bodyPreview":"PR body"}
            ]}
            """);
        service.CommandResults[("ecl.github-project-center", "resolve")] = Result<string?>.Ok(
            """
            {"accepted":true,"rejection":null,"resource":{"kind":"Issue","owner":"hellokug2699","repository":"Ender-Craft-Launcher","identifier":"42","path":null,"anchor":null,"route":"github://repository/issues/42"}}
            """);
        var page = new GitHubProjectCenterPageViewModel(service, localizer);

        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.Contains("固定仓库", page.BoundaryNote, StringComparison.Ordinal);

        await page.LoadReleasesCommand.ExecuteAsync(null);
        Assert.Single(page.Items);
        Assert.Equal("Release 1.0.0", page.Items[0].PrimaryText);
        Assert.Contains("v1.0.0", page.Items[0].MetaText, StringComparison.Ordinal);
        Assert.Equal("Notes body", page.Items[0].BodyPreview);
        Assert.Equal("Releases", page.ListTitle);

        await page.LoadIssuesCommand.ExecuteAsync(null);
        var issueCommand = service.Commands.Last(item => item.Command == "issues");
        Assert.Contains("\"state\":\"open\"", issueCommand.Payload, StringComparison.Ordinal);
        Assert.Single(page.Items);
        Assert.Contains("#7 Bug report", page.Items[0].PrimaryText, StringComparison.Ordinal);
        Assert.Contains("alice", page.Items[0].MetaText, StringComparison.Ordinal);
        Assert.Equal("Issues", page.ListTitle);

        await page.LoadPullsCommand.ExecuteAsync(null);
        var pullsCommand = service.Commands.Last(item => item.Command == "pulls");
        Assert.Contains("\"state\":\"open\"", pullsCommand.Payload, StringComparison.Ordinal);
        Assert.Single(page.Items);
        Assert.Contains("#12 Improve diagnostics", page.Items[0].PrimaryText, StringComparison.Ordinal);
        Assert.Contains("Pull Request", page.Items[0].MetaText, StringComparison.Ordinal);
        Assert.Contains("feature/diag → main", page.Items[0].MetaText, StringComparison.Ordinal);
        Assert.Contains("草稿", page.Items[0].MetaText, StringComparison.Ordinal);
        Assert.Equal("Pull Requests", page.ListTitle);

        page.ResolveInput = "https://github.com/hellokug2699/Ender-Craft-Launcher/issues/42";
        await page.ResolveCommand.ExecuteAsync(null);
        Assert.Contains("Issue", page.ResolveResult, StringComparison.Ordinal);
        Assert.Contains("github://repository/issues/42", page.ResolveResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitHubProjectCenterPageConnectsAuthorizesAndSubmitsConfirmedActions()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var service = new FakeAdditionFeatureService();
        service.States["ecl.github-project-center"] = new AdditionFeatureState(true, true, true, "0.1.0", null, [])
        {
            GrantedCapabilities =
            [
                GitHubProjectCenterPageViewModel.AuthorizedReadCapability,
                GitHubProjectCenterPageViewModel.AuthorizedWriteCapability,
            ],
        };
        service.CommandResults[("ecl.github-project-center", "account")] =
            Result<string?>.Ok("""{"connected":true,"login":"alice"}""");
        service.CommandResults[("ecl.github-project-center", "discussions")] = Result<string?>.Ok(
            """
            {"repository":"hellokug2699/Ender-Craft-Launcher","discussions":[
              {"id":"D1","number":5,"title":"Roadmap ideas","bodyPreview":"Discussion preview","category":"Ideas","author":"alice","url":"https://github.com/hellokug2699/Ender-Craft-Launcher/discussions/5"}
            ]}
            """);
        service.CommandResults[("ecl.github-project-center", "create-issue")] = Result<string?>.Ok(
            """{"repository":"hellokug2699/Ender-Craft-Launcher","issue":{"number":15,"title":"Bug","state":"open","htmlUrl":"https://github.com/hellokug2699/Ender-Craft-Launcher/issues/15"}}""");
        service.CommandResults[("ecl.github-project-center", "create-comment")] = Result<string?>.Ok(
            """{"repository":"hellokug2699/Ender-Craft-Launcher","issueNumber":7,"comment":{"id":99,"htmlUrl":"https://github.com/hellokug2699/Ender-Craft-Launcher/issues/7#issuecomment-99"}}""");
        service.CommandResults[("ecl.github-project-center", "update-issue")] = Result<string?>.Ok(
            """{"repository":"hellokug2699/Ender-Craft-Launcher","issue":{"number":7,"title":"New title","state":"open"}}""");
        service.CommandResults[("ecl.github-project-center", "close-issue")] = Result<string?>.Ok(
            """{"repository":"hellokug2699/Ender-Craft-Launcher","issue":{"number":7,"title":"New title","state":"closed"}}""");
        var auth = new FakeGitHubAuthService();
        var page = new GitHubProjectCenterPageViewModel(service, localizer, auth);
        string? notifiedStatus = null;
        page.NotifyAuthConnected = text => notifiedStatus = text;

        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.True(page.IsAuthSupported);
        Assert.False(page.IsGitHubConnected);
        Assert.False(page.CanCreateIssue);
        Assert.False(page.CanLoadDiscussions);
        Assert.Contains("未连接", page.AuthStatusText, StringComparison.Ordinal);

        await page.LoadDiscussionsCommand.ExecuteAsync(null);
        Assert.Contains("需要先连接 GitHub", page.DiscussionStatus, StringComparison.Ordinal);
        Assert.DoesNotContain(service.Commands, item => item.Command == "discussions");

        await page.StartAuthCommand.ExecuteAsync(null);
        Assert.Equal("ABCD-EFGH", page.DeviceUserCode);
        Assert.True(page.IsAwaitingAuthorization);
        Assert.Contains("ABCD-EFGH", page.AuthStatusText, StringComparison.Ordinal);

        auth.NextPoll = new GitHubAuthorizationPollResult(GitHubAuthorizationPollStatus.Connected);
        await page.PollAuthCommand.ExecuteAsync(null);
        Assert.True(page.IsGitHubConnected);
        Assert.False(page.IsAwaitingAuthorization);
        Assert.Contains("@alice", page.AuthStatusText, StringComparison.Ordinal);
        Assert.NotNull(notifiedStatus);
        Assert.Contains("@alice", notifiedStatus, StringComparison.Ordinal);
        Assert.True(page.CanLoadDiscussions);
        Assert.True(page.CanCreateIssue);

        await page.LoadDiscussionsCommand.ExecuteAsync(null);
        var discussion = Assert.Single(page.Discussions);
        Assert.Contains("#5 Roadmap ideas", discussion.PrimaryText, StringComparison.Ordinal);
        Assert.Contains("Ideas", discussion.MetaText, StringComparison.Ordinal);
        Assert.Contains("已加载 1 个 Discussion", page.DiscussionStatus, StringComparison.Ordinal);

        // 未勾选确认前不得提交写入。
        page.IssueTitle = "Bug";
        page.IssueBody = "Details";
        await page.CreateIssueCommand.ExecuteAsync(null);
        Assert.Contains("请先勾选确认项", page.IssueSubmitStatus, StringComparison.Ordinal);
        Assert.DoesNotContain(service.Commands, item => item.Command == "create-issue");

        page.ConfirmIssueSubmit = true;
        await page.CreateIssueCommand.ExecuteAsync(null);
        var issueCommand = Assert.Single(service.Commands, item => item.Command == "create-issue");
        Assert.Contains("\"title\":\"Bug\"", issueCommand.Payload, StringComparison.Ordinal);
        Assert.Contains("已创建 Issue #15", page.IssueSubmitStatus, StringComparison.Ordinal);
        Assert.False(page.ConfirmIssueSubmit);
        Assert.Equal(string.Empty, page.IssueTitle);

        page.CommentIssueNumber = "7";
        page.CommentBody = "Thanks";
        page.ConfirmCommentSubmit = true;
        await page.CreateCommentCommand.ExecuteAsync(null);
        Assert.Contains("Issue #7", page.CommentStatus, StringComparison.Ordinal);
        var commentCommand = Assert.Single(service.Commands, item => item.Command == "create-comment");
        Assert.Contains("\"issueNumber\":7", commentCommand.Payload, StringComparison.Ordinal);

        page.ManageIssueNumber = "7";
        page.ManageIssueTitle = "New title";
        page.ManageIssueBody = "New body";
        page.ConfirmManageSubmit = true;
        await page.UpdateIssueCommand.ExecuteAsync(null);
        Assert.Contains("已更新 Issue #7", page.ManageStatus, StringComparison.Ordinal);
        Assert.False(page.ConfirmManageSubmit);

        page.ConfirmManageSubmit = true;
        await page.CloseIssueCommand.ExecuteAsync(null);
        Assert.Contains("已关闭 Issue #7", page.ManageStatus, StringComparison.Ordinal);

        await page.SignOutCommand.ExecuteAsync(null);
        Assert.False(page.IsGitHubConnected);
        Assert.Contains("已断开", page.AuthStatusText, StringComparison.Ordinal);
        Assert.Empty(page.Discussions);
    }

    [Fact]
    public void ShellEntersSettingsBeforeSwitchingToAdditionsManagement()
    {
        var shell = ReadSource("src/ECL.App/Shell/ShellViewModel.cs");
        var start = shell.IndexOf("private void OpenAdditionsManagement()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = shell.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var method = shell[start..end];

        var activateSettings = method.IndexOf("ActivateDestination(\"settings\")", StringComparison.Ordinal);
        var activateAdditions = method.IndexOf("TryActivate(SettingsPageKeys.Additions)", StringComparison.Ordinal);
        Assert.True(activateSettings >= 0);
        Assert.True(activateAdditions > activateSettings);
    }

    [Fact]
    public void ToolsCenterRegistersSixToNinePagesAndTemplates()
    {
        var catalog = ReadSource("src/ECL.App/ViewModels/ToolsCenterCatalog.cs");
        Assert.Contains("\"performance-profiler-addition\"", catalog, StringComparison.Ordinal);
        Assert.Contains("\"network-diagnostics-addition\"", catalog, StringComparison.Ordinal);
        Assert.Contains("\"nbt-explorer-addition\"", catalog, StringComparison.Ordinal);
        Assert.Contains("\"github-project-center\"", catalog, StringComparison.Ordinal);

        var xaml = ReadSource("src/ECL.App/Views/ToolsView.xaml") + "\n" + ReadSource("src/ECL.App/Themes/ToolPageTemplates.xaml");
        Assert.Contains("DataType=\"{x:Type vm:PerformanceProfilerPageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataType=\"{x:Type vm:NetworkDiagnosticsPageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataType=\"{x:Type vm:NbtExplorerPageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataType=\"{x:Type vm:GitHubProjectCenterPageViewModel}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding AnalyzeCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding StartLiveCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding StopLiveCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding ProbeCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding InspectCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding SetValueCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding RemoveNodeCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding LoadReleasesCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding LoadPullsCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding ResolveCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"{Binding ShowNativeStages, Converter={StaticResource BoolToVisibility}}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding StartAuthCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding PollAuthCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding LoadDiscussionsCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding CreateIssueCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding CreateCommentCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding UpdateIssueCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding CloseIssueCommand}", xaml, StringComparison.Ordinal);
        Assert.Contains("additions.page.installHint", xaml, StringComparison.Ordinal);

        var app = ReadSource("src/ECL.App/App.xaml.cs");
        Assert.Contains("PerformanceProfilerPageViewModel", app, StringComparison.Ordinal);
        Assert.Contains("NetworkDiagnosticsPageViewModel", app, StringComparison.Ordinal);
        Assert.Contains("NbtExplorerPageViewModel", app, StringComparison.Ordinal);
        Assert.Contains("GitHubProjectCenterPageViewModel", app, StringComparison.Ordinal);
    }

    private static GameInstance DemoInstance() => new()
    {
        Id = "demo",
        Name = "Demo",
        GameVersion = "1.20.1",
        VersionId = "1.20.1",
    };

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

    private sealed class FakeGitHubAuthService : IGitHubAuthService
    {
        private bool _connected;

        public bool IsSupported => true;

        public string ClientId => GitHubAppDefaults.ClientId;

        public GitHubAuthorizationPollResult NextPoll { get; set; } =
            new(GitHubAuthorizationPollStatus.Pending, 5, "等待授权");

        public Task<Result<GitHubDeviceAuthorization>> StartDeviceAuthorizationAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<GitHubDeviceAuthorization>.Ok(new GitHubDeviceAuthorization(
                "ABCD-EFGH",
                "https://github.com/login/device",
                900,
                5,
                DateTimeOffset.UtcNow.AddMinutes(15))));

        public Task<Result<GitHubAuthorizationPollResult>> PollAuthorizationAsync(
            CancellationToken cancellationToken = default)
        {
            if (NextPoll.Status == GitHubAuthorizationPollStatus.Connected)
            {
                _connected = true;
            }

            return Task.FromResult(Result<GitHubAuthorizationPollResult>.Ok(NextPoll));
        }

        public Task<Result<bool>> IsConnectedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<bool>.Ok(_connected));

        public Task<Result> SignOutAsync(CancellationToken cancellationToken = default)
        {
            _connected = false;
            return Task.FromResult(Result.Ok());
        }

        public Task<string?> GetValidAccessTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(_connected ? "host-only-token" : null);
    }

    private sealed class FakeNativeNetworkDiagnostics : INetworkDiagnosticsService
    {
        public static readonly NetworkPath CurrentProxyPath = new("proxy", new Uri("http://127.0.0.1:7890"));

        public IReadOnlyList<NetworkTarget> Targets { get; } = [];

        public List<string> RequestedTargetIds { get; } = [];

        public bool FailComparison { get; set; }

        public NetworkPath ResolveCurrentPath() => CurrentProxyPath;

        public async Task<Result<NetworkComparison>> CompareAsync(
            IReadOnlyList<string>? targetIds = null,
            NetworkProbeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (FailComparison)
            {
                return Result<NetworkComparison>.Fail("network.probe_failed", "模拟对比失败");
            }

            var current = await RunAsync(targetIds, CurrentProxyPath, options, cancellationToken).ConfigureAwait(false);
            var direct = await RunAsync(targetIds, NetworkPath.Direct, options, cancellationToken).ConfigureAwait(false);
            Assert.True(current.IsSuccess);
            Assert.True(direct.IsSuccess);
            var pairs = current.Value!.Results
                .Zip(direct.Value!.Results, (left, right) => new NetworkTargetComparison(
                    left.TargetId, left.DisplayName, left.Host, left, right))
                .ToArray();
            var now = DateTimeOffset.UtcNow;
            return Result<NetworkComparison>.Ok(new NetworkComparison(
                now, now, CurrentProxyPath, current.Value!, direct.Value!, pairs));
        }

        public Task<Result<NetworkDiagnosticsRun>> RunAsync(
            IReadOnlyList<string>? targetIds = null,
            NetworkPath? path = null,
            NetworkProbeOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var resolvedPath = path ?? ResolveCurrentPath();
            RequestedTargetIds.AddRange(targetIds ?? []);
            var now = DateTimeOffset.UtcNow;
            var extraProxyLatency = resolvedPath.IsDirect ? 0.0 : 12.0;
            var results = (targetIds is null || targetIds.Count == 0 ? new[] { "github" } : targetIds)
                .Select(id => new NetworkTargetResult(
                    id,
                    id == "github" ? "GitHub API" : "Mojang 版本元数据",
                    id == "github" ? "api.github.com" : "launchermeta.mojang.com",
                    resolvedPath,
                    now,
                    [
                        new NetworkStageResult("dns", NetworkStageStatus.Success, 4.2, "ok"),
                        new NetworkStageResult("tcp", NetworkStageStatus.Success, 8.0, "ok"),
                        new NetworkStageResult("tls", NetworkStageStatus.Success, 20.1, "ok"),
                        new NetworkStageResult("http", NetworkStageStatus.Success, 50.0 + extraProxyLatency, "HTTP 200"),
                    ],
                    true,
                    200,
                    "已到达应用层（HTTP 200）。"))
                .ToArray();
            return Task.FromResult(Result<NetworkDiagnosticsRun>.Ok(
                new NetworkDiagnosticsRun("native-run", now, now, resolvedPath, results)));
        }

        public Task<Result<IReadOnlyList<NetworkDiagnosticsRun>>> ListHistoryAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<NetworkDiagnosticsRun>>.Ok([]));

        public Task<Result> ClearHistoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());
    }

    private sealed class FakeAdditionFeatureService : IAdditionFeatureService
    {
        public Dictionary<string, AdditionFeatureState> States { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string Id, string Command), Result<string?>> CommandResults { get; } = [];

        public List<(AdditionId Id, string Command, string? Payload)> Commands { get; } = [];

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
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Fail("additions.data_file_missing", "not used"));
    }
}
