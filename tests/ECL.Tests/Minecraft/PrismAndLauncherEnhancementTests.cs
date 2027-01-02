// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text;
using Ecl.Auth;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Diagnostics;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Launch;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Versions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecl.Tests.Minecraft;

public sealed class PrismAndLauncherEnhancementTests
{
    [Fact]
    public void PrismInstanceParserParsesGtnhLwjgl3ifyPatchesLocalLibsAndJava17To25()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-prism-gtnh-{Guid.NewGuid():N}");
        var patchesDir = Path.Combine(tempRoot, "patches");
        var libsDir = Path.Combine(tempRoot, "libraries");
        var gameDir = Path.Combine(tempRoot, ".minecraft");
        Directory.CreateDirectory(patchesDir);
        Directory.CreateDirectory(libsDir);
        Directory.CreateDirectory(gameDir);

        try
        {
            File.WriteAllText(Path.Combine(tempRoot, "gtnh_icon.png"), "png-stub");
            var localPatchJar = Path.Combine(libsDir, "lwjgl3ify-2.1.16-forgePatches.jar");
            File.WriteAllText(localPatchJar, "jar-stub");

            File.WriteAllText(Path.Combine(tempRoot, "instance.cfg"), """
                [General]
                name=GT_New_Horizons_2.8.4_Java_17-25
                iconKey=gtnh_icon
                totalTimePlayed=37572
                lastLaunchTime=1794028383990
                """);

            File.WriteAllText(Path.Combine(tempRoot, "mmc-pack.json"), """
                {
                  "formatVersion": 1,
                  "components": [
                    { "uid": "org.lwjgl3", "version": "3.3.3" },
                    { "uid": "net.minecraft", "version": "1.7.10" },
                    { "uid": "me.eigenraven.lwjgl3ify.forgepatches", "version": "2.1.16" },
                    { "uid": "net.minecraftforge", "version": "10.13.4.1614" },
                    { "uid": "me.eigenraven.lwjgl3ify.launchargs", "version": "2.1.16" }
                  ]
                }
                """);

            File.WriteAllText(Path.Combine(patchesDir, "net.minecraft.json"), """
                {
                  "formatVersion": 1,
                  "uid": "net.minecraft",
                  "version": "1.7.10",
                  "order": -2,
                  "compatibleJavaMajors": [17, 21, 23, 24, 25],
                  "minecraftArguments": "--username ${auth_player_name} --userProperties {}"
                }
                """);

            File.WriteAllText(Path.Combine(patchesDir, "me.eigenraven.lwjgl3ify.forgepatches.json"), """
                {
                  "formatVersion": 1,
                  "uid": "me.eigenraven.lwjgl3ify.forgepatches",
                  "version": "2.1.16",
                  "order": 3,
                  "+jvmArgs": [
                    "-Djava.system.class.loader=com.gtnewhorizons.retrofuturabootstrap.RfbSystemClassLoader",
                    "--add-opens", "java.base/java.lang=ALL-UNNAMED"
                  ],
                  "libraries": [
                    { "name": "com.github.GTNewHorizons:lwjgl3ify:2.1.16:forgePatches", "MMC-hint": "local" }
                  ]
                }
                """);

            File.WriteAllText(Path.Combine(patchesDir, "net.minecraftforge.json"), """
                {
                  "formatVersion": 1,
                  "uid": "net.minecraftforge",
                  "version": "10.13.4.1614",
                  "order": 5,
                  "+tweakers": ["cpw.mods.fml.common.launcher.FMLTweaker"]
                }
                """);

            File.WriteAllText(Path.Combine(patchesDir, "me.eigenraven.lwjgl3ify.launchargs.json"), """
                {
                  "formatVersion": 1,
                  "uid": "me.eigenraven.lwjgl3ify.launchargs",
                  "version": "2.1.16",
                  "order": 100,
                  "mainClass": "com.gtnewhorizons.retrofuturabootstrap.Main"
                }
                """);

            Assert.True(PrismInstanceParser.IsPrismInstanceDirectory(tempRoot));
            var parsed = PrismInstanceParser.TryParseDirectory(tempRoot);
            Assert.True(parsed.IsSuccess, parsed.Error?.Message);

            var info = parsed.Value!;
            Assert.Equal("GT_New_Horizons_2.8.4_Java_17-25", info.DisplayName);
            Assert.Equal("1.7.10", info.GameVersion);
            Assert.Equal("forge", info.Loader);
            Assert.Equal("10.13.4.1614", info.LoaderVersion);
            Assert.True(info.UsesLwjgl3ify);
            Assert.Equal([17, 21, 23, 24, 25], info.CompatibleJavaMajors);
            Assert.Equal(37572, info.TotalPlayTimeSeconds);
            Assert.Equal(gameDir, info.GameDirectory);
            Assert.Equal(Path.Combine(tempRoot, "gtnh_icon.png"), info.IconPath);
            Assert.Contains(localPatchJar, info.LocalLibraryPaths);
            Assert.Contains("-Djava.system.class.loader=com.gtnewhorizons.retrofuturabootstrap.RfbSystemClassLoader", info.ExtraPatchJvmArgs);
            Assert.Contains("cpw.mods.fml.common.launcher.FMLTweaker", info.Tweakers);
            Assert.Equal("com.gtnewhorizons.retrofuturabootstrap.Main", info.ResolvedVersion.MainClass);

            // Java 聚合要求必须识别 LWJGL3ify 声明的 Java 17–25，而不是按 MC 1.7.10 锁死 Java 8。
            var gtnhInstance = new GameInstance
            {
                Id = "gtnh-284",
                Name = info.DisplayName,
                GameVersion = info.GameVersion,
                VersionId = info.GameVersion,
                Loader = info.Loader,
                LoaderVersion = info.LoaderVersion,
                GameDirectory = info.GameDirectory,
                PrismInstanceRoot = tempRoot,
            };
            var javaReq = JavaRequirementAggregation.Resolve(gtnhInstance, version: null);
            Assert.Equal(17, javaReq.MinimumMajor);
            Assert.Equal(25, javaReq.MaximumMajor);
            Assert.Empty(javaReq.Conflicts);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void CommandLineBuilderPrependsPrismLocalLibsAndSupportsModernAndLegacyQuickPlay()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices();
        var paths = provider.GetRequiredService<IAppPaths>();
        var settings = provider.GetRequiredService<ISettingsService>();
        var account = new Account
        {
            Id = "acc-1",
            Type = AccountType.Offline,
            Name = "Steve",
            Uuid = OfflineUuid.Create("Steve"),
        };

        // 1. MC 1.21.1 使用 --quickPlayMultiplayer
        var modernContext = new LaunchContext
        {
            Instance = new GameInstance
            {
                Id = "modern-1",
                Name = "Modern",
                GameVersion = "1.21.1",
                VersionId = "1.21.1",
                CustomWindowTitle = "ECL Modern",
            },
            Account = account,
            Paths = paths,
            Settings = settings,
            DryRun = true,
            Version = new MinecraftVersion { Id = "1.21.1", MainClass = "net.minecraft.client.main.Main" },
            QuickPlay = new QuickPlayTarget(QuickPlayKind.Multiplayer, "play.example.net:25565"),
        };
        modernContext.ExtraClasspathEntries.Add("early-patch.jar");
        modernContext.ExtraPrismJvmArguments.Add("--add-opens");
        modernContext.ExtraPrismJvmArguments.Add("java.base/java.lang=ALL-UNNAMED");
        modernContext.ExtraTweakers.Add("cpw.mods.fml.common.launcher.FMLTweaker");

        var modernCmd = CommandLineBuilder.Build(modernContext);
        Assert.Contains("-DECL.windowTitle=ECL Modern", modernCmd.Arguments);
        Assert.Contains("--add-opens", modernCmd.Arguments);
        Assert.Contains("--tweakClass", modernCmd.Arguments);
        Assert.Contains("--quickPlayMultiplayer", modernCmd.Arguments);
        Assert.Contains("play.example.net:25565", modernCmd.Arguments);
        var cpIdx = modernCmd.Arguments.ToList().IndexOf("-cp");
        Assert.True(cpIdx >= 0);
        Assert.StartsWith("early-patch.jar", modernCmd.Arguments[cpIdx + 1], StringComparison.OrdinalIgnoreCase);

        // 2. MC 1.12.2 使用传统 --server / --port
        var legacyArgs = new List<string>();
        CommandLineBuilder.AppendQuickPlayArguments(
            legacyArgs,
            new QuickPlayTarget(QuickPlayKind.Multiplayer, "legacy.example.net:25577"),
            "1.12.2");
        Assert.Equal(["--server", "legacy.example.net", "--port", "25577"], legacyArgs);
    }

    [Fact]
    public void ModBisectSessionPinpointsCulpritInLogarithmicSteps()
    {
        var mods = Enumerable.Range(1, 16).Select(i => $"mod-{i:00}.jar").ToArray();
        const string culprit = "mod-11.jar";

        var session = ModBisectSession.Start(mods);
        var rounds = 0;
        while (!session.IsResolved)
        {
            rounds++;
            var active = session.GetFilesToEnableForCurrentStep();
            var crashes = active.Contains(culprit, StringComparer.OrdinalIgnoreCase);
            _ = crashes ? session.ReportStillCrashes() : session.ReportNormal();
            Assert.True(rounds <= 5);
        }

        Assert.Equal(4, rounds);
        Assert.Equal(culprit, session.Snapshot.CulpritMod);
        Assert.Equal(16, session.Snapshot.OriginalEnabledMods.Count);
    }

    [Fact]
    public void CrashAutoDiagnosisDetectsOomJavaVersionMissingModMixinAndGraphicsCrashes()
    {
        var oom = CrashAutoDiagnosis.Analyze(1, "java.lang.OutOfMemoryError: Java heap space", currentMemoryMb: 4096);
        Assert.Equal("memory", oom.Category);
        Assert.Contains(oom.Suggestions, s => s.Kind == CrashFixActionKind.IncreaseMemory);

        var java = CrashAutoDiagnosis.Analyze(1, "java.lang.UnsupportedClassVersionError: compiled by class file version 65.0");
        Assert.Equal("java", java.Category);
        Assert.Contains("Java 21", java.Headline);
        Assert.Contains(java.Suggestions, s => s.Kind == CrashFixActionKind.SwitchJava && s.TargetValue == "21");

        var dep = CrashAutoDiagnosis.Analyze(1, "net.minecraftforge.fml.common.MissingModsException: Mod demo requires 'geckolib'");
        Assert.Equal("dependency", dep.Category);
        Assert.Contains("geckolib", dep.Headline);

        var mixin = CrashAutoDiagnosis.Analyze(1, "org.spongepowered.asm.mixin.transformer.throwables.MixinTransformerError from mod sodium");
        Assert.Equal("mixin", mixin.Category);
        Assert.Contains(mixin.Suggestions, s => s.Kind == CrashFixActionKind.OpenModsBisect);

        var gpu = CrashAutoDiagnosis.Analyze(-1073741819, "EXCEPTION_ACCESS_VIOLATION in nvoglv64.dll");
        Assert.Equal("graphics", gpu.Category);
        Assert.Contains(gpu.Suggestions, s => s.Kind == CrashFixActionKind.CheckGraphicsDriver);
    }

    [Fact]
    public void MemoryAllocationPolicyRecommendsSmartRamClampedToAvailablePhysicalMemory()
    {
        var heavyHighRam = MemoryAllocationPolicy.RecommendForModCount(modCount: 520, availablePhysicalMb: 32768);
        Assert.Equal(12288, heavyHighRam.RecommendedMb);

        var heavyLowRam = MemoryAllocationPolicy.RecommendForModCount(modCount: 520, availablePhysicalMb: 8192);
        Assert.Equal(6144, heavyLowRam.RecommendedMb);
    }

    [Fact]
    public void ModpackInPlaceUpdaterPreservesUserModsAndSavesWhileUpdatingManagedOverrides()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-pack-update-{Guid.NewGuid():N}");
        var gameDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(Path.Combine(gameDir, "mods"));
        Directory.CreateDirectory(Path.Combine(gameDir, "saves", "world1"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "mods", "old-pack-mod.jar"), "old");
            File.WriteAllText(Path.Combine(gameDir, "mods", "user-extra.jar"), "user");
            File.WriteAllText(Path.Combine(gameDir, "saves", "world1", "level.dat"), "save-data");
            File.WriteAllText(
                Path.Combine(gameDir, ModpackInPlaceUpdater.ManagedManifestFileName),
                """{"managedMods":["old-pack-mod.jar"]}""");

            var packPath = Path.Combine(tempRoot, "pack-v2.mrpack");
            using (var archive = ZipFile.Open(packPath, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("modrinth.index.json").Open(), new UTF8Encoding(false)))
                {
                    writer.Write("""
                        {
                          "formatVersion": 1,
                          "game": "minecraft",
                          "versionId": "2.0.0",
                          "name": "Demo Pack",
                          "dependencies": { "minecraft": "1.21.1", "fabric-loader": "0.16.0" },
                          "files": [
                            { "path": "mods/new-pack-mod.jar", "hashes": { "sha1": "0000000000000000000000000000000000000000" }, "fileSize": 10, "downloads": [] }
                          ]
                        }
                        """);
                }

                using (var cfgWriter = new StreamWriter(archive.CreateEntry("overrides/config/pack.toml").Open(), new UTF8Encoding(false)))
                {
                    cfgWriter.Write("version = 2");
                }

                using (var saveWriter = new StreamWriter(archive.CreateEntry("overrides/saves/world1/level.dat").Open(), new UTF8Encoding(false)))
                {
                    saveWriter.Write("should-never-overwrite-saves");
                }
            }

            var planResult = ModpackInPlaceUpdater.BuildPlan(gameDir, packPath);
            Assert.True(planResult.IsSuccess, planResult.Error?.Message);
            var plan = planResult.Value!;
            Assert.Equal(["new-pack-mod.jar"], plan.AddedManagedFiles);
            Assert.Equal(["old-pack-mod.jar"], plan.RemovedManagedFiles);
            Assert.Equal(["user-extra.jar"], plan.PreservedUserMods);

            var applied = ModpackInPlaceUpdater.ApplyOverridesAndRecordManifest(gameDir, packPath, plan);
            Assert.True(applied.IsSuccess, applied.Error?.Message);
            Assert.False(File.Exists(Path.Combine(gameDir, "mods", "old-pack-mod.jar")));
            Assert.True(File.Exists(Path.Combine(gameDir, "mods", "user-extra.jar")));
            Assert.Equal("version = 2", File.ReadAllText(Path.Combine(gameDir, "config", "pack.toml")));
            Assert.Equal("save-data", File.ReadAllText(Path.Combine(gameDir, "saves", "world1", "level.dat")));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
