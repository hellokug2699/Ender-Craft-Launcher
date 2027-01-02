// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.TestAddition;
using Ecl.Tests.Deployment;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>ADR 0032：目录、依赖、安装事务、按需加载与卸载边界。</summary>
public sealed class AdditionTests
{
    [Fact]
    public void CatalogParserRejectsUnknownFieldsInsecurePackageAndDuplicates()
    {
        var valid = AdditionsTestData.CreateCatalogJson(AdditionsTestData.CreateEntry("ecl.alpha"));
        var parsed = AdditionCatalogParser.Parse(valid);
        Assert.True(parsed.IsSuccess, parsed.Error?.ToString());
        Assert.Single(parsed.Value!.Additions);

        var unknown = valid.Replace("\"additions\":", "\"unknownField\": true, \"additions\":", StringComparison.Ordinal);
        Assert.Equal("additions.catalog_invalid_json", AdditionCatalogParser.Parse(unknown).Error?.Code);

        var insecure = valid.Replace("https://example.invalid/", "http://example.invalid/", StringComparison.Ordinal);
        Assert.Equal("additions.catalog_package_invalid", AdditionCatalogParser.Parse(insecure).Error?.Code);

        var duplicate = AdditionCatalogParser.Serialize(
            new AdditionCatalog(
                AdditionCatalogParser.CurrentSchemaVersion,
                ReleaseVersion.Parse("1.0.0"),
                [
                    AdditionsTestData.CreateEntry("ecl.alpha"),
                    AdditionsTestData.CreateEntry("ecl.alpha"),
                ]));
        Assert.Equal("additions.catalog_duplicate_id", AdditionCatalogParser.Parse(duplicate).Error?.Code);

        var dataWithoutSchema = AdditionCatalogParser.Serialize(
            new AdditionCatalog(
                AdditionCatalogParser.CurrentSchemaVersion,
                ReleaseVersion.Parse("1.0.0"),
                [AdditionsTestData.CreateEntry("ecl.data", type: AdditionType.Data) with { DataSchemaVersion = null }]));
        Assert.Equal("additions.catalog_data_schema_missing", AdditionCatalogParser.Parse(dataWithoutSchema).Error?.Code);
    }

    [Fact]
    public void PlannerResolvesDependenciesInDependencyFirstOrder()
    {
        var catalog = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.feature", dependencies: [Dep("ecl.data")]),
            AdditionsTestData.CreateEntry("ecl.data", type: AdditionType.Data, dataSchemaVersion: 1));

        var plan = new AdditionPlanner().Plan(
            catalog,
            [],
            [AdditionId.Parse("ecl.feature")],
            ReleaseVersion.Parse("1.0.0"),
            "windows");

        Assert.True(plan.IsSuccess, plan.Error?.ToString());
        Assert.Equal(["ecl.data", "ecl.feature"], plan.Value!.Install.Select(item => item.Entry.Id.Value));
    }

    [Fact]
    public void PlannerRejectsCyclesMissingDependenciesAndCoreApiMismatch()
    {
        var cycle = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.a", dependencies: [Dep("ecl.b")]),
            AdditionsTestData.CreateEntry("ecl.b", dependencies: [Dep("ecl.a")]));
        var planner = new AdditionPlanner();
        Assert.Equal(
            "additions.dependency_cycle",
            planner.Plan(cycle, [], [AdditionId.Parse("ecl.a")], ReleaseVersion.Parse("1.0.0"), "windows").Error?.Code);

        var missing = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.a", dependencies: [Dep("ecl.absent")]));
        Assert.Equal(
            "additions.dependency_missing",
            planner.Plan(missing, [], [AdditionId.Parse("ecl.a")], ReleaseVersion.Parse("1.0.0"), "windows").Error?.Code);

        var incompatible = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.a", coreMin: "2.0.0", coreMax: "3.0.0"));
        Assert.Equal(
            "additions.incompatible_core_api",
            planner.Plan(incompatible, [], [AdditionId.Parse("ecl.a")], ReleaseVersion.Parse("1.0.0"), "windows").Error?.Code);

        var wrongPlatform = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.a", platforms: ["linux"]));
        Assert.Equal(
            "additions.platform_unsupported",
            planner.Plan(wrongPlatform, [], [AdditionId.Parse("ecl.a")], ReleaseVersion.Parse("1.0.0"), "windows").Error?.Code);
    }

    [Fact]
    public void PlannerKeepsInstalledDependencyThatSatisfiesRangeAndDetectsUpdates()
    {
        var catalog = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.feature", version: "1.1.0", dependencies: [Dep("ecl.data", "1.0.0")]),
            AdditionsTestData.CreateEntry("ecl.data", type: AdditionType.Data, version: "1.0.5", dataSchemaVersion: 1));
        var installed = new[]
        {
            AdditionsTestData.CreateInstalled("ecl.data", "1.0.0", AdditionType.Data),
        };

        var plan = new AdditionPlanner().Plan(
            catalog,
            installed,
            [AdditionId.Parse("ecl.feature")],
            ReleaseVersion.Parse("1.0.0"),
            "windows");

        Assert.True(plan.IsSuccess, plan.Error?.ToString());
        Assert.Equal(["ecl.feature"], plan.Value!.Install.Select(item => item.Entry.Id.Value));
        Assert.Empty(plan.Value.Update);
    }

    [Fact]
    public void PlannerRefusesSilentDowngradeForExplicitTarget()
    {
        var catalog = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.feature", version: "1.0.0"));
        var installed = new[]
        {
            AdditionsTestData.CreateInstalled("ecl.feature", "1.2.0", AdditionType.Feature),
        };

        var plan = new AdditionPlanner().Plan(
            catalog,
            installed,
            [AdditionId.Parse("ecl.feature")],
            ReleaseVersion.Parse("1.0.0"),
            "windows");

        Assert.False(plan.IsSuccess);
        Assert.Equal("additions.downgrade_refused", plan.Error?.Code);
    }

    [Fact]
    public async Task InstallerRollbackVerifiesPreviousFilesRestoresCapabilitiesAndInvokesBeforeMutate()
    {
        using var fixture = new AdditionFixture();

        var capV1 = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.SelfDataRead,
            "1.0.0",
            Required: true,
            "read");
        var capV2 = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.NetworkHttpRequest,
            "1.0.0",
            Required: false,
            "net");

        var v1 = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.demo",
            "1.0.0",
            capabilities: [capV1]);
        var v2 = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.demo",
            "2.0.0",
            capabilities: [capV1, capV2]);

        var deactivated = new List<string>();
        var installer = new AdditionInstaller(
            new LocalAdditionPackageProvider(fixture.PackageDirectory),
            fixture.StateStore,
            fixture.AdditionsRoot,
            logger: null,
            beforeMutate: (id, _) =>
            {
                deactivated.Add(id.Value);
                return Task.CompletedTask;
            });

        Assert.True((await installer.InstallAsync(v1.Entry, publisherKeyId: "k1")).IsSuccess);
        Assert.True((await installer.InstallAsync(v2.Entry, publisherKeyId: "k1")).IsSuccess);
        Assert.Equal(2, deactivated.Count);

        var rolled = await installer.RollbackAsync(AdditionId.Parse("ecl.demo"));
        Assert.True(rolled.IsSuccess, rolled.Error?.ToString());
        Assert.Equal("1.0.0", rolled.Value!.Version.ToString());
        Assert.Single(rolled.Value.Capabilities);
        Assert.Equal(AdditionCapabilityCatalog.SelfDataRead, rolled.Value.Capabilities[0].Id);
        Assert.Equal(
            AdditionCapabilityCatalog.ComputePermissionsDigest([capV1]),
            rolled.Value.PermissionsDigest);
        Assert.Equal(3, deactivated.Count);

        // 篡改上一版本（2.0.0）文件后再次回滚必须被拒绝。
        var v2Dir = installer.GetVersionDirectory(AdditionId.Parse("ecl.demo"), ReleaseVersion.Parse("2.0.0"));
        var anyFile = Directory.EnumerateFiles(v2Dir).First(path => !path.EndsWith("addition.json", StringComparison.OrdinalIgnoreCase));
        await File.WriteAllTextAsync(anyFile, "corrupted");

        var tamperedRollback = await installer.RollbackAsync(AdditionId.Parse("ecl.demo"));
        Assert.False(tamperedRollback.IsSuccess);
        Assert.True(
            tamperedRollback.Error?.Code is "additions.package_file_size_mismatch" or "additions.package_file_hash_mismatch",
            tamperedRollback.Error?.ToString());
    }

    [Fact]
    public async Task InstallerUninstallRemoveDataDeletesDataDirectoryAndRemoveGrantsCleansRecords()
    {
        using var fixture = new AdditionFixture();

        var cap = new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: true, "read");
        var pkg = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.clean", "1.0.0", capabilities: [cap]);
        var installer = fixture.CreateInstaller();
        var installed = await installer.InstallAsync(pkg.Entry, publisherKeyId: "k1");
        Assert.True(installed.IsSuccess);

        var dataDir = installer.DataDirectory(pkg.Entry.Id);
        Directory.CreateDirectory(dataDir);
        await File.WriteAllTextAsync(Path.Combine(dataDir, "user.json"), "{}");

        var capabilities = fixture.CreateCapabilityManager();
        AdditionsTestData.GrantAll(capabilities, pkg.Entry, installed.Value!, "k1");

        var uninstall = await installer.UninstallAsync(pkg.Entry.Id, force: false, removeData: true);
        Assert.True(uninstall.IsSuccess, uninstall.Error?.ToString());
        Assert.False(Directory.Exists(dataDir));

        Assert.True(capabilities.RemoveGrants(pkg.Entry.Id).IsSuccess);
        var grants = capabilities.GrantStore.Load();
        Assert.Empty(grants.Document.Consents);
        Assert.Empty(grants.Document.Grants);
    }

    [Fact]
    public void PlannerOrdersUpdatesDependenciesFirst()
    {
        var catalog = AdditionsTestData.CreateCatalog(
            AdditionsTestData.CreateEntry("ecl.feature", version: "2.0.0", dependencies: [Dep("ecl.data", "2.0.0")]),
            AdditionsTestData.CreateEntry("ecl.data", type: AdditionType.Data, version: "2.0.0", dataSchemaVersion: 1));
        var installed = new[]
        {
            AdditionsTestData.CreateInstalled("ecl.data", "1.0.0", AdditionType.Data),
            AdditionsTestData.CreateInstalled("ecl.feature", "1.0.0", AdditionType.Feature),
        };

        var plan = new AdditionPlanner().Plan(
            catalog,
            installed,
            [AdditionId.Parse("ecl.feature")],
            ReleaseVersion.Parse("1.0.0"),
            "windows");

        Assert.True(plan.IsSuccess, plan.Error?.ToString());
        Assert.Equal(["ecl.data", "ecl.feature"], plan.Value!.Ordered.Select(item => item.Entry.Id.Value));
        Assert.Equal(["ecl.data", "ecl.feature"], plan.Value.All.Select(item => item.Entry.Id.Value));
    }

    [Fact]
    public void ConsentDecisionBindsPermissionsAndRequiresReconsentWhenCapabilitiesChange()
    {
        using var fixture = new AdditionFixture();
        var manager = fixture.CreateCapabilityManager();
        var declarations = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
        };
        var entry = AdditionsTestData.CreateEntry("ecl.demo", capabilities: declarations);
        var installed = new InstalledAddition(
            entry.Id,
            entry.Type,
            entry.Version,
            Path.Combine(fixture.AdditionsRoot, "packages", "ecl.demo", "1.0.0"),
            "demo.dll",
            Enabled: true,
            DataSchemaVersion: null,
            Files: [],
            InstalledAt: DateTimeOffset.UtcNow)
        {
            PublisherKeyId = "ecl-additions",
            PermissionsDigest = AdditionCapabilityCatalog.ComputePermissionsDigest(declarations),
            Capabilities = declarations,
        };

        var prompt = manager.BuildPrompt([new PlannedAddition(entry, "test")], [], "ecl-additions");
        Assert.True(prompt.IsSuccess, prompt.Error?.ToString());
        Assert.True(prompt.Value!.RequiresConsent);

        var incomplete = manager.RecordConsent(
            prompt.Value,
            new AdditionConsentDecision([], [], DateTimeOffset.UtcNow));
        Assert.Equal("additions.consent_incomplete", incomplete.Error?.Code);

        var deniedRequired = manager.RecordConsent(
            prompt.Value,
            new AdditionConsentDecision(
                [entry.Id],
                [new AdditionCapabilityApproval(entry.Id, AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false)],
                DateTimeOffset.UtcNow));
        Assert.Equal("additions.capability_required_denied", deniedRequired.Error?.Code);

        var accepted = manager.RecordConsent(
            prompt.Value,
            new AdditionConsentDecision(
                [entry.Id],
                [new AdditionCapabilityApproval(entry.Id, AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true)],
                DateTimeOffset.UtcNow));
        Assert.True(accepted.IsSuccess, accepted.Error?.ToString());

        // 同一发布者、同一权限清单的更新不需要重复打扰用户；可选能力仍未授予。
        var unchanged = manager.BuildPrompt([new PlannedAddition(entry with { Version = ReleaseVersion.Parse("1.0.1") }, "update")], [installed], "ecl-additions");
        Assert.True(unchanged.IsSuccess, unchanged.Error?.ToString());
        Assert.False(unchanged.Value!.RequiresConsent);
        var states = manager.GetStates(installed);
        Assert.True(states.IsSuccess);
        Assert.False(states.Value!.Single(state => state.Definition.Id == AdditionCapabilityCatalog.SelfDataRead).Granted);
        Assert.True(states.Value!.Single(state => state.Definition.Id == AdditionCapabilityCatalog.SelfDataWrite).Granted);
        Assert.True(manager.RegrantCapability(installed, AdditionCapabilityCatalog.SelfDataRead).IsSuccess);
        Assert.True(manager.GetStates(installed).Value!.Single(state => state.Definition.Id == AdditionCapabilityCatalog.SelfDataRead).Granted);
        Assert.True(manager.RevokeCapability(installed, AdditionCapabilityCatalog.SelfDataWrite).IsSuccess);
        Assert.Equal(
            "additions.capability_denied",
            manager.AuthorizeCapability(installed, AdditionCapabilityCatalog.SelfDataWrite, AdditionCapabilityOperations.Write).Error?.Code);

        // 权限范围扩大（可选变必需）后权限摘要变化，必须重新取得授权。
        var expanded = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: true),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
        };
        var expandedEntry = entry with { Version = ReleaseVersion.Parse("1.1.0"), Capabilities = expanded };
        var expandedPrompt = manager.BuildPrompt([new PlannedAddition(expandedEntry, "update")], [installed], "ecl-additions");
        Assert.True(expandedPrompt.IsSuccess, expandedPrompt.Error?.ToString());
        Assert.True(expandedPrompt.Value!.RequiresConsent);
    }

    [Fact]
    public async Task PackageIsVerifiedAndInstalledTransactionally()
    {
        using var fixture = new AdditionFixture();
        var package = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.demo", "1.0.0");
        var installer = fixture.CreateInstaller();

        var installed = await installer.InstallAsync(package.Entry);

        Assert.True(installed.IsSuccess, installed.Error?.ToString());
        var record = installed.Value!;
        Assert.True(record.Enabled);
        Assert.True(Directory.Exists(fixture.Installer.GetVersionDirectory(record.Id, record.Version)));
        var state = fixture.StateStore.Load();
        Assert.False(state.IsCorrupt);
        Assert.Single(state.Document.Additions);
        Assert.True(File.Exists(Path.Combine(record.Directory, "addition.json")));
    }

    [Fact]
    public async Task TamperedPackageAndUnexpectedFileAreRejectedWithoutStateChange()
    {
        using var fixture = new AdditionFixture();
        var package = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.demo", "1.0.0");
        // 保持 zip 长度不变地篡改内容，验证安装器校验的是哈希而不是仅看大小。
        var bytes = await File.ReadAllBytesAsync(package.ZipPath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(package.ZipPath, bytes);

        var installer = fixture.CreateInstaller();
        var tampered = await installer.InstallAsync(package.Entry);
        Assert.Equal("additions.package_hash_mismatch", tampered.Error?.Code);
        Assert.Empty(fixture.StateStore.Load().Document.Additions);

        var clean = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.demo2", "1.0.0", extraFiles: new Dictionary<string, byte[]> { ["extra.dll"] = [1, 2, 3] });
        var unexpected = await installer.InstallAsync(clean.Entry);
        Assert.Equal("additions.package_unexpected_file", unexpected.Error?.Code);
        Assert.Empty(fixture.StateStore.Load().Document.Additions);
    }

    [Fact]
    public async Task UpdateKeepsPreviousVersionAndRollbackRestoresIt()
    {
        using var fixture = new AdditionFixture();
        var first = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.demo", "1.0.0");
        var second = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.demo", "1.0.1");
        var installer = fixture.CreateInstaller();

        Assert.True((await installer.InstallAsync(first.Entry)).IsSuccess);
        var updated = await installer.InstallAsync(second.Entry);
        Assert.True(updated.IsSuccess, updated.Error?.ToString());
        Assert.Equal("1.0.0", updated.Value!.PreviousVersion!.ToString());
        Assert.True(Directory.Exists(installer.GetVersionDirectory(first.Entry.Id, first.Entry.Version)));

        var rolledBack = await installer.RollbackAsync(second.Entry.Id);
        Assert.True(rolledBack.IsSuccess, rolledBack.Error?.ToString());
        Assert.Equal("1.0.0", rolledBack.Value!.Version.ToString());
        Assert.Equal("1.0.1", rolledBack.Value.PreviousVersion!.ToString());
    }

    [Fact]
    public async Task UninstallRefusesDependentsAndKeepsUserData()
    {
        using var fixture = new AdditionFixture();
        var data = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.data",
            "1.0.0",
            dataSchemaVersion: 1);
        var feature = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.feature",
            "1.0.0",
            dependencies: [Dep("ecl.data")]);
        var installer = fixture.CreateInstaller();

        Assert.True((await installer.InstallAsync(data.Entry)).IsSuccess);
        Assert.True((await installer.InstallAsync(feature.Entry)).IsSuccess);

        var refused = await installer.UninstallAsync(data.Entry.Id);
        Assert.Equal("additions.dependency_in_use", refused.Error?.Code);

        var userData = installer.DataDirectory(data.Entry.Id);
        Directory.CreateDirectory(userData);
        await File.WriteAllTextAsync(Path.Combine(userData, "keep.txt"), "keep");

        Assert.True((await installer.UninstallAsync(feature.Entry.Id)).IsSuccess);
        Assert.True((await installer.UninstallAsync(data.Entry.Id)).IsSuccess);
        Assert.True(File.Exists(Path.Combine(userData, "keep.txt")));
        Assert.False(Directory.Exists(installer.GetAdditionPackageDirectory(data.Entry.Id)));
    }

    [Fact]
    public async Task RuntimeLoadsModuleOnDemandInSeparateProcessAndEnforcesCapabilities()
    {
        using var fixture = new AdditionFixture();
        var capabilities = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
        };
        var package = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.runtime",
            "1.0.0",
            capabilities: capabilities);
        var installer = fixture.CreateInstaller();
        var installed = await installer.InstallAsync(package.Entry, publisherKeyId: "ecl-test-publisher");
        Assert.True(installed.IsSuccess, installed.Error?.ToString());
        var record = fixture.StateStore.Load().Document.Additions.Single();
        Assert.Equal("ecl-test-publisher", record.PublisherKeyId);
        var manager = fixture.CreateCapabilityManager();
        AdditionsTestData.GrantAll(manager, package.Entry, record, "ecl-test-publisher");

        var runtime = new AdditionRuntime(
            fixture.StateStore,
            fixture.AdditionsRoot,
            ReleaseVersion.Parse("1.0.0"),
            capabilityManager: manager);
        await using var _ = runtime;
        var activated = await runtime.ActivateAsync(package.Entry.Id);

        Assert.True(activated.IsSuccess, activated.Error?.ToString());
        Assert.NotEqual(Environment.ProcessId, activated.Value!.ProcessId);
        var dataDirectory = installer.DataDirectory(package.Entry.Id);
        Assert.True(File.Exists(Path.Combine(dataDirectory, "initialized.txt")));
        Assert.Contains(package.Entry.Id.Value, await File.ReadAllTextAsync(Path.Combine(dataDirectory, "initialized.txt")));
        Assert.Contains(runtime.Snapshot(), item => item.Id == package.Entry.Id && item.State == AdditionLoadState.Loaded);

        var read = await runtime.ExecuteAsync(package.Entry.Id, "read", "initialized.txt");
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Contains("ecl.runtime", read.Value);

        // 撤销写入能力后，下一次隔离宿主请求立即被父进程 Broker 拒绝；读取能力仍保留。
        Assert.True(manager.RevokeCapability(record, AdditionCapabilityCatalog.SelfDataWrite).IsSuccess);
        var denied = await runtime.ExecuteAsync(package.Entry.Id, "write", "denied.txt");
        Assert.Equal("additions.capability_denied", denied.Error?.Code);
        Assert.False(File.Exists(Path.Combine(dataDirectory, "denied.txt")));
        Assert.True((await runtime.ExecuteAsync(package.Entry.Id, "read", "initialized.txt")).IsSuccess);

        Assert.True((await runtime.DeactivateAsync(package.Entry.Id)).IsSuccess);
        Assert.Contains(runtime.Snapshot(), item => item.Id == package.Entry.Id && item.State == AdditionLoadState.NotLoaded);
    }

    [Fact]
    public async Task RuntimeRefusesActivationWithoutRequiredCapabilityGrant()
    {
        using var fixture = new AdditionFixture();
        var package = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.runtime",
            "1.0.0",
            capabilities:
            [
                new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
            ]);
        Assert.True((await fixture.CreateInstaller().InstallAsync(package.Entry, publisherKeyId: "ecl-test-publisher")).IsSuccess);
        var runtime = new AdditionRuntime(fixture.StateStore, fixture.AdditionsRoot, ReleaseVersion.Parse("1.0.0"));
        await using var _ = runtime;

        var activated = await runtime.ActivateAsync(package.Entry.Id);

        Assert.Equal("additions.capability_required_missing", activated.Error?.Code);
    }

    [Fact]
    public async Task RuntimeCrashIsIsolatedAndRestartRequiresExplicitNewRuntimeId()
    {
        using var fixture = new AdditionFixture();
        var package = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.runtime",
            "1.0.0",
            capabilities:
            [
                new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
            ]);
        var installer = fixture.CreateInstaller();
        Assert.True((await installer.InstallAsync(package.Entry, publisherKeyId: "ecl-test-publisher")).IsSuccess);
        var record = fixture.StateStore.Load().Document.Additions.Single();
        var manager = fixture.CreateCapabilityManager();
        AdditionsTestData.GrantAll(manager, package.Entry, record, "ecl-test-publisher");
        var runtime = new AdditionRuntime(fixture.StateStore, fixture.AdditionsRoot, ReleaseVersion.Parse("1.0.0"), capabilityManager: manager);
        await using var _ = runtime;
        var first = await runtime.ActivateAsync(package.Entry.Id);
        Assert.True(first.IsSuccess, first.Error?.ToString());

        var crashed = await runtime.ExecuteAsync(package.Entry.Id, "crash");

        Assert.Equal("additions.runtime_crashed", crashed.Error?.Code);
        var broken = Assert.Single(runtime.Snapshot(), item => item.Id == package.Entry.Id);
        Assert.Equal(AdditionLoadState.Broken, broken.State);
        // 崩溃后不会自动重启；显式激活时才创建新的 Runtime ID。
        var restarted = await runtime.ActivateAsync(package.Entry.Id);
        Assert.True(restarted.IsSuccess, restarted.Error?.ToString());
        Assert.NotEqual(first.Value!.RuntimeId, restarted.Value!.RuntimeId);
        Assert.NotEqual(first.Value.ProcessId, restarted.Value.ProcessId);
    }

    [Fact]
    public async Task ReleasedAdditionModuleLoadsInIsolatedHostWithoutCoreAssemblies()
    {
        using var fixture = new AdditionFixture();
        var capabilities = new[]
        {
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
            new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
        };
        var package = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.isolated-demo",
            "0.1.0",
            capabilities: capabilities,
            entryAssemblyPath: typeof(TestAdditionModule).Assembly.Location);
        var installer = fixture.CreateInstaller();
        var installed = await installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions");
        Assert.True(installed.IsSuccess, installed.Error?.ToString());
        var record = fixture.StateStore.Load().Document.Additions.Single();
        var manager = fixture.CreateCapabilityManager();
        AdditionsTestData.GrantAll(manager, package.Entry, record, "ecl-additions");
        var runtime = new AdditionRuntime(
            fixture.StateStore,
            fixture.AdditionsRoot,
            ReleaseVersion.Parse("1.0.0"),
            capabilityManager: manager);
        await using var _ = runtime;

        var activated = await runtime.ActivateAsync(package.Entry.Id);
        Assert.True(activated.IsSuccess, activated.Error?.ToString());
        var read = await runtime.ExecuteAsync(package.Entry.Id, "read", "initialized.txt");
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Contains("ecl.isolated-demo", read.Value);
        Assert.Contains("0.1.0", read.Value);
    }

    [Fact]
    public async Task RuntimeRefusesDisabledAndIncompatibleAdditions()
    {
        using var fixture = new AdditionFixture();
        var package = AdditionsTestData.CreatePackage(fixture.PackageDirectory, "ecl.runtime", "1.0.0");
        var installer = fixture.CreateInstaller();
        Assert.True((await installer.InstallAsync(package.Entry)).IsSuccess);
        Assert.True((await installer.SetEnabledAsync(package.Entry.Id, false)).IsSuccess);

        var runtime = new AdditionRuntime(
            fixture.StateStore,
            fixture.AdditionsRoot,
            ReleaseVersion.Parse("1.0.0"));
        Assert.Equal("additions.disabled", (await runtime.ActivateAsync(package.Entry.Id)).Error?.Code);

        Assert.True((await installer.SetEnabledAsync(package.Entry.Id, true)).IsSuccess);
        var incompatible = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.newer",
            "1.0.0",
            coreMin: "2.0.0",
            coreMax: "3.0.0");
        Assert.True((await installer.InstallAsync(incompatible.Entry)).IsSuccess);
        Assert.Equal(
            "additions.incompatible_core_api",
            (await runtime.ActivateAsync(incompatible.Entry.Id)).Error?.Code);
    }

    [Fact]
    public async Task CatalogServiceVerifiesSignatureAndFallsBackToCacheOffline()
    {
        using var directory = new TempDirectory();
        var (payload, trustJson) = AdditionsTestData.SignCatalog(
            AdditionsTestData.CreateCatalogJson(AdditionsTestData.CreateEntry("ecl.alpha")));
        var trust = UpdateTrustStore.FromJson(trustJson).Value!;
        var store = new AdditionCatalogStore(Path.Combine(directory.Path, "catalog"));
        var source = new FakeCatalogSource { Payload = payload };
        var service = new AdditionCatalogService(source, store, trust);

        var online = await service.GetAsync();
        Assert.True(online.IsSuccess, online.Error?.ToString());
        Assert.False(online.Value!.FromCache);
        Assert.Single(online.Value.Catalog.Additions);

        source.Fail = true;
        var offline = await service.GetAsync();
        Assert.True(offline.IsSuccess, offline.Error?.ToString());
        Assert.True(offline.Value!.FromCache);
        Assert.Contains(offline.Value.Warnings, warning => warning.Contains("缓存", StringComparison.Ordinal));

        var tampered = await service.GetAsync(allowCache: false);
        Assert.False(tampered.IsSuccess);
    }

    [Fact]
    public async Task CatalogServiceRejectsTamperedCatalogAndUnavailableCache()
    {
        using var directory = new TempDirectory();
        var (payload, trustJson) = AdditionsTestData.SignCatalog(
            AdditionsTestData.CreateCatalogJson(AdditionsTestData.CreateEntry("ecl.alpha")));
        var trust = UpdateTrustStore.FromJson(trustJson).Value!;
        var store = new AdditionCatalogStore(Path.Combine(directory.Path, "catalog"));
        var tampered = payload with { CatalogJson = payload.CatalogJson.Replace("ecl.alpha", "ecl.evil", StringComparison.Ordinal) };
        var service = new AdditionCatalogService(new FakeCatalogSource { Payload = tampered }, store, trust);

        var result = await service.GetAsync(allowCache: false);

        Assert.False(result.IsSuccess);
        var empty = new AdditionCatalogService(
            new FakeCatalogSource { Fail = true },
            new AdditionCatalogStore(Path.Combine(directory.Path, "empty")),
            trust);
        Assert.Equal("additions.catalog_unavailable", (await empty.GetAsync()).Error?.Code);
    }

    [Fact]
    public async Task OfficialCatalogVerifiesAgainstPublishedTrust()
    {
        var repositoryRoot = FindRepositoryRoot();
        if (repositoryRoot is null)
        {
            return;
        }

        var catalogPath = Path.Combine(repositoryRoot, "additions", "catalog.json");
        var signaturePath = Path.Combine(repositoryRoot, "additions", "catalog.json.sig");
        var trustPath = Path.Combine(repositoryRoot, "build", "additions-trust.json");
        if (!File.Exists(catalogPath) || !File.Exists(signaturePath) || !File.Exists(trustPath))
        {
            return;
        }

        var catalog = await File.ReadAllTextAsync(catalogPath);
        var signature = await File.ReadAllTextAsync(signaturePath);
        var trust = await UpdateTrustStore.FromFileAsync(trustPath);
        Assert.True(trust.IsSuccess, trust.Error?.ToString());

        var verified = new UpdateSignatureVerifier(trust.Value!).Verify(
            Encoding.UTF8.GetBytes(catalog),
            Encoding.UTF8.GetBytes(signature));
        Assert.True(verified.IsSuccess, verified.Error?.ToString());
        Assert.True(AdditionCatalogParser.Parse(catalog).IsSuccess);
        Assert.Contains("ecl-additions", trust.Value!.KeyIds);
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

    private static AdditionDependency Dep(string id, string min = "1.0.0") =>
        new(AdditionId.Parse(id), ReleaseVersion.Parse(min));

    private sealed class FakeCatalogSource : IAdditionCatalogSource
    {
        public AdditionCatalogPayload? Payload { get; init; }

        public bool Fail { get; set; }

        public Task<Result<AdditionCatalogPayload>> FetchAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(
                Fail || Payload is null
                    ? Result<AdditionCatalogPayload>.Fail("additions.catalog_source_unreachable", "offline")
                    : Result<AdditionCatalogPayload>.Ok(Payload));
    }

    private sealed class AdditionFixture : IDisposable
    {
        public AdditionFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "ecl-addition-tests", Guid.NewGuid().ToString("N"));
            PackageDirectory = Path.Combine(Root, "packages");
            AdditionsRoot = Path.Combine(Root, "additions");
            Directory.CreateDirectory(PackageDirectory);
            StateStore = new AdditionStateStore(Path.Combine(AdditionsRoot, "installed.json"));
            Installer = new AdditionInstaller(
                new LocalAdditionPackageProvider(PackageDirectory),
                StateStore,
                AdditionsRoot);
        }

        public string Root { get; }

        public string PackageDirectory { get; }

        public string AdditionsRoot { get; }

        public AdditionStateStore StateStore { get; }

        public AdditionInstaller Installer { get; }

        public AdditionInstaller CreateInstaller() => Installer;

        public AdditionCapabilityManager CreateCapabilityManager() =>
            new(new AdditionGrantStore(Path.Combine(AdditionsRoot, "grants.json")));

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

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ecl-addition-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

internal static class AdditionsTestData
{
    public static AdditionEntry CreateEntry(
        string id,
        string version = "1.0.0",
        AdditionType type = AdditionType.Feature,
        IReadOnlyList<AdditionDependency>? dependencies = null,
        string coreMin = "1.0.0",
        string coreMax = "9.9.9",
        IReadOnlyList<string>? platforms = null,
        int? dataSchemaVersion = null,
        string sha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        IReadOnlyList<AdditionCapabilityDeclaration>? capabilities = null)
    {
        return new AdditionEntry(
            AdditionId.Parse(id),
            type,
            id,
            "test addition",
            ReleaseVersion.Parse(version),
            new AdditionPackage($"https://example.invalid/{id}-{version}.zip", 1024, sha256),
            new AdditionCoreApiRange(ReleaseVersion.Parse(coreMin), ReleaseVersion.Parse(coreMax)),
            dependencies ?? [],
            [],
            dataSchemaVersion ?? (type == AdditionType.Data ? 1 : null),
            platforms ?? [],
            Withdrawn: false)
        {
            Capabilities = capabilities ?? [],
        };
    }

    public static InstalledAddition CreateInstalled(string id, string version, AdditionType type) =>
        new(
            AdditionId.Parse(id),
            type,
            ReleaseVersion.Parse(version),
            Path.Combine(Path.GetTempPath(), "ecl-addition-installed", id, version),
            "unused.dll",
            Enabled: true,
            DataSchemaVersion: 1,
            Files: [],
            DateTimeOffset.UtcNow);

    public static AdditionPackageResult CreateDataPackage(
        string packageDirectory,
        string id,
        string version,
        int dataSchemaVersion,
        IReadOnlyDictionary<string, byte[]> files)
    {
        Directory.CreateDirectory(packageDirectory);
        var manifestFiles = files
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new
            {
                path = item.Key.Replace('\\', '/'),
                size = item.Value.Length,
                sha256 = UpdateHash.ComputeSha256(item.Value),
            })
            .ToList();
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = AdditionCatalogParser.CurrentSchemaVersion,
            id,
            version,
            dataSchemaVersion,
            files = manifestFiles,
            capabilities = Array.Empty<object>(),
        });
        var zipPath = Path.Combine(packageDirectory, $"{id}-{version}.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var (name, bytes) in files.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                var dataEntry = archive.CreateEntry(name.Replace('\\', '/'));
                using var stream = dataEntry.Open();
                stream.Write(bytes);
            }

            var manifestEntry = archive.CreateEntry(AdditionPackageManifestParser.FileName);
            using (var stream = manifestEntry.Open())
            {
                stream.Write(Encoding.UTF8.GetBytes(manifest));
            }
        }

        var packageBytes = File.ReadAllBytes(zipPath);
        var entry = new AdditionEntry(
            AdditionId.Parse(id),
            AdditionType.Data,
            id,
            "test data addition",
            ReleaseVersion.Parse(version),
            new AdditionPackage(
                $"https://example.invalid/{id}-{version}.zip",
                packageBytes.Length,
                UpdateHash.ComputeSha256(packageBytes)),
            new AdditionCoreApiRange(ReleaseVersion.Parse("1.0.0"), ReleaseVersion.Parse("9.9.9")),
            [],
            [],
            dataSchemaVersion,
            [],
            Withdrawn: false);
        return new AdditionPackageResult(entry, zipPath);
    }

    public static AdditionCatalog CreateCatalog(params AdditionEntry[] entries) =>
        new(AdditionCatalogParser.CurrentSchemaVersion, ReleaseVersion.Parse("1.0.0"), entries);

    public static string CreateCatalogJson(params AdditionEntry[] entries) =>
        AdditionCatalogParser.Serialize(CreateCatalog(entries));

    public static (AdditionCatalogPayload Payload, string TrustJson) SignCatalog(string catalogJson)
    {
        var (privateKey, _, trustJson, keyId) = DeploymentTestData.CreateKeys();
        var signature = DeploymentTestData.Sign(Encoding.UTF8.GetBytes(catalogJson), privateKey, keyId);
        return (new AdditionCatalogPayload(catalogJson, signature), trustJson);
    }

    public static AdditionPackageResult CreatePackage(
        string packageDirectory,
        string id,
        string version,
        IReadOnlyList<AdditionDependency>? dependencies = null,
        int? dataSchemaVersion = null,
        string coreMin = "1.0.0",
        string coreMax = "9.9.9",
        IReadOnlyDictionary<string, byte[]>? extraFiles = null,
        IReadOnlyList<AdditionCapabilityDeclaration>? capabilities = null,
        string? entryAssemblyPath = null)
    {
        Directory.CreateDirectory(packageDirectory);
        var assemblyPath = entryAssemblyPath ?? typeof(TestAdditionModule).Assembly.Location;
        var entryAssemblyName = Path.GetFileName(assemblyPath);
        var assemblyBytes = File.ReadAllBytes(assemblyPath);
        var assemblyHash = UpdateHash.ComputeSha256(assemblyBytes);
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = AdditionCatalogParser.CurrentSchemaVersion,
            id,
            version,
            entryAssembly = entryAssemblyName,
            files = new[]
            {
                new { path = entryAssemblyName, size = assemblyBytes.Length, sha256 = assemblyHash },
            },
            dataSchemaVersion,
            capabilities = (capabilities ?? []).Select(capability => new
            {
                id = capability.Id,
                version = capability.Version,
                required = capability.Required,
                purpose = capability.Purpose,
                targets = capability.Targets.Count == 0 ? null : capability.Targets.ToList(),
            }).ToList(),
        });
        var zipPath = Path.Combine(packageDirectory, $"{id}-{version}.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var assemblyEntry = archive.CreateEntry(entryAssemblyName);
            using (var stream = assemblyEntry.Open())
            {
                stream.Write(assemblyBytes);
            }

            var manifestEntry = archive.CreateEntry(AdditionPackageManifestParser.FileName);
            using (var stream = manifestEntry.Open())
            {
                stream.Write(Encoding.UTF8.GetBytes(manifest));
            }

            foreach (var (name, bytes) in extraFiles ?? new Dictionary<string, byte[]>())
            {
                var extra = archive.CreateEntry(name);
                using var stream = extra.Open();
                stream.Write(bytes);
            }
        }

        var packageBytes = File.ReadAllBytes(zipPath);
        var entry = new AdditionEntry(
            AdditionId.Parse(id),
            dataSchemaVersion is null ? AdditionType.Feature : AdditionType.Data,
            id,
            "test addition",
            ReleaseVersion.Parse(version),
            new AdditionPackage(
                $"https://example.invalid/{id}-{version}.zip",
                packageBytes.Length,
                UpdateHash.ComputeSha256(packageBytes)),
            new AdditionCoreApiRange(ReleaseVersion.Parse(coreMin), ReleaseVersion.Parse(coreMax)),
            dependencies ?? [],
            [],
            dataSchemaVersion,
            [],
            Withdrawn: false)
        {
            Capabilities = capabilities ?? [],
        };
        return new AdditionPackageResult(entry, zipPath);
    }

    public static void GrantAll(
        AdditionCapabilityManager manager,
        AdditionEntry entry,
        InstalledAddition installed,
        string publisherKeyId)
    {
        var prompt = manager.BuildPrompt([new PlannedAddition(entry, "test")], [installed], publisherKeyId);
        Assert.True(prompt.IsSuccess, prompt.Error?.ToString());
        var approvals = prompt.Value!.Entries
            .SelectMany(item => item.Capabilities.Select(capability =>
                new AdditionCapabilityApproval(item.Entry.Id, capability.Definition.Id, capability.Definition.Version, capability.Declaration.Required)))
            .ToArray();
        var decision = new AdditionConsentDecision(
            prompt.Value.Entries.Select(item => item.Entry.Id).ToArray(),
            approvals,
            DateTimeOffset.UtcNow);
        var recorded = manager.RecordConsent(prompt.Value, decision);
        Assert.True(recorded.IsSuccess, recorded.Error?.ToString());
    }

    internal sealed record AdditionPackageResult(AdditionEntry Entry, string ZipPath);
}
