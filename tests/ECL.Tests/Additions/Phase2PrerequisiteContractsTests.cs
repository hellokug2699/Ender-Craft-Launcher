// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Auth;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Minecraft.Engine.Files;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Instances;
using Ecl.TestAddition;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// 阶段 2.0 前置契约：实例文件分块读取与目录列举、隔离临时工作区、经由 Broker 的 Document Service、
/// 只读账户外观能力，以及这些契约在隔离宿主进程 IPC 链路上的端到端贯通。
/// </summary>
public sealed class Phase2PrerequisiteContractsTests
{
    private static readonly AdditionCapabilityDeclaration[] AllDeclarations =
    [
        new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceFilesList, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.TempWorkspaceRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.TempWorkspaceWrite, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.DocumentEdit, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.AccountAppearanceRead, "1.0.0", Required: false),
    ];

    [Fact]
    public void CatalogDefinesPhase2PrerequisiteCapabilitiesWithLeastPrivilegeOperations()
    {
        var stream = AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.InstanceFilesStreamRead);
        Assert.Equal("1.0.0", stream.Version);
        Assert.Equal(AdditionCapabilityOperations.Read, stream.Operations);
        Assert.Equal("instance.files.slice", stream.Endpoint);
        Assert.True(stream.Revocable);
        Assert.False(stream.RequiresTargets);

        var list = AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.InstanceFilesList);
        Assert.Equal(AdditionCapabilityOperations.Read, list.Operations);
        Assert.Equal("instance.files.list", list.Endpoint);

        var workspaceRead = AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.TempWorkspaceRead);
        Assert.Equal(AdditionCapabilityOperations.Read, workspaceRead.Operations);
        Assert.Equal("workspace.files.read", workspaceRead.Endpoint);
        Assert.Contains("workspaces/<addition-id>", workspaceRead.Scope, StringComparison.Ordinal);

        var workspaceWrite = AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.TempWorkspaceWrite);
        Assert.Equal(
            AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create | AdditionCapabilityOperations.Delete,
            workspaceWrite.Operations);
        Assert.Equal("workspace.files.write", workspaceWrite.Endpoint);

        var documents = AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.DocumentEdit);
        Assert.Equal(AdditionCapabilityOperations.Write | AdditionCapabilityOperations.Create, documents.Operations);
        Assert.Equal("documents.session", documents.Endpoint);
        Assert.Equal(0, (int)(documents.Operations & AdditionCapabilityOperations.Read));

        var appearance = AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.AccountAppearanceRead);
        Assert.Equal(AdditionCapabilityOperations.Read, appearance.Operations);
        Assert.Equal("account.appearance.read", appearance.Endpoint);

        foreach (var declaration in AllDeclarations)
        {
            Assert.True(AdditionCapabilityCatalog.ResolveDeclaration(declaration).IsSuccess, declaration.Id);
        }

        // 不把这些新增能力与目标白名单混用：它们不接受额外静态 targets，实例/工作区/文档目标必须在每次调用时校验。
        var withTargets = new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.TempWorkspaceRead, "1.0.0", Required: false)
        {
            Targets = ["https://example.com"],
        };
        Assert.Equal("additions.capability_target_unexpected", AdditionCapabilityCatalog.ResolveDeclaration(withTargets).Error?.Code);
    }

    [Fact]
    public async Task HostManagedInstanceGatewayReadsSlicesAndListsDirectoriesWithinInstanceBoundary()
    {
        using var environment = new TestEnvironment();
        await using var provider = environment.CreateServices();
        var instances = provider.GetRequiredService<IInstanceService>();
        var created = await instances.CreateAsync("Slice", "1.21.1");
        Assert.True(created.IsSuccess, created.Error?.ToString());
        var instance = created.Value!;
        var gameDirectory = environment.Paths.GetInstanceGameDirectory(instance.Id);
        Directory.CreateDirectory(Path.Combine(gameDirectory, "world", "region"));
        var payload = Enumerable.Range(0, 600).Select(index => (byte)(index % 251)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(gameDirectory, "world", "region", "r.0.0.mca"), payload);
        await File.WriteAllBytesAsync(Path.Combine(gameDirectory, "world", "level.dat"), new byte[32]);

        var gateway = new HostManagedInstanceGateway(
            instances,
            provider.GetRequiredService<InstanceFileAccessService>(),
            provider.GetRequiredService<IInstanceTransactionService>());

        var slice = await gateway.ReadFileRangeAsync(instance.Id, "world/region/r.0.0.mca", 100, 128);
        Assert.True(slice.IsSuccess, slice.Error?.ToString());
        Assert.Equal(600, slice.Value!.TotalBytes);
        Assert.Equal(100, slice.Value.Offset);
        Assert.Equal(payload.Skip(100).Take(128).ToArray(), slice.Value.Content);
        Assert.True(slice.Value.ModifiedAtUtc > new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var tail = await gateway.ReadFileRangeAsync(instance.Id, "world/region/r.0.0.mca", 590, 256);
        Assert.True(tail.IsSuccess, tail.Error?.ToString());
        Assert.Equal(10, tail.Value!.Content.Length);

        var atEnd = await gateway.ReadFileRangeAsync(instance.Id, "world/region/r.0.0.mca", 600, 16);
        Assert.True(atEnd.IsSuccess, atEnd.Error?.ToString());
        Assert.Empty(atEnd.Value!.Content);

        Assert.Equal(
            "additions.instance_stream_invalid",
            (await gateway.ReadFileRangeAsync(instance.Id, "world/region/r.0.0.mca", 601, 16)).Error?.Code);
        Assert.Equal(
            "additions.instance_stream_invalid",
            (await gateway.ReadFileRangeAsync(instance.Id, "world/region/r.0.0.mca", 0, 0)).Error?.Code);
        Assert.Equal(
            "additions.instance_stream_invalid",
            (await gateway.ReadFileRangeAsync(instance.Id, "world/region/r.0.0.mca", 0, AdditionResourceBroker.MaxInstanceStreamChunkBytes + 1)).Error?.Code);
        Assert.Equal(
            "additions.instance_path_invalid",
            (await gateway.ReadFileRangeAsync(instance.Id, "../outside.txt", 0, 16)).Error?.Code);
        Assert.Equal("files.not_found", (await gateway.ReadFileRangeAsync(instance.Id, "world/missing.dat", 0, 16)).Error?.Code);

        var listed = await gateway.ListDirectoryAsync(instance.Id, "world", 0);
        Assert.True(listed.IsSuccess, listed.Error?.ToString());
        Assert.False(listed.Value!.Truncated);
        Assert.Equal(2, listed.Value.Entries.Count);
        Assert.Equal("region", listed.Value.Entries[0].Name);
        Assert.True(listed.Value.Entries[0].IsDirectory);
        Assert.Null(listed.Value.Entries[0].Size);
        Assert.Equal("inode/directory", listed.Value.Entries[0].TypeId);
        Assert.Equal("world/region", listed.Value.Entries[0].RelativePath.Replace('\\', '/'));
        Assert.Equal("level.dat", listed.Value.Entries[1].Name);
        Assert.Equal(32, listed.Value.Entries[1].Size);
        Assert.Equal("world/level.dat", listed.Value.Entries[1].RelativePath.Replace('\\', '/'));

        var bounded = await gateway.ListDirectoryAsync(instance.Id, "world", 1);
        Assert.True(bounded.IsSuccess, bounded.Error?.ToString());
        Assert.True(bounded.Value!.Truncated);
        Assert.Single(bounded.Value.Entries);

        var root = await gateway.ListDirectoryAsync(instance.Id, string.Empty, 0);
        Assert.True(root.IsSuccess, root.Error?.ToString());
        Assert.Contains(root.Value!.Entries, item => item.Name == "world" && item.IsDirectory);

        Assert.Equal("additions.instance_path_invalid", (await gateway.ListDirectoryAsync(instance.Id, "../", 0)).Error?.Code);
        Assert.Equal("files.not_found", (await gateway.ListDirectoryAsync(instance.Id, "world/missing", 0)).Error?.Code);
    }

    [Fact]
    public async Task BrokerEnforcesInstanceStreamAndDirectoryListingCapabilities()
    {
        using var fixture = new ContractFixture();
        var installed = await fixture.InstallAndGrantAsync(AllDeclarations);
        var instances = new FakeSliceInstanceGateway();
        instances.Files["inst-a|data/file.bin"] = Encoding.UTF8.GetBytes("0123456789abcdef");
        var broker = new AdditionResourceBroker(
            fixture.StateStore,
            fixture.Manager,
            fixture.AdditionsRoot,
            new AdditionRuntimeGateways(Instances: instances));

        var slice = await broker.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "data/file.bin", 4, 6);
        Assert.True(slice.Success, slice.ErrorMessage);
        Assert.Equal("456789", Encoding.UTF8.GetString(slice.Content!));
        Assert.Equal(16, slice.TotalBytes);
        Assert.Equal(4, slice.Offset);
        Assert.True(slice.HasMore);

        var tail = await broker.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "data/file.bin", 10, 100);
        Assert.True(tail.Success);
        Assert.Equal("abcdef", Encoding.UTF8.GetString(tail.Content!));
        Assert.False(tail.HasMore);

        Assert.Equal(
            "additions.instance_stream_invalid",
            (await broker.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "data/file.bin", 0, AdditionResourceBroker.MaxInstanceStreamChunkBytes + 1)).ErrorCode);
        Assert.Equal(
            "additions.instance_stream_invalid",
            (await broker.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "data/file.bin", -1, 8)).ErrorCode);
        Assert.Equal(
            "additions.instance_path_invalid",
            (await broker.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "../escape.bin", 0, 8)).ErrorCode);

        var listed = await broker.ListInstanceDirectoryAsync(installed.Id, "inst-a", "data", 10);
        Assert.True(listed.Success, listed.ErrorMessage);
        var entry = Assert.Single(listed.Entries);
        Assert.Equal("file.bin", entry.Name);
        Assert.Equal(16, entry.Size);

        var noGateway = new AdditionResourceBroker(fixture.StateStore, fixture.Manager, fixture.AdditionsRoot);
        Assert.Equal(
            "additions.gateway_unavailable",
            (await noGateway.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "data/file.bin", 0, 8)).ErrorCode);
        Assert.Equal(
            "additions.gateway_unavailable",
            (await noGateway.ListInstanceDirectoryAsync(installed.Id, "inst-a", "data", 10)).ErrorCode);

        // 撤销分块读取能力后仅分块调用被拒绝；目录列举在独立能力下仍可用。
        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.InstanceFilesStreamRead).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ReadInstanceFileSliceAsync(installed.Id, "inst-a", "data/file.bin", 0, 8)).ErrorCode);
        Assert.True((await broker.ListInstanceDirectoryAsync(installed.Id, "inst-a", "data", 10)).Success);

        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.InstanceFilesList).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ListInstanceDirectoryAsync(installed.Id, "inst-a", "data", 10)).ErrorCode);
    }

    [Fact]
    public async Task BrokerProvidesIsolatedTempWorkspaceWithQuotasAndRevocation()
    {
        using var fixture = new ContractFixture();
        var installed = await fixture.InstallAndGrantAsync(AllDeclarations);
        var broker = new AdditionResourceBroker(fixture.StateStore, fixture.Manager, fixture.AdditionsRoot);

        var empty = await broker.ListTempWorkspaceDirectoryAsync(installed.Id, string.Empty, 0);
        Assert.True(empty.Success, empty.ErrorMessage);
        Assert.Empty(empty.Entries);

        var written = await broker.WriteTempWorkspaceFileAsync(installed.Id, "notes/a.txt", Encoding.UTF8.GetBytes("hello"));
        Assert.True(written.Success, written.ErrorMessage);
        var read = await broker.ReadTempWorkspaceFileAsync(installed.Id, "notes/a.txt", 0, 0);
        Assert.True(read.Success, read.ErrorMessage);
        Assert.Equal("hello", Encoding.UTF8.GetString(read.Content!));
        Assert.Equal(5, read.TotalBytes);
        Assert.False(read.HasMore);

        var appended = await broker.WriteTempWorkspaceFileAsync(installed.Id, "notes/a.txt", Encoding.UTF8.GetBytes(" world"), append: true);
        Assert.True(appended.Success, appended.ErrorMessage);
        var slice = await broker.ReadTempWorkspaceFileAsync(installed.Id, "notes/a.txt", 6, 5);
        Assert.True(slice.Success, slice.ErrorMessage);
        Assert.Equal("world", Encoding.UTF8.GetString(slice.Content!));
        Assert.False(slice.HasMore);
        Assert.Equal(11, slice.TotalBytes);

        var listing = await broker.ListTempWorkspaceDirectoryAsync(installed.Id, "notes", 10);
        Assert.True(listing.Success, listing.ErrorMessage);
        var file = Assert.Single(listing.Entries);
        Assert.Equal("a.txt", file.Name);
        Assert.Equal("notes/a.txt", file.RelativePath);
        Assert.Equal(11, file.Size);

        var rootListing = await broker.ListTempWorkspaceDirectoryAsync(installed.Id, string.Empty, 10);
        Assert.True(rootListing.Success, rootListing.ErrorMessage);
        Assert.Contains(rootListing.Entries, item => item.IsDirectory && item.Name == "notes");

        // 路径边界与参数校验
        Assert.Equal(
            "additions.workspace_path_invalid",
            (await broker.ReadTempWorkspaceFileAsync(installed.Id, "../data/ecl.contract/secret.txt", 0, 0)).ErrorCode);
        Assert.Equal(
            "additions.workspace_path_invalid",
            (await broker.WriteTempWorkspaceFileAsync(installed.Id, "../escape.txt", [1])).ErrorCode);
        Assert.Equal(
            "additions.workspace_path_invalid",
            (await broker.WriteTempWorkspaceFileAsync(installed.Id, "/absolute.txt", [1])).ErrorCode);
        Assert.Equal(
            "additions.workspace_not_found",
            (await broker.ReadTempWorkspaceFileAsync(installed.Id, "missing.txt", 0, 0)).ErrorCode);
        Assert.Equal(
            "additions.workspace_slice_invalid",
            (await broker.ReadTempWorkspaceFileAsync(installed.Id, "notes/a.txt", 99, 1)).ErrorCode);
        Assert.Equal(
            "additions.workspace_content_too_large",
            (await broker.WriteTempWorkspaceFileAsync(installed.Id, "too-big.bin", new byte[AdditionResourceBroker.MaxReadBytes + 1])).ErrorCode);

        // 隔离：其他扩展的临时工作区与扩展数据目录不可经由本扩展的相对路径访问。
        Directory.CreateDirectory(Path.Combine(fixture.AdditionsRoot, "workspaces", "ecl.other"));
        await File.WriteAllTextAsync(Path.Combine(fixture.AdditionsRoot, "workspaces", "ecl.other", "secret.txt"), "other");
        Assert.Equal(
            "additions.workspace_path_invalid",
            (await broker.ReadTempWorkspaceFileAsync(installed.Id, "../ecl.other/secret.txt", 0, 0)).ErrorCode);

        var deleted = await broker.DeleteTempWorkspaceFileAsync(installed.Id, "notes/a.txt");
        Assert.True(deleted.Success, deleted.ErrorMessage);
        Assert.False(Directory.Exists(Path.Combine(fixture.AdditionsRoot, "workspaces", installed.Id.Value, "notes")));
        Assert.Equal(
            "additions.workspace_not_found",
            (await broker.DeleteTempWorkspaceFileAsync(installed.Id, "notes/a.txt")).ErrorCode);

        // 单文件上限：16 MiB 可通过追加达到，超过即拒绝。
        var chunk = new byte[AdditionResourceBroker.MaxReadBytes];
        Array.Fill(chunk, (byte)7);
        for (var index = 0; index < AdditionResourceBroker.MaxWorkspaceFileBytes / AdditionResourceBroker.MaxReadBytes; index++)
        {
            var append = await broker.WriteTempWorkspaceFileAsync(
                installed.Id,
                "big.bin",
                chunk,
                append: index > 0);
            Assert.True(append.Success, $"append {index}: {append.ErrorMessage}");
        }

        Assert.Equal(
            "additions.workspace_file_too_large",
            (await broker.WriteTempWorkspaceFileAsync(installed.Id, "big.bin", [1], append: true)).ErrorCode);

        // 撤销写能力后写入/删除被拒绝但读取仍可用；撤销读能力后读取与列举被拒绝。
        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.TempWorkspaceWrite).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.WriteTempWorkspaceFileAsync(installed.Id, "blocked.txt", [1])).ErrorCode);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.DeleteTempWorkspaceFileAsync(installed.Id, "big.bin")).ErrorCode);
        Assert.True((await broker.ReadTempWorkspaceFileAsync(installed.Id, "big.bin", 0, 16)).Success);

        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.TempWorkspaceRead).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ReadTempWorkspaceFileAsync(installed.Id, "big.bin", 0, 16)).ErrorCode);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ListTempWorkspaceDirectoryAsync(installed.Id, string.Empty, 10)).ErrorCode);
    }

    [Fact]
    public async Task BrokerExposesDocumentServiceOnlyForOwnScopesWithRevisionsConflictsAndRecovery()
    {
        using var fixture = new ContractFixture();
        var installed = await fixture.InstallAndGrantAsync(AllDeclarations);
        var documents = new AdditionDocumentService(fixture.Paths);
        var broker = new AdditionResourceBroker(
            fixture.StateStore,
            fixture.Manager,
            fixture.AdditionsRoot,
            new AdditionRuntimeGateways(Documents: documents));

        Assert.True((await broker.WriteSelfDataAsync(installed.Id, "config.json", Encoding.UTF8.GetBytes("alpha"))).Success);
        Assert.True((await broker.WriteTempWorkspaceFileAsync(installed.Id, "docs/readme.md", Encoding.UTF8.GetBytes("ws"))).Success);

        var opened = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("open", Scope: "self-data", RelativePath: "config.json"),
            null);
        Assert.True(opened.Success, opened.ErrorMessage);
        var session = Deserialize<AdditionDocumentSession>(opened.PayloadJson);
        Assert.Equal("config.json", session.DisplayName);
        Assert.Equal(0, session.Revision);
        Assert.False(session.IsDirty);
        Assert.Equal("addition:ecl.contract", session.Owner);
        Assert.Equal("self-data", session.Scope);

        var read = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("read", SessionId: session.SessionId),
            null);
        Assert.True(read.Success, read.ErrorMessage);
        Assert.Equal(0, Deserialize<AdditionDocumentSession>(read.PayloadJson).Revision);

        var content = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("content", SessionId: session.SessionId, Offset: 0, Length: 16),
            null);
        Assert.True(content.Success, content.ErrorMessage);
        Assert.Equal("alpha", Encoding.UTF8.GetString(content.Content!));
        using (var meta = JsonDocument.Parse(content.PayloadJson!))
        {
            Assert.Equal(0, meta.RootElement.GetProperty("revision").GetInt32());
            Assert.Equal(5, meta.RootElement.GetProperty("totalBytes").GetInt64());
            Assert.False(meta.RootElement.GetProperty("hasMore").GetBoolean());
            Assert.False(meta.RootElement.GetProperty("isDirty").GetBoolean());
        }

        var updated = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("update", SessionId: session.SessionId),
            Encoding.UTF8.GetBytes("beta!"));
        Assert.True(updated.Success, updated.ErrorMessage);
        var dirty = Deserialize<AdditionDocumentSession>(updated.PayloadJson);
        Assert.Equal(1, dirty.Revision);
        Assert.True(dirty.IsDirty);
        Assert.True(dirty.HasRecovery);

        var saved = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("save", SessionId: session.SessionId, ExpectedRevision: 1),
            null);
        Assert.True(saved.Success, saved.ErrorMessage);
        Assert.Equal(2, Deserialize<AdditionDocumentSession>(saved.PayloadJson).Revision);
        Assert.Equal("beta!", await File.ReadAllTextAsync(Path.Combine(fixture.AdditionsRoot, "data", installed.Id.Value, "config.json")));

        // 外部修改磁盘文档后保存必须被磁盘冲突拒绝，不覆盖外部内容。
        await File.WriteAllTextAsync(Path.Combine(fixture.AdditionsRoot, "data", installed.Id.Value, "config.json"), "external");
        Assert.True((await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("update", SessionId: session.SessionId),
            Encoding.UTF8.GetBytes("local"))).Success);
        var conflict = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("save", SessionId: session.SessionId, ExpectedRevision: 3),
            null);
        Assert.Equal("documents.disk_conflict", conflict.ErrorCode);
        Assert.Equal("external", await File.ReadAllTextAsync(Path.Combine(fixture.AdditionsRoot, "data", installed.Id.Value, "config.json")));

        var reverted = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("revert", SessionId: session.SessionId),
            null);
        Assert.True(reverted.Success, reverted.ErrorMessage);
        Assert.False(Deserialize<AdditionDocumentSession>(reverted.PayloadJson).IsDirty);

        // 有未保存修改时普通关闭被拒绝；明确丢弃后草稿可列出并恢复。
        Assert.True((await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("update", SessionId: session.SessionId),
            Encoding.UTF8.GetBytes("draft"))).Success);
        Assert.Equal(
            "documents.unsaved",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("close", SessionId: session.SessionId, DiscardChanges: false),
                null)).ErrorCode);
        var closed = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("close", SessionId: session.SessionId, DiscardChanges: true),
            null);
        Assert.True(closed.Success, closed.ErrorMessage);

        var listed = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("list-recoverable"),
            null);
        Assert.True(listed.Success, listed.ErrorMessage);
        Assert.Contains(session.SessionId, listed.PayloadJson, StringComparison.Ordinal);

        var recovered = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("recover", SessionId: session.SessionId),
            null);
        Assert.True(recovered.Success, recovered.ErrorMessage);
        var recoveredSession = Deserialize<AdditionDocumentSession>(recovered.PayloadJson);
        Assert.True(recoveredSession.IsDirty);
        Assert.Equal("self-data", recoveredSession.Scope);

        // 工作区作用域的文档会话同样可用，并与实例作用域完全隔离。
        var wsOpen = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("open", Scope: "workspace", RelativePath: "docs/readme.md"),
            null);
        Assert.True(wsOpen.Success, wsOpen.ErrorMessage);
        var wsSession = Deserialize<AdditionDocumentSession>(wsOpen.PayloadJson);
        Assert.Equal("workspace", wsSession.Scope);
        var wsContent = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("content", SessionId: wsSession.SessionId, Offset: 0, Length: 16),
            null);
        Assert.True(wsContent.Success, wsContent.ErrorMessage);
        Assert.Equal("ws", Encoding.UTF8.GetString(wsContent.Content!));

        // 其他归属的会话不能被当前扩展读取或操作。
        var foreignPath = Path.Combine(fixture.AdditionsRoot, "data", installed.Id.Value, "foreign.json");
        await File.WriteAllTextAsync(foreignPath, "{}");
        var foreign = await documents.OpenAsync(foreignPath, "addition:ecl.other", "self-data");
        Assert.True(foreign.IsSuccess, foreign.Error?.ToString());
        var denied = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("read", SessionId: foreign.Value!.SessionId),
            null);
        Assert.Equal("documents.session_denied", denied.ErrorCode);
        var foreignList = await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("list-recoverable"),
            null);
        Assert.DoesNotContain("foreign.json", foreignList.PayloadJson ?? string.Empty, StringComparison.Ordinal);

        // 参数与作用域边界。
        Assert.Equal(
            "documents.scope_invalid",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("open", Scope: "instance", RelativePath: "config.json"),
                null)).ErrorCode);
        Assert.Equal(
            "documents.path_invalid",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("open", Scope: "self-data", RelativePath: "../workspace/x.txt"),
                null)).ErrorCode);
        Assert.Equal(
            "documents.path_invalid",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("open", Scope: "self-data", RelativePath: "C:/Windows/win.ini"),
                null)).ErrorCode);
        Assert.Equal(
            "documents.not_found",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("open", Scope: "self-data", RelativePath: "missing.json"),
                null)).ErrorCode);
        Assert.Equal(
            "documents.slice_invalid",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("content", SessionId: wsSession.SessionId, Offset: 0, Length: 0),
                null)).ErrorCode);
        Assert.Equal(
            "documents.action_invalid",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("delete-everything"),
                null)).ErrorCode);

        var tooLargePath = Path.Combine(fixture.AdditionsRoot, "data", installed.Id.Value, "big.txt");
        await File.WriteAllBytesAsync(tooLargePath, new byte[AdditionResourceBroker.MaxExposedDocumentBytes + 1]);
        Assert.Equal(
            "documents.too_large",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("open", Scope: "self-data", RelativePath: "big.txt"),
                null)).ErrorCode);
        Assert.Equal(
            "documents.too_large",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("update", SessionId: wsSession.SessionId),
                new byte[AdditionResourceBroker.MaxExposedDocumentBytes + 1])).ErrorCode);

        // 能力分层：内容读取仍需对应作用域读能力；撤销文档编辑能力后所有会话操作被拒绝。
        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.TempWorkspaceRead).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("content", SessionId: wsSession.SessionId, Offset: 0, Length: 16),
                null)).ErrorCode);
        fixture.RegrantAll();
        Assert.True((await broker.ExecuteDocumentOperationAsync(
            installed.Id,
            new AdditionDocumentArgument("content", SessionId: wsSession.SessionId, Offset: 0, Length: 16),
            null)).Success);
        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.DocumentEdit).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("content", SessionId: wsSession.SessionId, Offset: 0, Length: 16),
                null)).ErrorCode);

        var noGatewayBroker = new AdditionResourceBroker(fixture.StateStore, fixture.Manager, fixture.AdditionsRoot);
        fixture.RegrantAll();
        Assert.Equal(
            "additions.gateway_unavailable",
            (await noGatewayBroker.ExecuteDocumentOperationAsync(
                installed.Id,
                new AdditionDocumentArgument("open", Scope: "self-data", RelativePath: "config.json"),
                null)).ErrorCode);
    }

    [Fact]
    public async Task AppearanceGatewayReturnsOnlySanitizedAppearanceAndBrokerEnforcesCapability()
    {
        var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3 };
        var account = new Account
        {
            Id = "acc-1",
            Type = AccountType.ThirdParty,
            Name = "Player",
            Uuid = "00000000000000000000000000000001",
            AccessToken = "secret-access-token",
            RefreshToken = "secret-refresh-token",
            ClientToken = "secret-client-token",
        };
        var gateway = new HostManagedAppearanceGateway(
            new StubAccountService(account),
            new StubAppearanceService(_ => AccountAppearance.Available(AccountAppearanceSource.ThirdParty, png, AccountSkinModel.Slim)));

        var result = await gateway.ReadAsync(AdditionId.Parse("ecl.appearance-enhance"), null);
        Assert.True(result.IsSuccess, result.Error?.ToString());
        var payload = result.Value!;
        Assert.Contains("\"state\":\"available\"", payload, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"third-party\"", payload, StringComparison.Ordinal);
        Assert.Contains("\"accountType\":\"third-party\"", payload, StringComparison.Ordinal);
        Assert.Contains("\"model\":\"slim\"", payload, StringComparison.Ordinal);
        Assert.Contains($"\"skinPngBase64\":\"{Convert.ToBase64String(png)}\"", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-access-token", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-refresh-token", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-client-token", payload, StringComparison.Ordinal);

        var explicitAccount = await gateway.ReadAsync(AdditionId.Parse("ecl.appearance-enhance"), "acc-1");
        Assert.True(explicitAccount.IsSuccess, explicitAccount.Error?.ToString());
        Assert.Equal(
            "appearance.account_missing",
            (await gateway.ReadAsync(AdditionId.Parse("ecl.appearance-enhance"), "missing")).Error?.Code);

        var offlineAccount = new Account { Id = "acc-offline", Type = AccountType.Offline, Name = "Offline", Uuid = "00000000000000000000000000000002" };
        var offline = await new HostManagedAppearanceGateway(
            new StubAccountService(offlineAccount),
            new StubAppearanceService(item => AccountAppearance.Unavailable(AccountAppearanceSource.Offline, "appearance.offline")))
            .ReadAsync(AdditionId.Parse("ecl.appearance-enhance"), null);
        Assert.True(offline.IsSuccess, offline.Error?.ToString());
        Assert.Contains("\"state\":\"unavailable\"", offline.Value, StringComparison.Ordinal);
        Assert.Contains("appearance.offline", offline.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("skinPngBase64", offline.Value, StringComparison.Ordinal);

        var tooLarge = await new HostManagedAppearanceGateway(
            new StubAccountService(account),
            new StubAppearanceService(_ => AccountAppearance.Available(
                AccountAppearanceSource.ThirdParty,
                new byte[HostManagedAppearanceGateway.MaxSkinBytes + 1],
                AccountSkinModel.Classic)))
            .ReadAsync(AdditionId.Parse("ecl.appearance-enhance"), null);
        Assert.Equal("appearance.skin_too_large", tooLarge.Error?.Code);

        using var fixture = new ContractFixture();
        var installed = await fixture.InstallAndGrantAsync(AllDeclarations);
        var broker = new AdditionResourceBroker(
            fixture.StateStore,
            fixture.Manager,
            fixture.AdditionsRoot,
            new AdditionRuntimeGateways(Appearance: gateway));
        var throughBroker = await broker.ReadAccountAppearanceAsync(installed.Id, null);
        Assert.True(throughBroker.Success, throughBroker.ErrorMessage);
        Assert.Contains("\"model\":\"slim\"", throughBroker.PayloadJson, StringComparison.Ordinal);

        Assert.Equal(
            "additions.appearance_argument_invalid",
            (await broker.ReadAccountAppearanceAsync(installed.Id, new string('a', 129))).ErrorCode);
        Assert.Equal(
            "additions.appearance_argument_invalid",
            (await broker.ReadAccountAppearanceAsync(installed.Id, "bad\0id")).ErrorCode);

        var noGateway = new AdditionResourceBroker(fixture.StateStore, fixture.Manager, fixture.AdditionsRoot);
        Assert.Equal(
            "additions.gateway_unavailable",
            (await noGateway.ReadAccountAppearanceAsync(installed.Id, null)).ErrorCode);

        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.AccountAppearanceRead).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await broker.ReadAccountAppearanceAsync(installed.Id, null)).ErrorCode);
    }

    [Fact]
    public async Task RuntimeBridgesPhase2HostApisOverIpc()
    {
        using var fixture = new ModuleAdditionFixture();
        var paths = new AppPaths(Path.Combine(fixture.Root, "appdata"));
        paths.EnsureCreated();
        var documents = new AdditionDocumentService(paths);
        var workspaceDoc = Path.Combine(fixture.AdditionsRoot, "workspaces", "ecl.phase2", "doc.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(workspaceDoc)!);
        await File.WriteAllTextAsync(workspaceDoc, "ipc");

        var instances = new FakeSliceInstanceGateway();
        instances.Files["inst-a|data.bin"] = Encoding.UTF8.GetBytes("0123456789");
        var appearance = new HostManagedAppearanceGateway(
            new StubAccountService(new Account
            {
                Id = "acc-1",
                Type = AccountType.Microsoft,
                Name = "Player",
                Uuid = "00000000000000000000000000000001",
                AccessToken = "secret-access-token",
            }),
            new StubAppearanceService(_ => AccountAppearance.Available(
                AccountAppearanceSource.Microsoft,
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 },
                AccountSkinModel.Classic)));

        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.phase2",
            "1.0.0",
            typeof(TestAdditionModule).Assembly.Location,
            AllDeclarations,
            new AdditionRuntimeGateways(Instances: instances, Documents: documents, Appearance: appearance));
        await using var _ = runtime;
        var id = record.Id;

        var slice = await runtime.ExecuteAsync(id, "slice", "inst-a|data.bin|2|4");
        Assert.True(slice.IsSuccess, slice.Error?.ToString());
        Assert.Equal("10|True|2345", slice.Value);

        var listing = await runtime.ExecuteAsync(id, "list-instance", "inst-a|");
        Assert.True(listing.IsSuccess, listing.Error?.ToString());
        Assert.Contains("data.bin", listing.Value, StringComparison.Ordinal);

        var wsWrite = await runtime.ExecuteAsync(id, "workspace-write", "nested/a.txt|hello");
        Assert.True(wsWrite.IsSuccess, wsWrite.Error?.ToString());
        var wsAppend = await runtime.ExecuteAsync(id, "workspace-append", "nested/a.txt| world");
        Assert.True(wsAppend.IsSuccess, wsAppend.Error?.ToString());
        var wsRead = await runtime.ExecuteAsync(id, "workspace-read", "nested/a.txt");
        Assert.True(wsRead.IsSuccess, wsRead.Error?.ToString());
        Assert.Equal("11|False|hello world", wsRead.Value);
        var wsList = await runtime.ExecuteAsync(id, "workspace-list", "nested");
        Assert.True(wsList.IsSuccess, wsList.Error?.ToString());
        Assert.Contains("nested/a.txt", wsList.Value, StringComparison.Ordinal);
        var wsDelete = await runtime.ExecuteAsync(id, "workspace-delete", "nested/a.txt");
        Assert.True(wsDelete.IsSuccess, wsDelete.Error?.ToString());
        Assert.Equal(
            "additions.workspace_not_found",
            (await runtime.ExecuteAsync(id, "workspace-read", "nested/a.txt")).Error?.Code);

        var opened = await runtime.ExecuteAsync(id, "doc-open", "workspace|doc.txt");
        Assert.True(opened.IsSuccess, opened.Error?.ToString());
        var session = Deserialize<AdditionDocumentSession>(opened.Value);
        var docContent = await runtime.ExecuteAsync(id, "doc-content", $"{session.SessionId}|0|16");
        Assert.True(docContent.IsSuccess, docContent.Error?.ToString());
        Assert.EndsWith("|ipc", docContent.Value, StringComparison.Ordinal);
        var updated = await runtime.ExecuteAsync(id, "doc-update", $"{session.SessionId}|ipc2");
        Assert.True(updated.IsSuccess, updated.Error?.ToString());
        var saved = await runtime.ExecuteAsync(id, "doc-save", $"{session.SessionId}|1");
        Assert.True(saved.IsSuccess, saved.Error?.ToString());
        Assert.Equal(2, Deserialize<AdditionDocumentSession>(saved.Value).Revision);
        Assert.Equal("ipc2", await File.ReadAllTextAsync(workspaceDoc));
        var closed = await runtime.ExecuteAsync(id, "doc-close", session.SessionId);
        Assert.True(closed.IsSuccess, closed.Error?.ToString());
        var recoverList = await runtime.ExecuteAsync(id, "doc-recover-list");
        Assert.True(recoverList.IsSuccess, recoverList.Error?.ToString());
        Assert.DoesNotContain(session.SessionId, recoverList.Value ?? string.Empty, StringComparison.Ordinal);

        var appearanceResult = await runtime.ExecuteAsync(id, "appearance", "");
        Assert.True(appearanceResult.IsSuccess, appearanceResult.Error?.ToString());
        Assert.Contains("\"model\":\"classic\"", appearanceResult.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-access-token", appearanceResult.Value, StringComparison.Ordinal);

        // 撤销能力后后续 IPC 调用立即被拒绝。
        Assert.True(fixture.Manager.RevokeCapability(record, AdditionCapabilityCatalog.InstanceFilesStreamRead).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            (await runtime.ExecuteAsync(id, "slice", "inst-a|data.bin|0|4")).Error?.Code);
    }

    private static T Deserialize<T>(string? json)
        where T : class
    {
        Assert.False(string.IsNullOrWhiteSpace(json));
        return JsonSerializer.Deserialize<T>(json!, AdditionRuntimeProtocol.JsonOptions)
               ?? throw new InvalidOperationException("测试响应 JSON 为空。");
    }

    private sealed class ContractFixture : IDisposable
    {
        public ContractFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "ecl-phase2-contract-tests", Guid.NewGuid().ToString("N"));
            PackageDirectory = Path.Combine(Root, "packages");
            AdditionsRoot = Path.Combine(Root, "additions");
            Paths = new AppPaths(Path.Combine(Root, "appdata"));
            Paths.EnsureCreated();
            Directory.CreateDirectory(PackageDirectory);
            StateStore = new AdditionStateStore(Path.Combine(AdditionsRoot, "installed.json"));
            Manager = new AdditionCapabilityManager(new AdditionGrantStore(Path.Combine(AdditionsRoot, "grants.json")));
            Installer = new AdditionInstaller(new LocalAdditionPackageProvider(PackageDirectory), StateStore, AdditionsRoot);
        }

        public string Root { get; }

        public string PackageDirectory { get; }

        public string AdditionsRoot { get; }

        public AppPaths Paths { get; }

        public AdditionStateStore StateStore { get; }

        public AdditionCapabilityManager Manager { get; }

        public AdditionInstaller Installer { get; }

        public AdditionsTestData.AdditionPackageResult? Package { get; private set; }

        public async Task<InstalledAddition> InstallAndGrantAsync(IReadOnlyList<AdditionCapabilityDeclaration> capabilities)
        {
            Package = AdditionsTestData.CreatePackage(
                PackageDirectory,
                "ecl.contract",
                "1.0.0",
                capabilities: capabilities);
            var installed = await Installer.InstallAsync(Package.Entry, publisherKeyId: "ecl-additions");
            Assert.True(installed.IsSuccess, installed.Error?.ToString());
            var record = StateStore.Load().Document.Additions.Single();
            AdditionsTestData.GrantAll(Manager, Package.Entry, record, "ecl-additions");
            return record;
        }

        public void RegrantAll()
        {
            Assert.NotNull(Package);
            var record = StateStore.Load().Document.Additions.Single();
            AdditionsTestData.GrantAll(Manager, Package!.Entry, record, "ecl-additions");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeSliceInstanceGateway : IAdditionInstanceGateway
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdditionInstanceSummary>>.Ok(
            [
                new AdditionInstanceSummary("inst-a", "Instance A", "1.21.1", "fabric", "0.16.0"),
            ]));

        public Task<Result<byte[]>> ReadFileAsync(
            string instanceId,
            string relativePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Files.TryGetValue($"{instanceId}|{relativePath.Replace('\\', '/')}", out var bytes)
                ? Result<byte[]>.Ok(bytes)
                : Result<byte[]>.Fail("files.not_found", "文件不存在。"));

        public Task<Result<AdditionInstanceFileRange>> ReadFileRangeAsync(
            string instanceId,
            string relativePath,
            long offset,
            int length,
            CancellationToken cancellationToken = default)
        {
            if (!Files.TryGetValue($"{instanceId}|{relativePath.Replace('\\', '/')}", out var bytes))
            {
                return Task.FromResult(Result<AdditionInstanceFileRange>.Fail("files.not_found", "文件不存在。"));
            }

            if (offset < 0 || offset > bytes.Length || length < 1)
            {
                return Task.FromResult(Result<AdditionInstanceFileRange>.Fail("additions.instance_stream_invalid", "参数无效。"));
            }

            var take = (int)Math.Min(length, bytes.Length - offset);
            var content = bytes.AsSpan((int)offset, take).ToArray();
            return Task.FromResult(Result<AdditionInstanceFileRange>.Ok(
                new AdditionInstanceFileRange(content, bytes.Length, offset, DateTimeOffset.UtcNow)));
        }

        public Task<Result<AdditionInstanceDirectoryListing>> ListDirectoryAsync(
            string instanceId,
            string relativePath,
            int maxEntries,
            CancellationToken cancellationToken = default)
        {
            var prefix = string.IsNullOrEmpty(relativePath) ? string.Empty : relativePath.TrimEnd('/') + "/";
            var entries = new List<AdditionInstanceDirectoryEntry>();
            var truncated = false;
            foreach (var (key, value) in Files)
            {
                if (!key.StartsWith($"{instanceId}|{prefix}", StringComparison.Ordinal))
                {
                    continue;
                }

                var rest = key[(instanceId.Length + 1 + prefix.Length)..];
                if (rest.Length == 0 || rest.Contains('/'))
                {
                    continue;
                }

                if (entries.Count >= Math.Max(1, maxEntries))
                {
                    truncated = true;
                    break;
                }

                entries.Add(new AdditionInstanceDirectoryEntry(
                    rest,
                    prefix + rest,
                    IsDirectory: false,
                    value.Length,
                    DateTimeOffset.UtcNow,
                    "application/octet-stream",
                    IsLink: false));
            }

            return Task.FromResult(Result<AdditionInstanceDirectoryListing>.Ok(
                new AdditionInstanceDirectoryListing(entries, truncated)));
        }

        public Task<Result> WriteFileAsync(
            string instanceId,
            string relativePath,
            byte[] content,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("additions.instance_read_only", "只读测试网关。"));
    }

    private sealed class StubAppearanceService(Func<Account, AccountAppearance> read) : IAccountAppearanceService
    {
        public Task<AccountAppearance> GetCurrentAsync(Account account, CancellationToken cancellationToken = default) =>
            Task.FromResult(read(account));
    }

    private sealed class StubAccountService(Account? account) : IAccountService
    {
        public Task<IReadOnlyList<Account>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Account>>(account is null ? [] : [account]);

        public Task<Account?> GetDefaultAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(account);

        public Task<Account?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(account is not null && account.Id == accountId ? account : null);

        public Task<Result<Account>> AddOfflineAsync(string name, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> AddAsync(Account item, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> AddMicrosoftAsync(Account item, AccountCredentials credentials, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> AddThirdPartyAsync(Account item, AccountCredentials credentials, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> RemoveAsync(string accountId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> SetDefaultAsync(string accountId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> RefreshAsync(string accountId, MicrosoftAuthenticationOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> EnsureFreshAsync(Account item, MicrosoftAuthenticationOptions options, TimeSpan margin, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> EnsureThirdPartyFreshAsync(Account item, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> SignInThirdPartyAsync(string authServerId, string username, string password, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> ReauthenticateThirdPartyAsync(string accountId, string password, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<AuthlibSession>> PrepareThirdPartyReauthenticationAsync(string accountId, string password, AuthServer targetServer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> ApplyThirdPartyReauthenticationAsync(string accountId, AuthlibSession session, AuthServer targetServer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
