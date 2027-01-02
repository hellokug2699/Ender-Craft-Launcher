// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Text;
using Ecl.Additions;
using Ecl.Configuration.Settings;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.Diagnostics;
using Ecl.Minecraft.Mods;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecl.Tests;

public sealed class AuditIntegrationFixesTests
{
    [Fact]
    public void CrashAutoDiagnosis_DetectsJavaTooNewAndUnsupportedFlagsAndUsesActualMemory()
    {
        var launchWrapperCrash = CrashAutoDiagnosis.Analyze(
            1,
            "java.lang.ClassCastException: class jdk.internal.loader.ClassLoaders$AppClassLoader cannot be cast to class java.net.URLClassLoader");
        Assert.Equal("java", launchWrapperCrash.Category);
        Assert.Contains("Java 8", launchWrapperCrash.Headline, StringComparison.Ordinal);
        Assert.Equal("8", Assert.Single(launchWrapperCrash.Suggestions).TargetValue);

        var jaxbCrash = CrashAutoDiagnosis.Analyze(
            1,
            "java.lang.NoClassDefFoundError: javax/xml/bind/JAXBException");
        Assert.Equal("java", jaxbCrash.Category);
        Assert.Equal("8", Assert.Single(jaxbCrash.Suggestions).TargetValue);

        var compactCrash = CrashAutoDiagnosis.Analyze(
            1,
            "Unrecognized VM option 'UseCompactObjectHeaders'");
        Assert.Equal("java", compactCrash.Category);
        Assert.Equal("24", Assert.Single(compactCrash.Suggestions).TargetValue);

        var cmsCrash = CrashAutoDiagnosis.Analyze(
            1,
            "Unrecognized VM option 'UseConcMarkSweepGC'");
        Assert.Equal("java", cmsCrash.Category);
        Assert.Equal("8", Assert.Single(cmsCrash.Suggestions).TargetValue);

        var oomCrash = CrashAutoDiagnosis.Analyze(
            -1,
            "java.lang.OutOfMemoryError: Java heap space",
            currentMemoryMb: 8192);
        Assert.Equal("memory", oomCrash.Category);
        Assert.Equal("12288", Assert.Single(oomCrash.Suggestions).TargetValue);
        Assert.Contains("8192 MB", oomCrash.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModpackEmbeddedConfigApplier_RespectsMaxCompatibleJavaMajorAndStripsJpmsFlagsForJava8()
    {
        const string rawArgs = "-XX:+UseG1GC --add-opens java.base/java.lang=ALL-UNNAMED --add-exports=java.base/sun.nio.ch=ALL-UNNAMED -XX:+UseCompactObjectHeaders";

        var stripped8 = JvmArgumentCompatibilityInspector.StripIncompatibleFlagsForJavaMajor(rawArgs, targetJavaMajor: 8);
        Assert.Contains("-XX:+UseG1GC", stripped8, StringComparison.Ordinal);
        Assert.DoesNotContain("--add-opens", stripped8, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("java.base/java.lang=ALL-UNNAMED", stripped8, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--add-exports", stripped8, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", stripped8, StringComparison.OrdinalIgnoreCase);

        var kept21 = JvmArgumentCompatibilityInspector.StripIncompatibleFlagsForJavaMajor(rawArgs, targetJavaMajor: 21);
        Assert.Contains("--add-opens", kept21, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--add-exports=java.base/sun.nio.ch=ALL-UNNAMED", kept21, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", kept21, StringComparison.OrdinalIgnoreCase);

        var config = new ModpackEmbeddedConfig(
            SourceFile: "overrides/hmclversion.cfg",
            MaxMemoryMb: 6144,
            WindowWidth: null,
            WindowHeight: null,
            Fullscreen: null,
            DisableLauncherJvmPresets: true,
            SafeJvmArguments: rawArgs,
            MinecraftArguments: null,
            JavaAgents: [],
            PreLaunchCommand: null,
            PostExitCommand: null,
            WrapperCommand: null,
            JvmCompatibility: JvmArgumentCompatibilityInspector.Analyze(rawArgs),
            SuggestCleanroomSwitch: true,
            CleanroomSuggestionReason: "test");

        using var env = new TestEnvironment();
        await using var provider = env.CreateServices();
        var settings = provider.GetRequiredService<ISettingsService>();

        ModpackEmbeddedConfigApplier.Apply(settings, "forge8-inst", config, importSafeSettings: true, approveJavaAgents: false, maxCompatibleJavaMajor: 8);
        var forge8Args = settings.Get<string?>("instance.java.extraArguments", "forge8-inst") ?? string.Empty;
        Assert.Contains("-XX:+UseG1GC", forge8Args, StringComparison.Ordinal);
        Assert.DoesNotContain("--add-opens", forge8Args, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", forge8Args, StringComparison.OrdinalIgnoreCase);

        ModpackEmbeddedConfigApplier.Apply(settings, "cleanroom25-inst", config, importSafeSettings: true, approveJavaAgents: false, maxCompatibleJavaMajor: 25);
        var cleanroomArgs = settings.Get<string?>("instance.java.extraArguments", "cleanroom25-inst") ?? string.Empty;
        Assert.Contains("-XX:+UseCompactObjectHeaders", cleanroomArgs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--add-opens", cleanroomArgs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ModBisectSession_PersistsAndRestoresAcrossRestarts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ecl-bisect-persist-{Guid.NewGuid():N}");
        var stateFile = Path.Combine(tempDir, ".ecl-bisect-state.json");
        try
        {
            var session = ModBisectSession.Start(["a.jar", "b.jar", "c.jar", "d.jar", "e.jar"]);
            var beforeSnap = session.ReportStillCrashes();

            ModBisectSession.SaveToFile(stateFile, session);
            Assert.True(File.Exists(stateFile));

            var restored = ModBisectSession.TryLoadFromFile(stateFile);
            Assert.NotNull(restored);
            var afterSnap = restored!.Snapshot;

            Assert.Equal(beforeSnap.StepNumber, afterSnap.StepNumber);
            Assert.Equal(beforeSnap.Suspects, afterSnap.Suspects);
            Assert.Equal(beforeSnap.ActiveHalf, afterSnap.ActiveHalf);
            Assert.Equal(beforeSnap.DisabledHalf, afterSnap.DisabledHalf);
            Assert.Equal(beforeSnap.OriginalEnabledMods, afterSnap.OriginalEnabledMods);
            Assert.Equal(beforeSnap.CulpritMod, afterSnap.CulpritMod);

            ModBisectSession.DeleteStateFile(stateFile);
            Assert.False(File.Exists(stateFile));
            Assert.Null(ModBisectSession.TryLoadFromFile(stateFile));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ModpackInPlaceUpdater_RecordInitialManifestAndBuildPlanDetectsDiffsAndPreservesUserMods()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ecl-inplace-{Guid.NewGuid():N}");
        try
        {
            var gameDir = Path.Combine(tempDir, "instance");
            var modsDir = Path.Combine(gameDir, "mods");
            Directory.CreateDirectory(modsDir);
            var v1Zip = Path.Combine(tempDir, "pack-v1.zip");
            var v2Zip = Path.Combine(tempDir, "pack-v2.zip");

            WriteModpackZip(v1Zip, "TestPack", "1.0", ["core.jar", "old.jar"]);
            WriteModpackZip(v2Zip, "TestPack", "2.0", ["core.jar", "new.jar"]);

            File.WriteAllText(Path.Combine(modsDir, "core.jar"), "core");
            File.WriteAllText(Path.Combine(modsDir, "old.jar"), "old");
            File.WriteAllText(Path.Combine(modsDir, "my-user-mod.jar"), "user");

            var recorded = ModpackInPlaceUpdater.RecordInitialManifest(gameDir, v1Zip, "TestPack", "1.0");
            Assert.True(recorded.IsSuccess);
            Assert.Equal(2, recorded.Value);

            var planResult = ModpackInPlaceUpdater.BuildPlan(gameDir, v2Zip);
            Assert.True(planResult.IsSuccess, planResult.Error?.Message);
            var plan = planResult.Value!;

            Assert.Equal(["new.jar"], plan.AddedManagedFiles);
            Assert.Equal(["old.jar"], plan.RemovedManagedFiles);
            Assert.Equal(["my-user-mod.jar"], plan.PreservedUserMods);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HostManagedArchiveGateway_CachesRepeatedReadsAndInvalidatesOnOverwrite()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ecl-archive-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, "sample.zip");
        try
        {
            using var gateway = new HostManagedArchiveGateway();

            WriteSimpleZip(zipPath, "data/test.txt", "first-version");
            var list1 = await gateway.ListAsync(zipPath);
            var list2 = await gateway.ListAsync(zipPath);
            Assert.True(list1.IsSuccess);
            Assert.True(list2.IsSuccess);
            Assert.Equal(list1.Value, list2.Value);

            var read1 = await gateway.ReadEntryAsync(zipPath, "data/test.txt", 0, 1024);
            Assert.True(read1.IsSuccess);
            Assert.Equal("first-version", Encoding.UTF8.GetString(read1.Value!.Content));

            // 覆写归档并改变长度与时间戳，确认缓存自动失效并读到新内容。
            await Task.Delay(20);
            WriteSimpleZip(zipPath, "data/test.txt", "second-updated-version");
            File.SetLastWriteTimeUtc(zipPath, DateTime.UtcNow.AddSeconds(2));

            var read2 = await gateway.ReadEntryAsync(zipPath, "data/test.txt", 0, 1024);
            Assert.True(read2.IsSuccess);
            Assert.Equal("second-updated-version", Encoding.UTF8.GetString(read2.Value!.Content));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void WriteModpackZip(string zipPath, string name, string version, IReadOnlyList<string> modFiles)
    {
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        WriteZipText(zip, "manifest.json", $$"""
        {
          "minecraft": { "version": "1.20.1", "modLoaders": [ { "id": "forge-47.3.0", "primary": true } ] },
          "name": "{{name}}",
          "version": "{{version}}",
          "files": []
        }
        """);
        foreach (var mod in modFiles)
        {
            WriteZipText(zip, $"overrides/mods/{mod}", "jar");
        }
    }

    private static void WriteSimpleZip(string zipPath, string entryPath, string content)
    {
        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        WriteZipText(zip, entryPath, content);
    }

    private static void WriteZipText(ZipArchive zip, string entryPath, string content)
    {
        var entry = zip.CreateEntry(entryPath);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
