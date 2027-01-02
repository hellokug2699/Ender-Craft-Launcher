// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.Auth;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Core.Storage;
using Ecl.Core.Storage.Discovery;
using Ecl.Minecraft.Engine.Identity;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Launch;
using Ecl.Minecraft.Launch.Steps;
using Ecl.Minecraft.Versions;
using Ecl.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.Tests;

public sealed class DeepAuditFixesTests
{
    [Fact]
    public async Task ExternalInstanceImportService_PrismImport_PersistsMemoryJavaAndExtraJvmArgs()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-prism-import-{Guid.NewGuid():N}");
        var prismDir = Path.Combine(tempRoot, "gtnh-prism");
        var fakeJava = Path.Combine(tempRoot, "fake-java.exe");
        Directory.CreateDirectory(Path.Combine(prismDir, ".minecraft"));
        Directory.CreateDirectory(Path.Combine(prismDir, "patches"));
        File.WriteAllText(fakeJava, string.Empty);

        try
        {
            File.WriteAllText(Path.Combine(prismDir, "mmc-pack.json"), """
            {
              "formatVersion": 1,
              "components": [
                { "uid": "net.minecraft", "version": "1.7.10" },
                { "uid": "net.minecraftforge", "version": "10.13.4.1614" }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(prismDir, "instance.cfg"), $"""
            name=GTNH Test
            OverrideMemory=true
            MaxMemAlloc=8192
            OverrideJavaLocation=true
            JavaPath={fakeJava}
            OverrideJavaArgs=true
            JvmArgs=-XX:+UseG1GC -Dsome.flag=1
            """);

            using var env = new TestEnvironment();
            await using var provider = env.CreateServices();
            var settings = provider.GetRequiredService<ISettingsService>();
            var paths = provider.GetRequiredService<IAppPaths>();
            var store = provider.GetRequiredService<IInstanceStore>();
            var identity = provider.GetRequiredService<InstanceIdentityService>();
            var gate = provider.GetRequiredService<IInstanceWriteGate>();
            var discovery = provider.GetRequiredService<IInstanceDiscoveryService>();

            var importer = new ExternalInstanceImportService(
                discovery,
                store,
                identity,
                gate,
                paths,
                NullLogger<ExternalInstanceImportService>.Instance,
                settings);

            var imported = await importer.ImportPrismDirectoryAsync(prismDir);
            Assert.True(imported.IsSuccess, imported.Error?.Message);
            var id = imported.Value!.Id;

            Assert.Equal("8192", settings.GetRawString("instance.java.memoryMb", id));
            Assert.Equal(fakeJava, settings.GetRawString("instance.java.executablePath", id));
            Assert.Equal("-XX:+UseG1GC -Dsome.flag=1", settings.GetRawString("instance.java.extraArguments", id));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ResolveVersionStep_PrismInstance_InjectsInstanceCfgExtraJvmArgsWhenUserArgsEmpty()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-prism-resolve-{Guid.NewGuid():N}");
        var prismDir = Path.Combine(tempRoot, "prism-inst");
        Directory.CreateDirectory(Path.Combine(prismDir, ".minecraft"));
        Directory.CreateDirectory(Path.Combine(prismDir, "patches"));
        try
        {
            File.WriteAllText(Path.Combine(prismDir, "mmc-pack.json"), """
            {
              "formatVersion": 1,
              "components": [
                { "uid": "net.minecraft", "version": "1.20.1" }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(prismDir, "instance.cfg"), """
            name=PrismArgsTest
            OverrideJavaArgs=true
            JvmArgs=-XX:+UseG1GC -Dprism.custom=true
            """);

            using var env = new TestEnvironment();
            await using var provider = env.CreateServices();
            var settings = provider.GetRequiredService<ISettingsService>();
            var paths = provider.GetRequiredService<IAppPaths>();
            var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
            var resolver = provider.GetRequiredService<IVersionResolver>();
            var step = new ResolveVersionStep(resolver, localizer);

            var instance = new GameInstance
            {
                Id = "prism-resolve-test",
                Name = "PrismArgsTest",
                GameVersion = "1.20.1",
                VersionId = "1.20.1",
                PrismInstanceRoot = prismDir,
                GameDirectory = Path.Combine(prismDir, ".minecraft"),
            };

            var ctx = new LaunchContext
            {
                Instance = instance,
                Account = new Account { Id = "offline", Name = "Tester", Type = AccountType.Offline, Uuid = OfflineUuid.Create("Tester") },
                Paths = paths,
                Settings = settings,
                DryRun = true,
            };

            var result = await step.ExecuteAsync(ctx);
            Assert.Equal(LaunchStepStatus.Success, result.Status);
            Assert.Contains("-Dprism.custom=true", ctx.ExtraPrismJvmArguments, StringComparer.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task InstanceService_UpdateLaunchHooksAsync_PersistsAndNotifiesInstanceUpdated()
    {
        using var env = new TestEnvironment();
        await using var provider = env.CreateServices();
        var instances = provider.GetRequiredService<IInstanceService>();

        var created = await instances.CreateAsync("HooksTest", "1.21.1", "vanilla");
        Assert.True(created.IsSuccess, created.Error?.Message);
        var instanceId = created.Value!.Id;

        string? notifiedId = null;
        void Handler(object? _, string id) => notifiedId = id;
        InstanceChangeEvents.InstanceUpdated += Handler;
        try
        {
            var envVars = new Dictionary<string, string> { ["MESA_GL_VERSION_OVERRIDE"] = "4.6" };
            var updated = await instances.UpdateLaunchHooksAsync(
                instanceId,
                "echo pre",
                "echo post",
                envVars);

            Assert.True(updated.IsSuccess, updated.Error?.Message);
            Assert.Equal("echo pre", updated.Value!.PreLaunchCommand);
            Assert.Equal("echo post", updated.Value.PostExitCommand);
            Assert.Equal("4.6", updated.Value.CustomEnvironmentVariables?["MESA_GL_VERSION_OVERRIDE"]);
            Assert.Equal(instanceId, notifiedId);

            var reloaded = await instances.GetAsync(instanceId);
            Assert.NotNull(reloaded);
            Assert.Equal("echo pre", reloaded!.PreLaunchCommand);
            Assert.Equal("echo post", reloaded.PostExitCommand);
            Assert.Equal("4.6", reloaded.CustomEnvironmentVariables?["MESA_GL_VERSION_OVERRIDE"]);
        }
        finally
        {
            InstanceChangeEvents.InstanceUpdated -= Handler;
        }
    }

    [Fact]
    public async Task LaunchService_ForwardsQuickPlayTargetIntoLaunchContext()
    {
        using var env = new TestEnvironment();
        await using var provider = env.CreateServices();
        var instances = provider.GetRequiredService<IInstanceService>();
        var accounts = provider.GetRequiredService<IAccountService>();
        var settings = provider.GetRequiredService<ISettingsService>();
        var paths = provider.GetRequiredService<IAppPaths>();
        var sessions = provider.GetRequiredService<IGameSessionService>();
        var status = provider.GetRequiredService<ILaunchStatusStore>();
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

        var created = await instances.CreateAsync("QuickPlayTest", "1.21.1", "vanilla");
        Assert.True(created.IsSuccess, created.Error?.Message);

        var captureStep = new CapturingLaunchStep();
        var service = new LaunchService(
            instances,
            accounts,
            settings,
            paths,
            [captureStep],
            status,
            sessions,
            localizer,
            NullLogger<LaunchService>.Instance);

        var target = new QuickPlayTarget(QuickPlayKind.Singleplayer, "MyWorld");
        var report = await service.LaunchAsync(
            created.Value!.Id,
            dryRun: true,
            acceptJavaRisk: false,
            acceptSecurityRisk: false,
            quickPlay: target);

        Assert.True(report.Success);
        Assert.Equal(target, captureStep.CapturedQuickPlay);
    }

    private sealed class CapturingLaunchStep : ILaunchStep
    {
        public QuickPlayTarget? CapturedQuickPlay { get; private set; }

        public string Id => "capture";

        public int Order => 10;

        public Task<LaunchStepResult> ExecuteAsync(LaunchContext context, CancellationToken cancellationToken = default)
        {
            CapturedQuickPlay = context.QuickPlay;
            return Task.FromResult(new LaunchStepResult(Id, LaunchStepStatus.Success, "ok"));
        }
    }
}
