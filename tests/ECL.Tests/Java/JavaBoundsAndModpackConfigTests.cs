// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text;
using Ecl.Configuration.Settings;
using Ecl.Java;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Versions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecl.Tests.Java;

public sealed class JavaBoundsAndModpackConfigTests
{
    [Fact]
    public void Minecraft1122Forge_LocksToJava8AndRejectsJava17()
    {
        var instance = MakeInstance("sevtech-ages", "1.12.2", LoaderKinds.Forge);
        var version = new MinecraftVersion
        {
            Id = "1.12.2-forge-14.23.5.2860",
            MainClass = "net.minecraft.launchwrapper.Launch",
            JavaVersion = new VersionJavaRequirement { MajorVersion = 8, Component = "jre-legacy" },
        };

        var effective = JavaRequirementAggregation.Resolve(instance, version);

        Assert.Equal(8, effective.MinimumMajor);
        Assert.Equal(8, effective.MaximumMajor);
        Assert.Equal(8, effective.PreferredMajor);
        Assert.False(effective.HasConflicts);

        var java8 = MakeRuntime("1.8.0_422", "java8");
        var java17 = MakeRuntime("17.0.12", "java17");

        Assert.Equal(JavaCompatibilityStatus.Compatible, effective.EvaluateStatus(java8));
        Assert.Equal(JavaCompatibilityStatus.TooNew, effective.EvaluateStatus(java17));

        // 即使只有 Java 17 存在，规划器也绝不能把它误判为兼容运行时。
        var blockedDecision = JavaSelectionPlanner.Select([java17], effective, explicitRuntime: null, configuredPriorityCount: 0);
        Assert.Equal(JavaSelectionFailure.NoCompatibleCandidate, blockedDecision.Failure);
        Assert.Null(blockedDecision.Runtime);

        // 同时装有 Java 8 和 Java 17 时，自动选择 Java 8。
        var okDecision = JavaSelectionPlanner.Select([java17, java8], effective, explicitRuntime: null, configuredPriorityCount: 0);
        Assert.False(okDecision.IsBlocked);
        Assert.Equal(java8.ExecutablePath, okDecision.Runtime?.ExecutablePath);
    }

    [Fact]
    public void Minecraft1122Cleanroom_AllowsJava21To25AndRespectsCompactObjectHeadersFlag()
    {
        var instance = MakeInstance("greedycraft2", "1.12.2", LoaderKinds.Cleanroom);
        var version = new MinecraftVersion
        {
            Id = "1.12.2-cleanroom",
            MainClass = "com.cleanroommc.boot.Main",
            JavaVersion = new VersionJavaRequirement { MajorVersion = 21 },
        };

        var defaultReq = JavaRequirementAggregation.Resolve(instance, version);
        Assert.Equal(21, defaultReq.MinimumMajor);
        Assert.Equal(25, defaultReq.MaximumMajor);
        Assert.Equal(21, defaultReq.PreferredMajor);

        var java8 = MakeRuntime("1.8.0_422", "java8");
        var java21 = MakeRuntime("21.0.5", "java21");
        var java25 = MakeRuntime("25.0.1", "java25");

        Assert.Equal(JavaCompatibilityStatus.TooOld, defaultReq.EvaluateStatus(java8));
        Assert.Equal(JavaCompatibilityStatus.Compatible, defaultReq.EvaluateStatus(java21));
        Assert.Equal(JavaCompatibilityStatus.Compatible, defaultReq.EvaluateStatus(java25));

        // 当实例附带 -XX:+UseCompactObjectHeaders 时，自动将下限收紧到 Java 24+ 并优先 Java 25。
        var compactReq = JavaRequirementAggregation.Resolve(
            instance,
            version,
            extraJvmArguments: "-XX:+UseG1GC -XX:+UseCompactObjectHeaders");
        Assert.Equal(24, compactReq.MinimumMajor);
        Assert.Equal(25, compactReq.MaximumMajor);
        Assert.Equal(25, compactReq.PreferredMajor);
        Assert.Equal(JavaCompatibilityStatus.TooOld, compactReq.EvaluateStatus(java21));
        Assert.Equal(JavaCompatibilityStatus.Compatible, compactReq.EvaluateStatus(java25));
    }

    [Fact]
    public void Minecraft1165ForgeAnd1201Forge_EnforceClosedUpperBounds()
    {
        var forge1165 = JavaRequirementAggregation.Resolve(
            MakeInstance("mc1165", "1.16.5", LoaderKinds.Forge),
            new MinecraftVersion { Id = "1.16.5", JavaVersion = new VersionJavaRequirement { MajorVersion = 8 } });
        Assert.Equal(8, forge1165.MinimumMajor);
        Assert.Equal(11, forge1165.MaximumMajor);
        Assert.Equal(8, forge1165.PreferredMajor);
        Assert.Equal(JavaCompatibilityStatus.TooNew, forge1165.EvaluateStatus(MakeRuntime("17.0.12", "java17")));

        var forge1201 = JavaRequirementAggregation.Resolve(
            MakeInstance("mc1201", "1.20.1", LoaderKinds.Forge),
            new MinecraftVersion { Id = "1.20.1", JavaVersion = new VersionJavaRequirement { MajorVersion = 17 } });
        Assert.Equal(17, forge1201.MinimumMajor);
        Assert.Equal(21, forge1201.MaximumMajor);
        Assert.Equal(17, forge1201.PreferredMajor);
        Assert.Equal(JavaCompatibilityStatus.Compatible, forge1201.EvaluateStatus(MakeRuntime("21.0.5", "java21")));
        Assert.Equal(JavaCompatibilityStatus.TooNew, forge1201.EvaluateStatus(MakeRuntime("25.0.1", "java25")));
    }

    [Fact]
    public void Minecraft1211Fabric_PrefersJava21OverJava25DuringAutoDiscovery()
    {
        var effective = JavaRequirementAggregation.Resolve(
            MakeInstance("mc1211", "1.21.1", LoaderKinds.Fabric),
            new MinecraftVersion { Id = "1.21.1", JavaVersion = new VersionJavaRequirement { MajorVersion = 21 } });

        Assert.Equal(21, effective.MinimumMajor);
        Assert.Null(effective.MaximumMajor);
        Assert.Equal(21, effective.PreferredMajor);

        var java21 = MakeRuntime("21.0.6", "java21");
        var java25 = MakeRuntime("25.0.1", "java25");

        // 自动发现模式下即使 Java 25 排在前面，也优先匹配推荐的 Java 21 LTS。
        var decision = JavaSelectionPlanner.Select([java25, java21], effective, explicitRuntime: null, configuredPriorityCount: 0);
        Assert.False(decision.IsBlocked);
        Assert.Equal(java21.ExecutablePath, decision.Runtime?.ExecutablePath);
    }

    [Fact]
    public async Task ModpackEmbeddedConfig_ParsesHmclGreedyCraftStyleArchiveSafelyAndSuggestsCleanroom()
    {
        var tempZip = Path.Combine(Path.GetTempPath(), $"ecl-greedy-test-{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "manifest.json", """
                {
                  "minecraft": {
                    "version": "1.12.2",
                    "modLoaders": [ { "id": "forge-14.23.5.2860", "primary": true } ]
                  },
                  "name": "GreedyTestPack",
                  "version": "2.8.6",
                  "files": []
                }
                """);

                WriteZipEntry(zip, "overrides/hmclversion.cfg", """
                {
                  "maxMemory": 10240,
                  "autoMemory": false,
                  "noJVMArgs": true,
                  "width": 1280,
                  "height": 720,
                  "javaArgs": "-javaagent:cleanroom-turbo.jar -XX:+UseG1GC -XX:+UseCompactObjectHeaders -XX:MaxGCPauseMillis=30",
                  "minecraftArgs": "--quickPlaySingleplayer world",
                  "precalledCommand": "calc.exe"
                }
                """);

                WriteZipEntry(zip, "overrides/cleanroom-turbo.jar", "PK");
            }

            var read = ModpackArchiveInspector.Read(tempZip);
            Assert.True(read.IsSuccess, read.Error?.Message);
            var embedded = read.Value!.EmbeddedConfig;
            Assert.NotNull(embedded);

            Assert.Equal(10240, embedded!.MaxMemoryMb);
            Assert.True(embedded.DisableLauncherJvmPresets);
            Assert.Equal(1280, embedded.WindowWidth);
            Assert.Equal(720, embedded.WindowHeight);
            Assert.Equal("--quickPlaySingleplayer world", embedded.MinecraftArguments);

            // -javaagent 与 precalledCommand 必须严格与安全 JVM 参数分离
            Assert.DoesNotContain("-javaagent:", embedded.SafeJvmArguments, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("-XX:+UseG1GC", embedded.SafeJvmArguments, StringComparison.Ordinal);
            Assert.Contains("-XX:+UseCompactObjectHeaders", embedded.SafeJvmArguments, StringComparison.Ordinal);

            var agent = Assert.Single(embedded.JavaAgents);
            Assert.Equal("-javaagent:cleanroom-turbo.jar", agent.RawArgument);
            Assert.Equal("cleanroom-turbo.jar", agent.AgentPath);
            Assert.True(agent.ExistsInArchiveOverrides);

            Assert.True(embedded.HasRiskyCommands);
            Assert.Equal("calc.exe", embedded.PreLaunchCommand);

            // 自动识别 Java 24+ 参数及 1.12.2 Cleanroom 一键切换建议
            Assert.Equal(24, embedded.JvmCompatibility.MinimumJavaMajor);
            Assert.True(embedded.SuggestCleanroomSwitch);
            Assert.False(string.IsNullOrWhiteSpace(embedded.CleanroomSuggestionReason));

            // 默认不包含 agent；显式授权才包含；按 Java 21 剥离时自动移除 CompactObjectHeaders
            var safeOnly = embedded.BuildEffectiveJvmArguments(includeJavaAgents: false);
            Assert.DoesNotContain("-javaagent:", safeOnly, StringComparison.OrdinalIgnoreCase);
            var withAgent = embedded.BuildEffectiveJvmArguments(includeJavaAgents: true);
            Assert.Contains("-javaagent:cleanroom-turbo.jar", withAgent, StringComparison.Ordinal);
            var strippedFor21 = embedded.BuildEffectiveJvmArguments(includeJavaAgents: false, targetJavaMajor: 21);
            Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", strippedFor21, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("-XX:+UseG1GC", strippedFor21, StringComparison.Ordinal);

            // 验证 ModpackEmbeddedConfigApplier 正确落盘到实例作用域设置
            using var environment = new TestEnvironment();
            await using var provider = environment.CreateServices();
            var settings = provider.GetRequiredService<ISettingsService>();
            ModpackEmbeddedConfigApplier.Apply(settings, "inst-1", embedded, importSafeSettings: true, approveJavaAgents: false);

            Assert.Equal(10240, settings.Get<int?>("instance.java.memoryMb", "inst-1"));
            Assert.Equal("default", settings.Get<string?>("instance.java.jvmPreset", "inst-1"));
            Assert.Equal("--quickPlaySingleplayer world", settings.Get<string?>("instance.game.extraArguments", "inst-1"));
            var savedArgs = settings.Get<string?>("instance.java.extraArguments", "inst-1");
            Assert.NotNull(savedArgs);
            Assert.Contains("-XX:+UseG1GC", savedArgs!, StringComparison.Ordinal);
            Assert.DoesNotContain("-javaagent:", savedArgs!, StringComparison.OrdinalIgnoreCase);

            // 若用户显式勾选授权 Java Agent，再应用后包含 agent
            ModpackEmbeddedConfigApplier.Apply(settings, "inst-2", embedded, importSafeSettings: true, approveJavaAgents: true);
            var savedWithAgent = settings.Get<string?>("instance.java.extraArguments", "inst-2");
            Assert.Contains("-javaagent:cleanroom-turbo.jar", savedWithAgent!, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    [Fact]
    public void ModpackEmbeddedConfig_ParsesMcbbsAndPclConfigs()
    {
        var mcbbsZip = Path.Combine(Path.GetTempPath(), $"ecl-mcbbs-test-{Guid.NewGuid():N}.zip");
        var pclZip = Path.Combine(Path.GetTempPath(), $"ecl-pcl-test-{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(mcbbsZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "manifest.json", """
                {
                  "minecraft": { "version": "1.20.1", "modLoaders": [ { "id": "forge-47.3.0", "primary": true } ] },
                  "name": "McbbsPack",
                  "version": "1.0",
                  "files": []
                }
                """);
                WriteZipEntry(zip, "mcbbs.packmeta", """
                {
                  "launchInfo": {
                    "minMemory": 6144,
                    "javaArgument": ["-XX:+UseG1GC", "-XX:MaxGCPauseMillis=50"],
                    "launchArgument": ["--demo"]
                  }
                }
                """);
            }

            var mcbbsRead = ModpackArchiveInspector.Read(mcbbsZip);
            Assert.True(mcbbsRead.IsSuccess);
            Assert.Equal(6144, mcbbsRead.Value!.EmbeddedConfig?.MaxMemoryMb);
            Assert.Contains("-XX:+UseG1GC", mcbbsRead.Value.EmbeddedConfig?.SafeJvmArguments ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal("--demo", mcbbsRead.Value.EmbeddedConfig?.MinecraftArguments);
            Assert.False(mcbbsRead.Value.EmbeddedConfig?.SuggestCleanroomSwitch);

            using (var zip = ZipFile.Open(pclZip, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "manifest.json", """
                {
                  "minecraft": { "version": "1.21.1", "modLoaders": [ { "id": "neoforge-21.1.72", "primary": true } ] },
                  "name": "PclPack",
                  "version": "1.0",
                  "files": []
                }
                """);
                WriteZipEntry(zip, "overrides/PCL/Setup.ini", """
                VersionAdvanceJvm:-XX:+UseZGC -XX:+ZGenerational
                VersionAdvanceGame:--width 1600
                VersionRamCustom:8192
                """);
            }

            var pclRead = ModpackArchiveInspector.Read(pclZip);
            Assert.True(pclRead.IsSuccess);
            Assert.Equal(8192, pclRead.Value!.EmbeddedConfig?.MaxMemoryMb);
            Assert.Equal(21, pclRead.Value.EmbeddedConfig?.JvmCompatibility.MinimumJavaMajor);
            Assert.True(pclRead.Value.EmbeddedConfig?.DisableLauncherJvmPresets);
            Assert.Equal("--width 1600", pclRead.Value.EmbeddedConfig?.MinecraftArguments);
        }
        finally
        {
            if (File.Exists(mcbbsZip))
            {
                File.Delete(mcbbsZip);
            }

            if (File.Exists(pclZip))
            {
                File.Delete(pclZip);
            }
        }
    }

    private static GameInstance MakeInstance(string id, string gameVersion, string loader) =>
        new()
        {
            Id = id,
            Name = id,
            GameVersion = gameVersion,
            VersionId = gameVersion,
            Loader = loader,
            GameDirectory = Path.Combine(Path.GetTempPath(), "ecl-test-inst", id),
        };

    private static JavaRuntime MakeRuntime(string versionRaw, string label) =>
        new(
            Path.Combine(Path.GetTempPath(), $"ecl-jdk-{label}"),
            Path.Combine(Path.GetTempPath(), $"ecl-jdk-{label}", "bin", "java"),
            "TestVendor",
            "x86_64",
            JavaVersion.TryParse(versionRaw));

    private static void WriteZipEntry(ZipArchive archive, string entryPath, string content)
    {
        var entry = archive.CreateEntry(entryPath);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
