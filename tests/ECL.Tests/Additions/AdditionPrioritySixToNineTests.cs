// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.World.Nbt;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>P1 排名 6–9：性能分析、网络诊断、NBT 浏览与 GitHub 项目中心的隔离运行时模块。</summary>
public sealed class AdditionPrioritySixToNineTests
{
    [Fact]
    public async Task PerformanceProfilerAggregatesImportedEvidenceAndHonestlyReportsLiveBackend()
    {
        using var fixture = new ModuleAdditionFixture();
        var gateway = new FakeInstanceGateway();
        gateway.Files["inst-a|.ecl/profiler/profile.json"] = Encoding.UTF8.GetBytes("""
            {
              "schemaVersion": 1,
              "backend": "spark-import",
              "profileVersion": "1",
              "capturedAtUtc": "2026-12-27T00:00:00Z",
              "instanceId": "inst-a",
              "samples": [
                { "tick": 1, "mspt": 30, "thread": "Server thread", "stack": ["net.minecraft.world.World.tick", "net.minecraft.A.update"] },
                { "tick": 2, "mspt": 60, "thread": "Server thread", "stack": ["net.minecraft.world.World.tick", "net.minecraft.B.render"] },
                { "tick": 3, "mspt": 50, "thread": "Render thread", "stack": ["net.minecraft.world.World.tick"] }
              ]
            }
            """);
        var caps = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.performance-profiler",
            "0.1.0",
            ModuleAssemblyPath("ECL.PerformanceProfiler.dll"),
            caps,
            new AdditionRuntimeGateways(Instances: gateway));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.performance-profiler");

        var status = await runtime.ExecuteAsync(id, "status");
        Assert.True(status.IsSuccess, status.Error?.ToString());
        Assert.Contains("\"id\":\"ecl.profile-import\"", status.Value);
        Assert.Contains("\"id\":\"spark\"", status.Value);
        Assert.Contains("\"available\":false", status.Value);

        var analyzed = await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = ".ecl/profiler/profile.json",
            topFrames = 5,
        }));
        Assert.True(analyzed.IsSuccess, analyzed.Error?.ToString());
        using (var document = JsonDocument.Parse(analyzed.Value!))
        {
            var root = document.RootElement;
            Assert.Equal(3, root.GetProperty("sampleCount").GetInt32());
            Assert.Equal(46.67, root.GetProperty("mspt").GetProperty("average").GetDouble());
            var hotspot = root.GetProperty("hotspots")[0];
            Assert.Equal("net.minecraft.world.World.tick", hotspot.GetProperty("frame").GetString());
            Assert.Equal(3, hotspot.GetProperty("totalSamples").GetInt32());
            Assert.Equal(100, hotspot.GetProperty("totalPercent").GetDouble());
            Assert.Equal(2, root.GetProperty("threads").GetArrayLength());
            Assert.True(root.GetProperty("callTree").GetArrayLength() > 0);
            Assert.Contains("不把相关性表述为确定性因果结论", root.GetProperty("note").GetString());
        }

        var invalid = await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = ".ecl/profiler/missing.json",
        }));
        Assert.Equal("additions.instance_file_missing", invalid.Error?.Code);

        gateway.Files["inst-a|.ecl/profiler/profile.json"] = Encoding.UTF8.GetBytes("{\"schemaVersion\":2,\"samples\":[]}");
        var unsupported = await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = ".ecl/profiler/profile.json",
        }));
        Assert.Equal("performance_profiler.schema_unsupported", unsupported.Error?.Code);

        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.InstanceFilesRead).IsSuccess);
        var revoked = await runtime.ExecuteAsync(id, "analyze", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = ".ecl/profiler/profile.json",
        }));
        Assert.Equal("additions.capability_denied", revoked.Error?.Code);
    }

    [Fact]
    public async Task NetworkDiagnosticsProbesDeclaredTargetsSavesLocalHistoryAndHonorsGatewayErrors()
    {
        using var fixture = new ModuleAdditionFixture();
        var network = new FakeNetworkGateway();
        network.Responses["https://api.github.com/"] = new AdditionHttpResponse(true, 200, "text/plain", [], null, null, null);
        network.Responses["https://zh.minecraft.wiki/"] = new AdditionHttpResponse(true, 403, "text/html", [], null, null, null);
        network.Responses["https://api.modrinth.com/"] = new AdditionHttpResponse(
            false,
            0,
            null,
            null,
            null,
            "additions.network_timeout",
            "远程请求超时。");
        var caps = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.NetworkHttpRequest, "1.0.0", Required: true)
            {
                Targets =
                [
                    "https://launchermeta.mojang.com",
                    "https://api.modrinth.com",
                    "https://api.curseforge.com",
                    "https://zh.minecraft.wiki",
                    "https://www.mcmod.cn",
                    "https://api.github.com",
                ],
            },
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: false),
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.network-diagnostics",
            "0.1.0",
            ModuleAssemblyPath("ECL.NetworkDiagnostics.dll"),
            caps,
            new AdditionRuntimeGateways(Network: network));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.network-diagnostics");

        var targets = await runtime.ExecuteAsync(id, "targets");
        Assert.True(targets.IsSuccess, targets.Error?.ToString());
        Assert.Contains("\"id\":\"github\"", targets.Value);

        var probed = await runtime.ExecuteAsync(id, "probe", JsonSerializer.Serialize(new
        {
            targetIds = new[] { "github", "wiki", "modrinth" },
            timeoutSeconds = 2,
        }));
        Assert.True(probed.IsSuccess, probed.Error?.ToString());
        using (var document = JsonDocument.Parse(probed.Value!))
        {
            var root = document.RootElement;
            Assert.Equal("host-https-gateway", root.GetProperty("path").GetProperty("kind").GetString());
            Assert.True(root.GetProperty("historySaved").GetBoolean());
            var results = root.GetProperty("results");
            Assert.Equal(3, results.GetArrayLength());
            var github = results.EnumerateArray().Single(item => item.GetProperty("targetId").GetString() == "github");
            Assert.True(github.GetProperty("reachedApplication").GetBoolean());
            Assert.Equal(200, github.GetProperty("statusCode").GetInt32());
            Assert.Equal("success", github.GetProperty("stages")[3].GetProperty("status").GetString());
            var wiki = results.EnumerateArray().Single(item => item.GetProperty("targetId").GetString() == "wiki");
            Assert.True(wiki.GetProperty("reachedApplication").GetBoolean());
            Assert.Equal(403, wiki.GetProperty("statusCode").GetInt32());
            Assert.Contains("不代表网络不可达", wiki.GetProperty("summary").GetString());
            var modrinth = results.EnumerateArray().Single(item => item.GetProperty("targetId").GetString() == "modrinth");
            Assert.False(modrinth.GetProperty("reachedApplication").GetBoolean());
            Assert.Equal("timeout", modrinth.GetProperty("stages")[3].GetProperty("status").GetString());
            Assert.Equal("notApplicable", github.GetProperty("stages")[0].GetProperty("status").GetString());
        }

        Assert.All(network.Requests, request =>
        {
            Assert.Equal("HEAD", request.Method);
            Assert.DoesNotContain(request.Headers.Keys, key => string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase));
        });

        var history = await runtime.ExecuteAsync(id, "history");
        Assert.True(history.IsSuccess, history.Error?.ToString());
        using (var document = JsonDocument.Parse(history.Value!))
        {
            Assert.Equal(1, document.RootElement.GetProperty("count").GetInt32());
        }

        var cleared = await runtime.ExecuteAsync(id, "clear-history");
        Assert.True(cleared.IsSuccess, cleared.Error?.ToString());
        var emptyHistory = await runtime.ExecuteAsync(id, "history");
        using (var document = JsonDocument.Parse(emptyHistory.Value!))
        {
            Assert.Equal(0, document.RootElement.GetProperty("count").GetInt32());
        }

        var unknown = await runtime.ExecuteAsync(id, "probe", "{\"targetIds\":[\"absent\"]}");
        Assert.Equal("network_diagnostics.unknown_target", unknown.Error?.Code);

        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.NetworkHttpRequest).IsSuccess);
        var denied = await runtime.ExecuteAsync(id, "probe", "{\"targetIds\":[\"github\"]}");
        Assert.Equal("additions.capability_denied", denied.Error?.Code);
    }

    [Fact]
    public async Task NbtExplorerReadsAndSearchesNbtThroughControlledInstanceFileAccess()
    {
        using var fixture = new ModuleAdditionFixture();
        var root = NbtTag.Compound();
        root.Add("LevelName", NbtTagType.String, "Demo World");
        root.Add("DataVersion", NbtTagType.Int, 3465);
        var items = NbtTag.List("Items", NbtTagType.Compound);
        var item = NbtTag.Compound();
        item.Add("id", NbtTagType.String, "minecraft:stone");
        item.Add("Count", NbtTagType.Byte, (byte)5);
        items.AddTo(item);
        root.Add(items);
        byte[] nbtBytes;
        using (var buffer = new MemoryStream())
        {
            NbtFile.Write(buffer, root, NbtCompression.None);
            nbtBytes = buffer.ToArray();
        }

        var gateway = new FakeInstanceGateway();
        gateway.Files["inst-a|saves/Demo/level.dat"] = nbtBytes;
        gateway.Files["inst-a|saves/Demo/broken.dat"] = Encoding.UTF8.GetBytes("not-nbt");
        var caps = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.nbt-explorer",
            "0.1.0",
            ModuleAssemblyPath("ECL.NbtExplorer.dll"),
            caps,
            new AdditionRuntimeGateways(Instances: gateway));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.nbt-explorer");

        var inspected = await runtime.ExecuteAsync(id, "inspect", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
        }));
        Assert.True(inspected.IsSuccess, inspected.Error?.ToString());
        using (var document = JsonDocument.Parse(inspected.Value!))
        {
            var result = document.RootElement;
            var summary = result.GetProperty("summary");
            Assert.Equal("Compound", summary.GetProperty("rootType").GetString());
            Assert.Equal(7, summary.GetProperty("totalNodes").GetInt32());
            Assert.False(summary.GetProperty("truncated").GetBoolean());
            var nodes = result.GetProperty("nodes");
            Assert.Contains(nodes.EnumerateArray(), node =>
                node.GetProperty("path").GetString() == "LevelName" &&
                node.GetProperty("type").GetString() == "String" &&
                node.GetProperty("value").GetString() == "Demo World");
            Assert.Contains(nodes.EnumerateArray(), node =>
                node.GetProperty("path").GetString() == "Items[0]/id" &&
                node.GetProperty("value").GetString() == "minecraft:stone");
        }

        var searched = await runtime.ExecuteAsync(id, "inspect", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            search = "stone",
        }));
        Assert.True(searched.IsSuccess, searched.Error?.ToString());
        using (var document = JsonDocument.Parse(searched.Value!))
        {
            var summary = document.RootElement.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("matchedNodes").GetInt32());
            Assert.Equal(1, document.RootElement.GetProperty("nodes").GetArrayLength());
        }

        var broken = await runtime.ExecuteAsync(id, "inspect", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/broken.dat",
        }));
        Assert.Equal("nbt_explorer.invalid_nbt", broken.Error?.Code);

        var missing = await runtime.ExecuteAsync(id, "inspect", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/missing.dat",
        }));
        Assert.Equal("additions.instance_file_missing", missing.Error?.Code);

        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.InstanceFilesRead).IsSuccess);
        var revoked = await runtime.ExecuteAsync(id, "inspect", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
        }));
        Assert.Equal("additions.capability_denied", revoked.Error?.Code);
    }

    [Fact]
    public async Task NbtExplorerControlledEditWritesThroughHostTransactionAndDetectsConflicts()
    {
        using var fixture = new ModuleAdditionFixture();
        var root = NbtTag.Compound();
        root.Add("LevelName", NbtTagType.String, "Demo World");
        root.Add("DataVersion", NbtTagType.Int, 3465);
        var stats = NbtTag.Compound("Stats");
        stats.Add("Deaths", NbtTagType.Int, 2);
        root.Add(stats);
        var items = NbtTag.List("Items", NbtTagType.Compound);
        var item = NbtTag.Compound();
        item.Add("id", NbtTagType.String, "minecraft:stone");
        item.Add("Count", NbtTagType.Byte, (byte)5);
        items.AddTo(item);
        root.Add(items);
        var ids = NbtTag.List("Ids", NbtTagType.Int);
        ids.AddTo(NbtTag.Of(NbtTagType.Int, "", 1));
        ids.AddTo(NbtTag.Of(NbtTagType.Int, "", 2));
        root.Add(ids);
        byte[] nbtBytes;
        using (var buffer = new MemoryStream())
        {
            NbtFile.Write(buffer, root, NbtCompression.Gzip);
            nbtBytes = buffer.ToArray();
        }

        var gateway = new FakeInstanceGateway();
        gateway.Files["inst-a|saves/Demo/level.dat"] = nbtBytes;
        var caps = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesWrite, "1.0.0", Required: false),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.nbt-explorer",
            "0.1.0",
            ModuleAssemblyPath("ECL.NbtExplorer.dll"),
            caps,
            new AdditionRuntimeGateways(Instances: gateway));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.nbt-explorer");

        var inspected = await runtime.ExecuteAsync(id, "inspect", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
        }));
        Assert.True(inspected.IsSuccess, inspected.Error?.ToString());
        string sha256;
        using (var document = JsonDocument.Parse(inspected.Value!))
        {
            sha256 = document.RootElement.GetProperty("input").GetProperty("sha256").GetString()!;
        }

        Assert.Equal(64, sha256.Length);

        var edited = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            expectedSha256 = sha256,
            operations = new object[]
            {
                new { op = "set", path = "LevelName", type = "String", value = "Edited World" },
                new { op = "set", path = "Items[0]/Count", type = "Byte", value = "7" },
                new { op = "set", path = "Stats/Mode", type = "String", value = "hard" },
                new { op = "remove", path = "DataVersion" },
            },
        }));
        Assert.True(edited.IsSuccess, edited.Error?.ToString());
        string newSha256;
        using (var document = JsonDocument.Parse(edited.Value!))
        {
            var result = document.RootElement;
            Assert.True(result.GetProperty("written").GetBoolean());
            Assert.False(result.GetProperty("unchanged").GetBoolean());
            Assert.Equal("gzip", result.GetProperty("compression").GetString());
            Assert.Equal(4, result.GetProperty("applied").GetArrayLength());
            newSha256 = result.GetProperty("input").GetProperty("sha256").GetString()!;
            Assert.NotEqual(sha256, newSha256);
            Assert.Equal(gateway.Files["inst-a|saves/Demo/level.dat"].Length, result.GetProperty("input").GetProperty("bytesAfter").GetInt32());
        }

        Assert.Single(gateway.Writes);
        Assert.Equal(new byte[] { 0x1F, 0x8B }, gateway.Files["inst-a|saves/Demo/level.dat"][..2]);
        var updated = NbtFile.Read(new MemoryStream(gateway.Files["inst-a|saves/Demo/level.dat"], writable: false));
        Assert.Equal("Edited World", updated.Child("LevelName")!.GetString());
        Assert.Null(updated.Child("DataVersion"));
        Assert.Equal("hard", updated.Child("Stats")!.Child("Mode")!.GetString());
        Assert.Equal((byte)7, updated.Child("Items")!.Children[0].Child("Count")!.GetByte());

        var conflict = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            expectedSha256 = sha256,
            operations = new object[] { new { op = "set", path = "LevelName", type = "String", value = "Stale" } },
        }));
        Assert.Equal("nbt_explorer.conflict", conflict.Error?.Code);
        Assert.Single(gateway.Writes);

        var missingPath = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            expectedSha256 = newSha256,
            operations = new object[] { new { op = "set", path = "Missing/Child", type = "Int", value = "1" } },
        }));
        Assert.Equal("nbt_explorer.path_not_found", missingPath.Error?.Code);

        var typeMismatch = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            expectedSha256 = newSha256,
            operations = new object[] { new { op = "set", path = "Ids[0]", type = "String", value = "many" } },
        }));
        Assert.Equal("nbt_explorer.type_mismatch", typeMismatch.Error?.Code);

        var invalidValue = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            expectedSha256 = newSha256,
            operations = new object[] { new { op = "set", path = "Stats/Deaths", type = "Int", value = "abc" } },
        }));
        Assert.Equal("nbt_explorer.value_invalid", invalidValue.Error?.Code);

        var missingSha = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            operations = new object[] { new { op = "remove", path = "Stats/Deaths" } },
        }));
        Assert.Equal("nbt_explorer.input_invalid", missingSha.Error?.Code);
        Assert.Single(gateway.Writes);

        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.InstanceFilesWrite).IsSuccess);
        var beforeDenied = gateway.Files["inst-a|saves/Demo/level.dat"].ToArray();
        var denied = await runtime.ExecuteAsync(id, "edit", JsonSerializer.Serialize(new
        {
            instanceId = "inst-a",
            relativePath = "saves/Demo/level.dat",
            expectedSha256 = newSha256,
            operations = new object[] { new { op = "set", path = "LevelName", type = "String", value = "Denied" } },
        }));
        Assert.Equal("additions.capability_denied", denied.Error?.Code);
        Assert.Single(gateway.Writes);
        Assert.Equal(beforeDenied, gateway.Files["inst-a|saves/Demo/level.dat"]);
    }

    [Fact]
    public async Task GitHubProjectCenterReadsFixedRepositoryAndRejectsOutsideReferences()
    {
        using var fixture = new ModuleAdditionFixture();
        var network = new FakeNetworkGateway();
        network.Responses["https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/releases?per_page=3"] =
            new AdditionHttpResponse(
                true,
                200,
                "application/json",
                Encoding.UTF8.GetBytes("""
                    [
                      { "id": 10, "tag_name": "v1.0.0", "name": "Release 1.0.0", "body": "Notes body", "draft": false, "prerelease": false, "published_at": "2026-12-26T00:00:00Z", "html_url": "https://github.com/hellokug2699/Ender-Craft-Launcher/releases/tag/v1.0.0" }
                    ]
                    """),
                null,
                null,
                null);
        network.Responses["https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/issues?state=open&per_page=2"] =
            new AdditionHttpResponse(
                true,
                200,
                "application/json",
                Encoding.UTF8.GetBytes("""
                    [
                      { "id": 20, "number": 7, "title": "Bug report", "body": "Steps", "state": "open", "user": { "login": "alice" }, "created_at": "2026-12-26T00:00:00Z", "updated_at": "2026-12-26T01:00:00Z", "html_url": "https://github.com/hellokug2699/Ender-Craft-Launcher/issues/7", "pull_request": null }
                    ]
                    """),
                null,
                null,
                null);
        network.Responses["https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/pulls?state=open&per_page=2"] =
            new AdditionHttpResponse(
                true,
                200,
                "application/json",
                Encoding.UTF8.GetBytes("""
                    [
                      { "id": 40, "number": 12, "title": "Improve diagnostics", "body": "PR body", "state": "open", "draft": true, "user": { "login": "carol" }, "head": { "ref": "feature/diag" }, "base": { "ref": "main" }, "created_at": "2026-12-26T03:00:00Z", "updated_at": "2026-12-26T04:00:00Z", "merged_at": null, "html_url": "https://github.com/hellokug2699/Ender-Craft-Launcher/pull/12" }
                    ]
                    """),
                null,
                null,
                null);
        network.Responses["https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/issues/7/comments?per_page=10"] =
            new AdditionHttpResponse(
                true,
                200,
                "application/json",
                Encoding.UTF8.GetBytes("""
                    [ { "id": 30, "body": "Comment body", "user": { "login": "bob" }, "created_at": "2026-12-26T02:00:00Z", "html_url": "https://github.com/hellokug2699/Ender-Craft-Launcher/issues/7#issuecomment-30" } ]
                    """),
                null,
                null,
                null);
        var caps = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.NetworkHttpRequest, "1.0.0", Required: true)
            {
                Targets = ["https://api.github.com"],
            },
        };
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.github-project-center",
            "0.1.0",
            ModuleAssemblyPath("ECL.GitHubProjectCenter.dll"),
            caps,
            new AdditionRuntimeGateways(Network: network));
        await using var _ = runtime;
        var id = AdditionId.Parse("ecl.github-project-center");

        var releases = await runtime.ExecuteAsync(id, "releases", "{\"perPage\":3}");
        Assert.True(releases.IsSuccess, releases.Error?.ToString());
        using (var document = JsonDocument.Parse(releases.Value!))
        {
            var release = document.RootElement.GetProperty("releases")[0];
            Assert.Equal("v1.0.0", release.GetProperty("tagName").GetString());
            Assert.Equal("Release 1.0.0", release.GetProperty("name").GetString());
            Assert.Equal("Notes body", release.GetProperty("bodyPreview").GetString());
        }

        var issues = await runtime.ExecuteAsync(id, "issues", "{\"state\":\"open\",\"perPage\":2}");
        Assert.True(issues.IsSuccess, issues.Error?.ToString());
        using (var document = JsonDocument.Parse(issues.Value!))
        {
            var issue = document.RootElement.GetProperty("issues")[0];
            Assert.Equal(7, issue.GetProperty("number").GetInt32());
            Assert.Equal("alice", issue.GetProperty("author").GetString());
            Assert.False(issue.GetProperty("isPullRequest").GetBoolean());
        }

        var pulls = await runtime.ExecuteAsync(id, "pulls", "{\"state\":\"open\",\"perPage\":2}");
        Assert.True(pulls.IsSuccess, pulls.Error?.ToString());
        using (var document = JsonDocument.Parse(pulls.Value!))
        {
            var pull = document.RootElement.GetProperty("pulls")[0];
            Assert.Equal(12, pull.GetProperty("number").GetInt32());
            Assert.Equal("carol", pull.GetProperty("author").GetString());
            Assert.True(pull.GetProperty("draft").GetBoolean());
            Assert.False(pull.GetProperty("merged").GetBoolean());
            Assert.Equal("feature/diag", pull.GetProperty("headRef").GetString());
            Assert.Equal("main", pull.GetProperty("baseRef").GetString());
        }

        var comments = await runtime.ExecuteAsync(id, "comments", "{\"issueNumber\":7,\"perPage\":10}");
        Assert.True(comments.IsSuccess, comments.Error?.ToString());
        using (var document = JsonDocument.Parse(comments.Value!))
        {
            Assert.Equal("bob", document.RootElement.GetProperty("comments")[0].GetProperty("author").GetString());
        }

        var resolved = await runtime.ExecuteAsync(id, "resolve", "https://github.com/hellokug2699/Ender-Craft-Launcher/issues/42");
        Assert.True(resolved.IsSuccess, resolved.Error?.ToString());
        using (var document = JsonDocument.Parse(resolved.Value!))
        {
            Assert.True(document.RootElement.GetProperty("accepted").GetBoolean());
            Assert.Equal("Issue", document.RootElement.GetProperty("resource").GetProperty("kind").GetString());
            Assert.Equal("github://repository/issues/42", document.RootElement.GetProperty("resource").GetProperty("route").GetString());
        }

        var rejected = await runtime.ExecuteAsync(id, "resolve", "https://github.com/hellokug2699/Ender-Craft-Launcher-Core/issues/1");
        Assert.True(rejected.IsSuccess);
        using (var document = JsonDocument.Parse(rejected.Value!))
        {
            Assert.False(document.RootElement.GetProperty("accepted").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("rejection").GetString()));
        }

        network.Responses["https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/releases?per_page=3"] =
            new AdditionHttpResponse(true, 403, "application/json", [], null, null, null);
        var limited = await runtime.ExecuteAsync(id, "releases", "{\"perPage\":3}");
        Assert.Equal("github.rate_limited", limited.Error?.Code);

        Assert.All(network.Requests, request =>
        {
            Assert.StartsWith("https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/", request.Url, StringComparison.Ordinal);
            Assert.DoesNotContain(request.Headers.Keys, key => string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase));
        });

        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.NetworkHttpRequest).IsSuccess);
        var denied = await runtime.ExecuteAsync(id, "releases", "{\"perPage\":3}");
        Assert.Equal("additions.capability_denied", denied.Error?.Code);
    }

    private static string ModuleAssemblyPath(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "additions", fileName);
        if (File.Exists(path))
        {
            return path;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ECL.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var matches = Directory.EnumerateFiles(
                Path.Combine(directory!.FullName, "additions"),
                fileName,
                SearchOption.AllDirectories)
            .Where(item => item.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
        Assert.NotEmpty(matches);
        return matches[0];
    }

    private sealed class FakeNetworkGateway : IAdditionNetworkGateway
    {
        public Dictionary<string, AdditionHttpResponse> Responses { get; } = new(StringComparer.Ordinal);

        public List<AdditionHttpRequest> Requests { get; } = [];

        public Task<AdditionHttpResponse> SendAsync(
            AdditionHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(
                Responses.TryGetValue(request.Url, out var response)
                    ? response
                    : new AdditionHttpResponse(false, 0, null, null, null, "additions.network_request_failed", "no route"));
        }
    }

    private sealed class FakeInstanceGateway : IAdditionInstanceGateway
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public List<(string Key, byte[] Content)> Writes { get; } = [];

        public Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdditionInstanceSummary>>.Ok(
                [new AdditionInstanceSummary("inst-a", "Demo", "1.20.1", "vanilla", null)]));

        public Task<Result<byte[]>> ReadFileAsync(
            string instanceId,
            string relativePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                Files.TryGetValue($"{instanceId}|{relativePath.Replace('\\', '/')}", out var bytes)
                    ? Result<byte[]>.Ok(bytes)
                    : Result<byte[]>.Fail("additions.instance_file_missing", "missing"));

        public Task<Result> WriteFileAsync(
            string instanceId,
            string relativePath,
            byte[] content,
            CancellationToken cancellationToken = default)
        {
            var key = $"{instanceId}|{relativePath.Replace('\\', '/')}";
            Writes.Add((key, content));
            Files[key] = content;
            return Task.FromResult(Result.Ok());
        }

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
