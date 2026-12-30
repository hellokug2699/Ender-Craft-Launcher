// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;
using Ecl.Deployment;

namespace Ecl.Tests.Additions;

/// <summary>隔离模块（诊断引擎/性能监控）集成测试的临时安装环境；不触碰真实用户目录。</summary>
internal sealed class ModuleAdditionFixture : IDisposable
{
    public ModuleAdditionFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "ecl-addition-module-tests", Guid.NewGuid().ToString("N"));
        PackageDirectory = Path.Combine(Root, "packages");
        AdditionsRoot = Path.Combine(Root, "additions");
        Directory.CreateDirectory(PackageDirectory);
        StateStore = new AdditionStateStore(Path.Combine(AdditionsRoot, "installed.json"));
        Manager = new AdditionCapabilityManager(new AdditionGrantStore(Path.Combine(AdditionsRoot, "grants.json")));
        Installer = new AdditionInstaller(new LocalAdditionPackageProvider(PackageDirectory), StateStore, AdditionsRoot);
    }

    public string Root { get; }

    public string PackageDirectory { get; }

    public string AdditionsRoot { get; }

    public AdditionStateStore StateStore { get; }

    public AdditionCapabilityManager Manager { get; }

    public AdditionInstaller Installer { get; }

    public async Task<(AdditionRuntime Runtime, InstalledAddition Installed)> InstallGrantAndActivateAsync(
        string id,
        string version,
        string assemblyPath,
        IReadOnlyList<AdditionCapabilityDeclaration> capabilities,
        AdditionRuntimeGateways? gateways = null)
    {
        var package = AdditionsTestData.CreatePackage(
            PackageDirectory,
            id,
            version,
            capabilities: capabilities,
            entryAssemblyPath: assemblyPath);
        var installed = await Installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions");
        if (!installed.IsSuccess)
        {
            throw new InvalidOperationException(installed.Error?.ToString());
        }

        var record = StateStore.Load().Document.Additions.Single(item => item.Id.Value == id);
        AdditionsTestData.GrantAll(Manager, package.Entry, record, "ecl-additions");
        var runtime = new AdditionRuntime(
            StateStore,
            AdditionsRoot,
            ReleaseVersion.Parse("1.0.0"),
            capabilityManager: Manager,
            gateways: gateways);
        var activated = await runtime.ActivateAsync(record.Id);
        if (!activated.IsSuccess)
        {
            await runtime.DisposeAsync();
            throw new InvalidOperationException(activated.Error?.ToString());
        }

        return (runtime, record);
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
