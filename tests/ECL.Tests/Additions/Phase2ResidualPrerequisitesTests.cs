// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Auth;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Minecraft.Engine.Files;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.GitHub;
using Ecl.Minecraft.Instances;
using Ecl.TestAddition;
using Ecl.VanillaToolkit;
using Ecl.World.Nbt;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// 阶段 2.0 残余前置与阶段 1 未完项的自动化验收：
/// 文件导入、ZIP 归档读取、大文件实例事务提交、跨 Addition Event Bus IPC、Shared/Service 运行时、
/// 凭据能力白名单、强化 Windows Job Object 沙箱、NBT Region 级浏览、Vanilla Toolkit 离线工具与 GitHub 短引用。
/// </summary>
public sealed class Phase2ResidualPrerequisitesTests
{
    private static readonly AdditionCapabilityDeclaration[] ExtendedDeclarations =
    [
        new(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.TempWorkspaceRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.TempWorkspaceWrite, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.InstanceTransactionWrite, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.FileImport, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.ArchiveRead, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.EventsPublish, "1.0.0", Required: false),
        new(AdditionCapabilityCatalog.EventsSubscribe, "1.0.0", Required: false)
        {
            Targets = ["ecl.workspace", "addition.ecl.phase2-ext"],
        },
    ];

    [Fact]
    public async Task RuntimeBridgesFileImportArchiveTransactionCommitAndEventBusOverIpc()
    {
        using var environment = new TestEnvironment();
        await using var provider = environment.CreateServices();
        var instances = provider.GetRequiredService<IInstanceService>();
        var created = await instances.CreateAsync("CommitTarget", "1.21.1");
        Assert.True(created.IsSuccess, created.Error?.ToString());
        var instance = created.Value!;

        using var fixture = new ModuleAdditionFixture();
        var bus = new AdditionEventBus();
        var fileImport = new StubFileImportGateway(
            new AdditionImportedFile(Encoding.UTF8.GetBytes("png-bytes"), "hero.png", "png"));
        var instanceGateway = new HostManagedInstanceGateway(
            instances,
            provider.GetRequiredService<InstanceFileAccessService>(),
            provider.GetRequiredService<IInstanceTransactionService>());
        var archiveGateway = new HostManagedArchiveGateway();

        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.phase2-ext",
            "1.0.0",
            typeof(TestAdditionModule).Assembly.Location,
            ExtendedDeclarations,
            new AdditionRuntimeGateways(
                Instances: instanceGateway,
                FileImport: fileImport,
                Archive: archiveGateway,
                EventBus: bus));
        await using var _ = runtime;
        var id = record.Id;

        // 1. 强化沙箱报告（Windows 下应附加 Job Object 并如实标明非 AppContainer）。
        var sandbox = runtime.GetSandboxReport(id);
        Assert.NotNull(sandbox);
        Assert.False(sandbox!.IsOsAppContainer);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(sandbox.Level is AdditionIsolationLevel.WindowsRestrictedJobObject or AdditionIsolationLevel.WindowsJobObject);
        }

        // 2. 用户文件导入：宿主暂存到 workspace/imports/，只返回相对路径与哈希，无宿主绝对路径。
        var imported = await runtime.ExecuteAsync(id, "file-import", "png");
        Assert.True(imported.IsSuccess, imported.Error?.ToString());
        using (var doc = JsonDocument.Parse(imported.Value!))
        {
            var rel = doc.RootElement.GetProperty("relativePath").GetString();
            Assert.StartsWith("imports/", rel, StringComparison.Ordinal);
            Assert.Equal("hero.png", doc.RootElement.GetProperty("displayName").GetString());
            Assert.DoesNotContain(":\\", imported.Value!, StringComparison.Ordinal);
        }

        // 3. ZIP 归档安全列举与分块读取（含 zip-slip 拒绝）。
        var zipPath = Path.Combine(fixture.AdditionsRoot, "workspaces", id.Value, "pack.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("assets/pack.mcmeta");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("{\"pack\":{\"pack_format\":15}}");
        }

        var listed = await runtime.ExecuteAsync(id, "archive-list", "workspace|pack.zip");
        Assert.True(listed.IsSuccess, listed.Error?.ToString());
        Assert.Contains("assets/pack.mcmeta", listed.Value, StringComparison.Ordinal);

        var entryRead = await runtime.ExecuteAsync(id, "archive-read", "workspace|pack.zip|assets/pack.mcmeta|0|64");
        Assert.True(entryRead.IsSuccess, entryRead.Error?.ToString());
        Assert.Contains("pack_format", entryRead.Value, StringComparison.Ordinal);

        // zip-slip 归档必须被拒绝。
        var badZipPath = Path.Combine(fixture.AdditionsRoot, "workspaces", id.Value, "evil.zip");
        using (var zip = ZipFile.Open(badZipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("../escape.txt");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("nope");
        }

        var evilResult = await runtime.ExecuteAsync(id, "archive-list", "workspace|evil.zip");
        Assert.Equal("archive.unsafe_entry", evilResult.Error?.Code);

        // 4. 大文件实例事务写入（stage → commit → delete），校验来源哈希且走 IInstanceTransactionService。
        var staged1 = await runtime.ExecuteAsync(id, "commit-stage", "staging/region.bin|part1-");
        Assert.True(staged1.IsSuccess, staged1.Error?.ToString());
        var staged2 = await runtime.ExecuteAsync(id, "commit-stage", "staging/region.bin|part2");
        Assert.True(staged2.IsSuccess, staged2.Error?.ToString());
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("part1-part2")));

        var committed = await runtime.ExecuteAsync(
            id,
            "commit-apply",
            $"{instance.Id}|world/custom.bin|staging/region.bin|{expectedHash}");
        Assert.True(committed.IsSuccess, committed.Error?.ToString());
        var writtenFile = Path.Combine(environment.Paths.GetInstanceGameDirectory(instance.Id), "world", "custom.bin");
        Assert.Equal("part1-part2", await File.ReadAllTextAsync(writtenFile));

        var deleted = await runtime.ExecuteAsync(id, "commit-delete", $"{instance.Id}|world/custom.bin");
        Assert.True(deleted.IsSuccess, deleted.Error?.ToString());
        Assert.False(File.Exists(writtenFile));

        // 5. 跨 Addition IPC Event Bus：订阅获准前缀、发布自身命名空间事件、由宿主推送到隔离进程并被接收。
        var sub = await runtime.ExecuteAsync(id, "event-subscribe", "addition.ecl.phase2-ext.ready");
        Assert.True(sub.IsSuccess, sub.Error?.ToString());
        var subId = JsonDocument.Parse(sub.Value!).RootElement.GetProperty("subscriptionId").GetString()!;

        // 禁止发布非自身命名空间事件或订阅未获准前缀。
        Assert.Equal(
            "additions.event_namespace_denied",
            (await runtime.ExecuteAsync(id, "event-publish", "ecl.workspace.spoof|{}")).Error?.Code);
        Assert.Equal(
            "additions.event_subscription_denied",
            (await runtime.ExecuteAsync(id, "event-subscribe", "addition.ecl.other.secret")).Error?.Code);

        var pub = await runtime.ExecuteAsync(id, "event-publish", "addition.ecl.phase2-ext.ready|{\"ok\":true}");
        Assert.True(pub.IsSuccess, pub.Error?.ToString());

        // 等待异步通道经命名管道投递到隔离进程。
        var receivedJson = string.Empty;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            var received = await runtime.ExecuteAsync(id, "event-received");
            Assert.True(received.IsSuccess, received.Error?.ToString());
            receivedJson = received.Value ?? string.Empty;
            if (receivedJson.Contains("addition.ecl.phase2-ext.ready", StringComparison.Ordinal))
            {
                break;
            }

            await Task.Delay(40);
        }

        Assert.Contains("addition.ecl.phase2-ext.ready", receivedJson, StringComparison.Ordinal);
        Assert.True((await runtime.ExecuteAsync(id, "event-unsubscribe", subId)).IsSuccess);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task SharedAndServiceRuntimePoliciesManageProcessReuseAndWorkspaceCounts()
    {
        using var fixture = new ModuleAdditionFixture();
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.shared-rt",
            "1.0.0",
            typeof(TestAdditionModule).Assembly.Location,
            [new(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true)]);
        await using var _ = runtime;
        await runtime.DeactivateAsync(record.Id);

        var sharedReq = new AdditionRuntimeRequirements(
            record.Id,
            ReleaseVersion.Parse("1.0.0"),
            ReleaseVersion.Parse("1.0.0"),
            PreferredMode: AdditionRuntimeMode.Shared,
            RequiresUi: true,
            MaxConcurrentWorkspaces: 2);

        var first = await runtime.ActivateAsync(record.Id, sharedReq);
        Assert.True(first.IsSuccess, first.Error?.ToString());
        Assert.Equal(AdditionRuntimeMode.Shared, first.Value!.Mode);
        Assert.Equal(1, first.Value.ActiveWorkspaces);

        var second = await runtime.ActivateAsync(record.Id, sharedReq);
        Assert.True(second.IsSuccess, second.Error?.ToString());
        Assert.Equal(first.Value.RuntimeId, second.Value!.RuntimeId);
        Assert.Equal(2, second.Value.ActiveWorkspaces);

        // 超出并发工作区上限被显式拒绝。
        var third = await runtime.ActivateAsync(record.Id, sharedReq);
        Assert.Equal("additions.runtime_workspace_limit", third.Error?.Code);

        // 释放 1 个工作区后进程仍存活；全部释放后进程关闭。
        var rem1 = await runtime.ReleaseWorkspaceAsync(record.Id);
        Assert.Equal(1, rem1.Value);
        Assert.True((await runtime.ExecuteAsync(record.Id, "write", "still-alive.txt")).IsSuccess);

        var rem0 = await runtime.ReleaseWorkspaceAsync(record.Id);
        Assert.Equal(0, rem0.Value);
        Assert.Equal("additions.runtime_not_active", (await runtime.ExecuteAsync(record.Id, "write", "gone.txt")).Error?.Code);

        // Service 模式：带 UI 的扩展被拒绝；纯后台服务可正常激活。
        var invalidService = new AdditionRuntimeRequirements(
            record.Id,
            ReleaseVersion.Parse("1.0.0"),
            ReleaseVersion.Parse("1.0.0"),
            PreferredMode: AdditionRuntimeMode.Service,
            RequiresUi: true,
            ProvidesBackgroundService: true);
        Assert.Equal("additions.runtime_service_invalid", (await runtime.ActivateAsync(record.Id, invalidService)).Error?.Code);

        var validService = new AdditionRuntimeRequirements(
            record.Id,
            ReleaseVersion.Parse("1.0.0"),
            ReleaseVersion.Parse("1.0.0"),
            PreferredMode: AdditionRuntimeMode.Service,
            RequiresUi: false,
            ProvidesBackgroundService: true);
        var serviceAct = await runtime.ActivateAsync(record.Id, validService);
        Assert.True(serviceAct.IsSuccess, serviceAct.Error?.ToString());
        Assert.Equal(AdditionRuntimeMode.Service, serviceAct.Value!.Mode);
        Assert.Equal("service:ecl.shared-rt", serviceAct.Value.RuntimeKey);
    }

    [Fact]
    public async Task CredentialProxyWhitelistExposesSanitizedAccountCapabilitiesWithoutTokens()
    {
        var thirdParty = new Account
        {
            Id = "acc-tp",
            Type = AccountType.ThirdParty,
            Name = "SkinUser",
            Uuid = "00000000000000000000000000000099",
            AccessToken = "raw-secret-access",
            RefreshToken = "raw-secret-refresh",
            ClientToken = "raw-secret-client",
        };
        var gateway = new HostManagedCredentialGateway(new StubAccountService(thirdParty));
        var result = await gateway.ExecuteAsync(
            AdditionId.Parse("ecl.appearance-enhance"),
            AdditionCredentialOperations.AccountCapabilities,
            null);
        Assert.True(result.IsSuccess, result.Error?.ToString());
        Assert.Contains("\"canReadAppearance\":true", result.Value, StringComparison.Ordinal);
        Assert.Contains("\"canWriteAppearance\":false", result.Value, StringComparison.Ordinal);
        Assert.Contains("\"canAssociateWardrobe\":false", result.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-secret", result.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NbtExplorerStreamsLargeFilesAndBrowsesRegionChunks()
    {
        using var environment = new TestEnvironment();
        await using var provider = environment.CreateServices();
        var instances = provider.GetRequiredService<IInstanceService>();
        var created = await instances.CreateAsync("WorldNbt", "1.20.1");
        Assert.True(created.IsSuccess, created.Error?.ToString());
        var instance = created.Value!;
        var regionDir = Path.Combine(environment.Paths.GetInstanceGameDirectory(instance.Id), "saves", "Test", "region");
        Directory.CreateDirectory(regionDir);

        // 构造合法的最小 .mca 文件：包含位于 local (3, 4) 的 Zlib 压缩区块 NBT。
        var chunkNbt = new NbtTag(NbtTagType.Compound, string.Empty);
        chunkNbt.Add(new NbtTag(NbtTagType.Int, "DataVersion", 3465));
        chunkNbt.Add(new NbtTag(NbtTagType.String, "Status", "minecraft:full"));
        byte[] rawNbt;
        using (var ms = new MemoryStream())
        {
            NbtFile.Write(ms, chunkNbt, NbtCompression.None);
            rawNbt = ms.ToArray();
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(rawNbt, 0, rawNbt.Length);
            }

            compressed = ms.ToArray();
        }

        var region = new byte[4096 * 3]; // 2 扇区头 + 1 扇区区块
        var slot = 3 + (4 * 32);
        region[slot * 4] = 0;
        region[(slot * 4) + 1] = 0;
        region[(slot * 4) + 2] = 2; // sectorOffset = 2
        region[(slot * 4) + 3] = 1; // sectorCount = 1
        BinaryPrimitives.WriteUInt32BigEndian(region.AsSpan(4096 + (slot * 4), 4), 1700000000);
        BinaryPrimitives.WriteInt32BigEndian(region.AsSpan(8192, 4), compressed.Length + 1);
        region[8196] = 2; // Zlib
        compressed.CopyTo(region.AsSpan(8197));

        var mcaPath = Path.Combine(regionDir, "r.-1.2.mca");
        await File.WriteAllBytesAsync(mcaPath, region);

        using var fixture = new ModuleAdditionFixture();
        var instanceGateway = new HostManagedInstanceGateway(
            instances,
            provider.GetRequiredService<InstanceFileAccessService>(),
            provider.GetRequiredService<IInstanceTransactionService>());
        var (runtime, record) = await fixture.InstallGrantAndActivateAsync(
            "ecl.nbt-explorer",
            "0.1.0",
            FindModuleAssembly("ECL.NbtExplorer.dll"),
            [
                new(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: true),
                new(AdditionCapabilityCatalog.InstanceFilesStreamRead, "1.0.0", Required: false),
            ],
            new AdditionRuntimeGateways(Instances: instanceGateway));
        await using var _ = runtime;

        var chunksJson = await runtime.ExecuteAsync(
            record.Id,
            "region-chunks",
            JsonSerializer.Serialize(new { instanceId = instance.Id, relativePath = "saves/Test/region/r.-1.2.mca" }));
        Assert.True(chunksJson.IsSuccess, chunksJson.Error?.ToString());
        using (var doc = JsonDocument.Parse(chunksJson.Value!))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("summary").GetProperty("presentChunks").GetInt32());
            var chunk = doc.RootElement.GetProperty("chunks")[0];
            Assert.Equal(3, chunk.GetProperty("localX").GetInt32());
            Assert.Equal(4, chunk.GetProperty("localZ").GetInt32());
            Assert.Equal(-29, chunk.GetProperty("chunkX").GetInt32());
            Assert.Equal(68, chunk.GetProperty("chunkZ").GetInt32());
        }

        var inspected = await runtime.ExecuteAsync(
            record.Id,
            "region-chunk-inspect",
            JsonSerializer.Serialize(new
            {
                instanceId = instance.Id,
                relativePath = "saves/Test/region/r.-1.2.mca",
                localX = 3,
                localZ = 4,
            }));
        Assert.True(inspected.IsSuccess, inspected.Error?.ToString());
        Assert.Contains("3465", inspected.Value, StringComparison.Ordinal);
        Assert.Contains("minecraft:full", inspected.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void VanillaToolkitOfflineCalculatorsProduceExactVersionTaggedResults()
    {
        var coords = VanillaToolkitCalculators.CalculateCoordinates(-513, 64, 1024, fromNether: false);
        Assert.Equal(-65, coords.NetherX);
        Assert.Equal(128, coords.NetherZ);
        Assert.Equal(-33, coords.ChunkX);
        Assert.Equal(64, coords.ChunkZ);
        Assert.Equal("r.-2.2.mca", coords.RegionFileName);

        var xp30 = VanillaToolkitCalculators.CalculateExperience(0, 30);
        Assert.Equal(1395, xp30.DeltaExperience);
        Assert.Equal(7, xp30.ExperienceForNextLevel);

        var anvil = VanillaToolkitCalculators.CalculateAnvil(
            targetPriorWork: 4,
            sacrificePriorWork: 3,
            baseCombineCost: 20,
            rename: true,
            enchantments: ["sharpness", "smite", "mending"]);
        Assert.Equal(22, anvil.PriorWorkPenalty); // 15 + 7
        Assert.Equal(43, anvil.TotalLevelCost);
        Assert.True(anvil.SurvivalTooExpensive);
        Assert.Single(anvil.Conflicts);

        var legacyGive = VanillaToolkitCalculators.GetCommandTemplates("1.20.1").Single(t => t.Id == "give");
        var modernGive = VanillaToolkitCalculators.GetCommandTemplates("1.21.1").Single(t => t.Id == "give");
        Assert.Contains("{<nbt>}", legacyGive.Syntax, StringComparison.Ordinal);
        Assert.Contains("<components>", modernGive.Syntax, StringComparison.Ordinal);
    }

    [Fact]
    public void GitHubRepositoryPolicyAcceptsShortIssueReferencesAndRejectsInvalidFragments()
    {
        Assert.True(GitHubRepositoryPolicy.TryParse("#123", null, out var issue, out var error), error);
        Assert.Equal(GitHubResourceKind.Issue, issue.Kind);
        Assert.Equal("123", issue.Identifier);
        Assert.Equal(GitHubRepositoryPolicy.Target.Slug, $"{issue.Owner}/{issue.Repository}");

        Assert.False(GitHubRepositoryPolicy.TryParse("#0", null, out _, out _));
        Assert.False(GitHubRepositoryPolicy.TryParse("#heading", null, out _, out _));

        // 存在上下文时仍作为锚点处理。
        Assert.True(GitHubRepositoryPolicy.TryParse(
            "https://github.com/hellokug2699/Ender-Craft-Launcher/blob/main/README.md",
            null,
            out var context,
            out _));
        Assert.True(GitHubRepositoryPolicy.TryParse("#overview", context, out var anchored, out _));
        Assert.Equal("overview", anchored.Anchor);
    }

    private sealed class StubFileImportGateway(AdditionImportedFile file) : IAdditionFileImportGateway
    {
        public Task<Result<AdditionImportedFile>> ImportAsync(
            AdditionId caller,
            string? title,
            IReadOnlyList<string>? allowedExtensions,
            int maxBytes,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionImportedFile>.Ok(file));
    }

    private static string FindModuleAssembly(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ECL.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        var matches = Directory
            .EnumerateFiles(Path.Combine(directory!.FullName, "additions"), fileName, SearchOption.AllDirectories)
            .Where(path => path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}{configuration}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
        Assert.NotEmpty(matches);
        return matches[0];
    }

    private sealed class StubAccountService(Account account) : IAccountService
    {
        public Task<IReadOnlyList<Account>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Account>>([account]);

        public Task<Account?> GetDefaultAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Account?>(account);

        public Task<Account?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Account?>(account.Id == accountId ? account : null);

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
