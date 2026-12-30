// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Auth;
using Ecl.Configuration;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Java;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Launch;
using Ecl.Minecraft.Launch.Steps;
using Ecl.Minecraft.Versions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// 验证多 Java 目标（Java 8 / 17 / 21 / 25 + Universal Multi-Release）Audio Bridge Agent (ABA)：
/// 1. 按 Minecraft 版本、加载器与 Java 运行时自动推荐对应 ABA 变体（含 Cleanroom 1.12.2 → Java 21、26.1+ → Java 25 及低 Java 防呆降级）；
/// 2. 启动流水线（AudioBridgeLaunchStep + CommandLineBuilder）按实例注入、与 Authlib-Injector 共存、并在 Java 字节码不兼容或篡改时安全回退/跳过；
/// 3. 真实多 JDK JVM Harness（在已安装的 JDK 8 / 17 / 21 / 25 / 26 上实跑各变体 JAR，验证 Legacy Float 与 1.19+/26.1+ OptionInstance 音量控制与原值恢复）。
/// </summary>
public sealed class AudioBridgeMultiJavaAndRecommendationTests
{
    [Theory]
    [InlineData("1.7.10", "forge", null, AudioBridgeRecommendationEngine.LegacyJava8VariantId, 8)]
    [InlineData("1.12.2", "forge", null, AudioBridgeRecommendationEngine.LegacyJava8VariantId, 8)]
    [InlineData("1.12.2", "cleanroom", null, AudioBridgeRecommendationEngine.ModernJava21VariantId, 21)]
    [InlineData("1.16.5", "fabric", null, AudioBridgeRecommendationEngine.LegacyJava8VariantId, 8)]
    [InlineData("1.18.2", "forge", null, AudioBridgeRecommendationEngine.ModernJava17VariantId, 17)]
    [InlineData("1.20.1", "fabric", null, AudioBridgeRecommendationEngine.ModernJava17VariantId, 17)]
    [InlineData("1.20.4", "neoforge", null, AudioBridgeRecommendationEngine.ModernJava17VariantId, 17)]
    [InlineData("1.20.6", "neoforge", null, AudioBridgeRecommendationEngine.ModernJava21VariantId, 21)]
    [InlineData("1.21.4", "fabric", null, AudioBridgeRecommendationEngine.ModernJava21VariantId, 21)]
    [InlineData("1.21.11", "vanilla", null, AudioBridgeRecommendationEngine.ModernJava21VariantId, 21)]
    [InlineData("26.1", "vanilla", null, AudioBridgeRecommendationEngine.NextJava25VariantId, 25)]
    [InlineData("26.1", "fabric", null, AudioBridgeRecommendationEngine.NextJava25VariantId, 25)]
    [InlineData("26w03a", "neoforge", null, AudioBridgeRecommendationEngine.NextJava25VariantId, 25)]
    public void Recommend_SelectsExpectedVariantAcrossMinecraftErasAndLoaders(
        string gameVersion,
        string loader,
        int? detectedJava,
        string expectedVariantId,
        int expectedJavaMajor)
    {
        var rec = AudioBridgeRecommendationEngine.Recommend(gameVersion, loader, null, detectedJava);

        Assert.NotNull(rec.RecommendedVariant);
        Assert.Equal(expectedVariantId, rec.RecommendedVariant!.VariantId);
        Assert.Equal(expectedJavaMajor, rec.ExpectedJavaMajor);
        Assert.Equal("Recommended", rec.CompatibilityLevel);
        Assert.Contains(rec.Candidates, c => c.IsRecommended && c.Variant.VariantId == expectedVariantId);
    }

    [Fact]
    public void Recommend_PreventsUnsupportedClassVersionWhenPinnedJavaIsOlderThanOptimal()
    {
        // Minecraft 1.21.4 通常需要 Java 21，但若用户手动固定 Java 17，不能推荐 Java 21 字节码变体。
        var rec = AudioBridgeRecommendationEngine.Recommend("1.21.4", "fabric", null, detectedJavaMajor: 17);

        Assert.NotNull(rec.RecommendedVariant);
        Assert.True(rec.RecommendedVariant!.MinJavaMajor <= 17);
        Assert.Equal("JavaTooOldForOptimal", rec.CompatibilityLevel);
        Assert.Contains(rec.Warnings, w => w.Contains("UnsupportedClassVersionError", StringComparison.Ordinal));
        var java21Candidate = rec.Candidates.Single(c => c.Variant.VariantId == AudioBridgeRecommendationEngine.ModernJava21VariantId);
        Assert.False(java21Candidate.IsJavaCompatible);
        Assert.False(java21Candidate.IsRecommended);
    }

    [Fact]
    public void Recommend_FallsBackToUniversalMultiReleaseForUnknownVersion()
    {
        var rec = AudioBridgeRecommendationEngine.Recommend("custom-pack-dev", "fabric");

        Assert.NotNull(rec.RecommendedVariant);
        Assert.Equal(AudioBridgeRecommendationEngine.UniversalMultiReleaseVariantId, rec.RecommendedVariant!.VariantId);
        Assert.Equal("UnknownVersionFallback", rec.CompatibilityLevel);
    }

    [Fact]
    public async Task LaunchStep_InjectsVerifiedVariant_CoexistsWithAuthlib_AndGuardsJavaMismatch()
    {
        var agentBuildDir = LocateAgentBuildDirectory();
        var catalog = AudioBridgeRecommendationEngine.LoadCatalogOrDefault(Path.Combine(agentBuildDir, "aba-catalog.json"));
        var java21Variant = catalog.Single(v => v.VariantId == AudioBridgeRecommendationEngine.ModernJava21VariantId);
        var universalVariant = catalog.Single(v => v.VariantId == AudioBridgeRecommendationEngine.UniversalMultiReleaseVariantId);

        var jar21Path = Path.Combine(agentBuildDir, Path.GetFileName(java21Variant.RelativePath));
        var universalPath = Path.Combine(agentBuildDir, Path.GetFileName(universalVariant.RelativePath));

        await using var gateway = new HostManagedAudioBridgeGateway();
        var caller = AdditionId.Parse("ecl.music-player");
        var configured = await gateway.ExecuteWithMetadataAsync(
            caller,
            "configure",
            "fabric-121",
            jar21Path,
            java21Variant.Sha256,
            null,
            java21Variant.VariantId,
            "1.21.4",
            "fabric",
            "modern-1.20.5-1.21-fabric",
            java21Variant.MinJavaMajor,
            universalPath,
            universalVariant.Sha256);
        Assert.True(configured.IsSuccess, configured.Error?.Message);

        var step = new AudioBridgeLaunchStep(NullLogger<AudioBridgeLaunchStep>.Instance, gateway);

        // 1. 匹配 Java 21：注入 aba-modern-java21 并与 Authlib-Injector 共存。
        var ctx21 = CreateLaunchContext("fabric-121", "1.21.4", "fabric", javaMajor: 21);
        ctx21.JavaAgentArgument = "-javaagent:authlib-injector.jar=https://auth.example.com";
        var stepResult21 = await step.ExecuteAsync(ctx21);
        Assert.Equal(LaunchStepStatus.Success, stepResult21.Status);
        var cmd21 = CommandLineBuilder.Build(ctx21);
        Assert.Contains(cmd21.Arguments, arg => arg.StartsWith("-javaagent:authlib-injector.jar=", StringComparison.Ordinal));
        Assert.Contains(cmd21.Arguments, arg =>
            arg.Contains("ecl-audio-bridge-agent-java21.jar", StringComparison.OrdinalIgnoreCase) &&
            arg.Contains("mc=1.21.4", StringComparison.Ordinal) &&
            arg.Contains("loader=fabric", StringComparison.Ordinal) &&
            arg.Contains("variant=aba-modern-java21", StringComparison.Ordinal));

        // 2. 运行时 Java 降级护栏：同一实例若实际使用 Java 8 启动，自动回退到已校验的 Universal MR JAR，不崩溃。
        var ctx8 = CreateLaunchContext("fabric-121", "1.21.4", "fabric", javaMajor: 8);
        var stepResult8 = await step.ExecuteAsync(ctx8);
        Assert.Equal(LaunchStepStatus.Warning, stepResult8.Status);
        var cmd8 = CommandLineBuilder.Build(ctx8);
        Assert.Contains(cmd8.Arguments, arg =>
            arg.Contains("ecl-audio-bridge-agent.jar", StringComparison.OrdinalIgnoreCase) &&
            arg.Contains("variant=aba-universal-mr", StringComparison.Ordinal));

        // 3. 未配置实例：安全跳过，零 -javaagent 注入（ADR 0067 §7）。
        var ctxOther = CreateLaunchContext("other-vanilla", "1.21.4", "vanilla", javaMajor: 21);
        var stepOther = await step.ExecuteAsync(ctxOther);
        Assert.Equal(LaunchStepStatus.Skipped, stepOther.Status);
        Assert.Empty(ctxOther.ExtraJavaAgentArguments);
    }

    [Fact]
    public async Task RealMultiJdkHarnesses_VerifyJava8_17_21_25_AndUniversalMrAgents()
    {
        var agentBuildDir = LocateAgentBuildDirectory();
        var catalog = AudioBridgeRecommendationEngine.LoadCatalogOrDefault(Path.Combine(agentBuildDir, "aba-catalog.json"));
        Assert.Equal(5, catalog.Count);

        var discoveredJdks = DiscoverLocalJdks();
        if (discoveredJdks.Count == 0)
        {
            return;
        }

        // 构造真实测试矩阵：每组使用真实 JDK 编译并运行模拟 Minecraft 客户端 + 对应 ABA JAR 注入！
        var matrix = new (int JdkMajor, string VariantId, string McVersion, string Loader, bool UseOptionInstanceApi, bool ExpectJpms)[]
        {
            (8, AudioBridgeRecommendationEngine.LegacyJava8VariantId, "1.12.2", "forge", false, false),
            (17, AudioBridgeRecommendationEngine.ModernJava17VariantId, "1.20.1", "fabric", true, true),
            (21, AudioBridgeRecommendationEngine.ModernJava21VariantId, "1.21.4", "neoforge", true, true),
            (21, AudioBridgeRecommendationEngine.ModernJava21VariantId, "1.12.2", "cleanroom", false, true),
            (25, AudioBridgeRecommendationEngine.NextJava25VariantId, "26.1", "vanilla", true, true),
            (26, AudioBridgeRecommendationEngine.UniversalMultiReleaseVariantId, "26.1", "fabric", true, true),
        };

        var executedCases = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-aba-multijdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            foreach (var testCase in matrix)
            {
                if (!discoveredJdks.TryGetValue(testCase.JdkMajor, out var jdk))
                {
                    continue;
                }

                executedCases++;
                var variant = catalog.Single(v => v.VariantId == testCase.VariantId);
                var jarPath = Path.Combine(agentBuildDir, Path.GetFileName(variant.RelativePath));
                Assert.True(File.Exists(jarPath), $"Missing compiled ABA JAR: {jarPath}");
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(jarPath)));
                Assert.Equal(variant.Sha256, actualSha);

                await using var gateway = new HostManagedAudioBridgeGateway();
                var instanceId = $"jdk{testCase.JdkMajor}-{testCase.Loader}";
                var profile = AudioBridgeRecommendationEngine.ResolveAdapterProfile(testCase.McVersion, testCase.Loader);
                var cfg = await gateway.ExecuteWithMetadataAsync(
                    AdditionId.Parse("ecl.music-player"),
                    "configure",
                    instanceId,
                    jarPath,
                    variant.Sha256,
                    null,
                    variant.VariantId,
                    testCase.McVersion,
                    testCase.Loader,
                    profile.ProfileId,
                    variant.MinJavaMajor);
                Assert.True(cfg.IsSuccess, cfg.Error?.Message);

                var resolution = gateway.ResolveForLaunch(instanceId, testCase.McVersion, testCase.Loader, testCase.JdkMajor);
                Assert.True(resolution.ShouldInject, resolution.WarningMessage);
                Assert.NotNull(resolution.JvmArgument);

                var caseDir = Path.Combine(tempRoot, $"case-{executedCases}");
                Directory.CreateDirectory(caseDir);
                CompileFakeMinecraftHarness(jdk, caseDir, testCase.UseOptionInstanceApi);

                var startInfo = new ProcessStartInfo
                {
                    FileName = jdk.JavaExe,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                startInfo.ArgumentList.Add(resolution.JvmArgument);
                startInfo.ArgumentList.Add("-cp");
                startInfo.ArgumentList.Add(caseDir);
                startInfo.ArgumentList.Add("org.endercraftlauncher.audiobridge.TestMinecraftClient");
                using var proc = new Process { StartInfo = startInfo };

                Assert.True(proc.Start(), $"Failed to start JDK {testCase.JdkMajor} harness");
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                // 等待 Agent 连接成功
                var connected = await WaitUntilAsync(async () =>
                {
                    var st = await gateway.ExecuteAsync(AdditionId.Parse("ecl.music-player"), "status", instanceId, null, null, null);
                    return st.IsSuccess && st.Value!.Contains("\"connected\":true", StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(8));
                Assert.True(connected, $"ABA {testCase.VariantId} did not connect on JDK {testCase.JdkMajor}");

                // 模拟 ECL 音乐播放 → MUSIC 0.0
                await gateway.BroadcastMusicVolumeAsync(0.0);
                var muted = await WaitUntilAsync(async () =>
                {
                    var st = await gateway.ExecuteAsync(AdditionId.Parse("ecl.music-player"), "status", instanceId, null, null, null);
                    return st.IsSuccess && st.Value!.Contains("music_volume_0.0", StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(5));
                Assert.True(muted, $"ABA {testCase.VariantId} did not apply MUSIC=0.0 on JDK {testCase.JdkMajor}");

                var statusRaw = (await gateway.ExecuteAsync(AdditionId.Parse("ecl.music-player"), "status", instanceId, null, null, null)).Value!;
                var expectedAdapter = testCase.UseOptionInstanceApi ? "adapter=option_instance" : "adapter=legacy_float";
                Assert.Contains(expectedAdapter, statusRaw, StringComparison.Ordinal);
                Assert.Contains($"jpms={testCase.ExpectJpms.ToString().ToLowerInvariant()}", statusRaw, StringComparison.Ordinal);
                Assert.Contains($"variant={testCase.VariantId}", statusRaw, StringComparison.Ordinal);

                // 模拟 ECL 音乐暂停 → MUSIC 1.0
                await gateway.BroadcastMusicVolumeAsync(1.0);
                var resumed = await WaitUntilAsync(async () =>
                {
                    var st = await gateway.ExecuteAsync(AdditionId.Parse("ecl.music-player"), "status", instanceId, null, null, null);
                    return st.IsSuccess && st.Value!.Contains("music_volume_1.0", StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(5));
                Assert.True(resumed, $"ABA {testCase.VariantId} did not apply MUSIC=1.0 on JDK {testCase.JdkMajor}");

                // 释放控制 → RESTORE 恢复初始 0.65
                await gateway.ExecuteAsync(AdditionId.Parse("ecl.music-player"), "release", instanceId, null, null, null);
                Assert.True(proc.WaitForExit(20000), $"Harness process did not exit on JDK {testCase.JdkMajor}");
                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                Assert.True(proc.ExitCode == 0, $"JDK {testCase.JdkMajor} harness failed (code {proc.ExitCode}): {stdout}\n{stderr}");
                Assert.Contains("RECORDS_UNCHANGED=0.80", stdout, StringComparison.Ordinal);
                Assert.Contains("FINAL_MUSIC=0.65", stdout, StringComparison.Ordinal);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        Assert.True(executedCases >= 1, "Expected at least one local JDK harness case to execute.");
    }

    private static void CompileFakeMinecraftHarness(JdkInfo jdk, string outputDir, bool useOptionInstanceApi)
    {
        var pkgDir = Path.Combine(outputDir, "org", "endercraftlauncher", "audiobridge");
        Directory.CreateDirectory(pkgDir);

        var enumSource = """
            package org.endercraftlauncher.audiobridge;
            public enum TestSoundCategory {
                MASTER, MUSIC, RECORDS, WEATHER, BLOCKS
            }
            """;
        var enumFile = Path.Combine(pkgDir, "TestSoundCategory.java");
        File.WriteAllText(enumFile, enumSource, new UTF8Encoding(false));

        var clientSource = useOptionInstanceApi
            ? """
              package org.endercraftlauncher.audiobridge;
              import java.util.EnumMap;
              import java.util.Locale;
              import java.util.Map;

              public final class TestMinecraftClient {
                  private static final Object GATE = new Object();
                  private static volatile boolean sawZero = false;
                  private static volatile boolean sawOne = false;
                  private static volatile boolean sawRestored = false;
                  private static final TestMinecraftClient INSTANCE = new TestMinecraftClient();
                  public final Options options = new Options();
                  private final SoundManager soundManager = new SoundManager();

                  public static TestMinecraftClient getInstance() { return INSTANCE; }
                  public SoundManager getSoundManager() { return soundManager; }
                  public void execute(Runnable task) { task.run(); }

                  public static final class OptionInstance {
                      private final TestSoundCategory category;
                      private Double value;
                      OptionInstance(TestSoundCategory category, double initial) {
                          this.category = category;
                          this.value = Double.valueOf(initial);
                      }
                      public Double get() { return value; }
                      public void set(Double v) {
                          this.value = v;
                          if (category == TestSoundCategory.MUSIC && v != null) {
                              synchronized (GATE) {
                                  double d = v.doubleValue();
                                  if (Math.abs(d - 0.0) < 0.01) sawZero = true;
                                  if (sawZero && Math.abs(d - 1.0) < 0.01) sawOne = true;
                                  if (sawOne && Math.abs(d - 0.65) < 0.02) {
                                      sawRestored = true;
                                      GATE.notifyAll();
                                  }
                              }
                          }
                      }
                  }

                  public static final class Options {
                      private final Map<TestSoundCategory, OptionInstance> volumes = new EnumMap<TestSoundCategory, OptionInstance>(TestSoundCategory.class);
                      Options() {
                          volumes.put(TestSoundCategory.MUSIC, new OptionInstance(TestSoundCategory.MUSIC, 0.65));
                          volumes.put(TestSoundCategory.RECORDS, new OptionInstance(TestSoundCategory.RECORDS, 0.80));
                      }
                      public OptionInstance getSoundSourceOptionInstance(TestSoundCategory category) {
                          return volumes.get(category);
                      }
                  }

                  public static final class SoundManager {
                      public volatile float lastMusicUpdate = 0.65f;
                      public void updateSourceVolume(TestSoundCategory category, float volume) {
                          if (category == TestSoundCategory.MUSIC) {
                              lastMusicUpdate = volume;
                          }
                      }
                  }

                  public static void main(String[] args) throws Exception {
                      long deadline = System.currentTimeMillis() + 12000;
                      synchronized (GATE) {
                          while (!sawRestored && System.currentTimeMillis() < deadline) {
                              long remaining = deadline - System.currentTimeMillis();
                              if (remaining > 0) GATE.wait(remaining);
                          }
                      }
                      double records = INSTANCE.options.getSoundSourceOptionInstance(TestSoundCategory.RECORDS).get().doubleValue();
                      double finalMusic = INSTANCE.options.getSoundSourceOptionInstance(TestSoundCategory.MUSIC).get().doubleValue();
                      System.out.println(String.format(Locale.ROOT, "RECORDS_UNCHANGED=%.2f", records));
                      System.out.println(String.format(Locale.ROOT, "FINAL_MUSIC=%.2f", finalMusic));
                      System.out.println(String.format(Locale.ROOT, "SOUND_MANAGER_LAST=%.2f", INSTANCE.soundManager.lastMusicUpdate));
                  }
              }
              """
            : """
              package org.endercraftlauncher.audiobridge;
              import java.util.EnumMap;
              import java.util.Locale;
              import java.util.Map;

              public final class TestMinecraftClient {
                  private static final Object GATE = new Object();
                  private static volatile boolean sawZero = false;
                  private static volatile boolean sawOne = false;
                  private static volatile boolean sawRestored = false;
                  private static final TestMinecraftClient INSTANCE = new TestMinecraftClient();
                  public final GameSettings gameSettings = new GameSettings();
                  private final SoundHandler soundHandler = new SoundHandler();

                  public static TestMinecraftClient getMinecraft() { return INSTANCE; }
                  public SoundHandler getSoundHandler() { return soundHandler; }
                  public void addScheduledTask(Runnable task) { task.run(); }

                  public static final class GameSettings {
                      private final Map<TestSoundCategory, Float> levels = new EnumMap<TestSoundCategory, Float>(TestSoundCategory.class);
                      GameSettings() {
                          levels.put(TestSoundCategory.MUSIC, Float.valueOf(0.65f));
                          levels.put(TestSoundCategory.RECORDS, Float.valueOf(0.80f));
                      }
                      public float getSoundLevel(TestSoundCategory category) {
                          Float v = levels.get(category);
                          return v == null ? 1.0f : v.floatValue();
                      }
                      public void setSoundLevel(TestSoundCategory category, float value) {
                          levels.put(category, Float.valueOf(value));
                          if (category == TestSoundCategory.MUSIC) {
                              synchronized (GATE) {
                                  if (Math.abs(value - 0.0f) < 0.01f) sawZero = true;
                                  if (sawZero && Math.abs(value - 1.0f) < 0.01f) sawOne = true;
                                  if (sawOne && Math.abs(value - 0.65f) < 0.02f) {
                                      sawRestored = true;
                                      GATE.notifyAll();
                                  }
                              }
                          }
                      }
                  }

                  public static final class SoundHandler {
                      public volatile float lastMusicUpdate = 0.65f;
                      public void setSoundLevel(TestSoundCategory category, float volume) {
                          if (category == TestSoundCategory.MUSIC) {
                              lastMusicUpdate = volume;
                          }
                      }
                  }

                  public static void main(String[] args) throws Exception {
                      long deadline = System.currentTimeMillis() + 12000;
                      synchronized (GATE) {
                          while (!sawRestored && System.currentTimeMillis() < deadline) {
                              long remaining = deadline - System.currentTimeMillis();
                              if (remaining > 0) GATE.wait(remaining);
                          }
                      }
                      float records = INSTANCE.gameSettings.getSoundLevel(TestSoundCategory.RECORDS);
                      float finalMusic = INSTANCE.gameSettings.getSoundLevel(TestSoundCategory.MUSIC);
                      System.out.println(String.format(Locale.ROOT, "RECORDS_UNCHANGED=%.2f", records));
                      System.out.println(String.format(Locale.ROOT, "FINAL_MUSIC=%.2f", finalMusic));
                      System.out.println(String.format(Locale.ROOT, "SOUND_HANDLER_LAST=%.2f", INSTANCE.soundHandler.lastMusicUpdate));
                  }
              }
              """;
        var clientFile = Path.Combine(pkgDir, "TestMinecraftClient.java");
        File.WriteAllText(clientFile, clientSource, new UTF8Encoding(false));

        var javacStart = new ProcessStartInfo
        {
            FileName = jdk.JavacExe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        javacStart.ArgumentList.Add("-encoding");
        javacStart.ArgumentList.Add("UTF-8");
        javacStart.ArgumentList.Add("-d");
        javacStart.ArgumentList.Add(outputDir);
        javacStart.ArgumentList.Add(enumFile);
        javacStart.ArgumentList.Add(clientFile);
        using var javac = new Process { StartInfo = javacStart };
        Assert.True(javac.Start());
        var err = javac.StandardError.ReadToEnd();
        Assert.True(javac.WaitForExit(15000));
        Assert.True(javac.ExitCode == 0, $"Failed to compile test harness on JDK {jdk.Major}: {err}");
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (await predicate().ConfigureAwait(false))
            {
                return true;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return false;
    }

    private static string LocateAgentBuildDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "additions", "music-player", "agent", "build");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "aba-catalog.json")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate additions/music-player/agent/build.");
    }

    private static Dictionary<int, JdkInfo> DiscoverLocalJdks()
    {
        var roots = new List<string>();
        foreach (var envName in new[]
                 {
                     "ECL_JDK_ROOT",
                     "JAVA_HOME",
                     "JAVA_HOME_8_X64",
                     "JAVA_HOME_11_X64",
                     "JAVA_HOME_17_X64",
                     "JAVA_HOME_21_X64",
                     "JAVA_HOME_25_X64",
                 })
        {
            var value = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(value) && Directory.Exists(value))
            {
                roots.Add(value);
                var parent = Directory.GetParent(value)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    roots.Add(parent);
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                var javaDir = Path.Combine(drive.RootDirectory.FullName, "java");
                if (Directory.Exists(javaDir))
                {
                    roots.Add(javaDir);
                }

                var pfJava = Path.Combine(drive.RootDirectory.FullName, "Program Files", "Java");
                if (Directory.Exists(pfJava))
                {
                    roots.Add(pfJava);
                }
            }
        }
        else
        {
            foreach (var unixRoot in new[] { "/usr/lib/jvm", "/usr/lib64/jvm", "/opt/java", "/Library/Java/JavaVirtualMachines" })
            {
                if (Directory.Exists(unixRoot))
                {
                    roots.Add(unixRoot);
                }
            }
        }

        var exeSuffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var javaName = "java" + exeSuffix;
        var javacName = "javac" + exeSuffix;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var result = new Dictionary<int, JdkInfo>();
        foreach (var root in roots.Distinct(comparer))
        {
            IEnumerable<string> dirs;
            try
            {
                dirs = [root, .. Directory.GetDirectories(root)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var dir in dirs)
            {
                var javaExe = Path.Combine(dir, "bin", javaName);
                var javacExe = Path.Combine(dir, "bin", javacName);
                if (!File.Exists(javaExe) || !File.Exists(javacExe))
                {
                    continue;
                }

                var major = ProbeJavacMajor(javacExe);
                if (major is >= 8 && !result.ContainsKey(major.Value))
                {
                    result[major.Value] = new JdkInfo(major.Value, javaExe, javacExe);
                }
            }
        }

        return result;
    }

    private static int? ProbeJavacMajor(string javacExe)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = javacExe,
                    Arguments = "-version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            if (!proc.Start())
            {
                return null;
            }

            var text = proc.StandardOutput.ReadToEnd() + "\n" + proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            var idx = text.IndexOf("javac ", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return null;
            }

            var rest = text[(idx + 6)..].Trim();
            if (rest.StartsWith("1.", StringComparison.Ordinal))
            {
                rest = rest[2..];
            }

            var digits = new string(rest.TakeWhile(char.IsDigit).ToArray());
            return int.TryParse(digits, out var major) ? major : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static LaunchContext CreateLaunchContext(string instanceId, string gameVersion, string loader, int javaMajor)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ecl-aba-ctx-{Guid.NewGuid():N}");
        var paths = AppPaths.Create(tempRoot);
        var settings = new InMemorySettingsService();
        return new LaunchContext
        {
            Instance = new GameInstance
            {
                Id = instanceId,
                Name = instanceId,
                GameVersion = gameVersion,
                VersionId = gameVersion,
                Loader = loader,
            },
            Account = new Account
            {
                Id = "acc-1",
                Type = AccountType.Offline,
                Name = "Tester",
                Uuid = OfflineUuid.Create("Tester"),
            },
            Paths = paths,
            Settings = settings,
            DryRun = true,
            Java = new JavaRuntime(
                $"jdk{javaMajor}",
                $"java{javaMajor}",
                "TestVendor",
                "x64",
                new JavaVersion(javaMajor, 0, 0, $"{javaMajor}.0.0"),
                JavaRuntimeSource.SystemLocation),
            JavaExecutable = $"java{javaMajor}",
            Version = new MinecraftVersion
            {
                Id = gameVersion,
                Type = "release",
                MainClass = "net.minecraft.client.main.Main",
            },
        };
    }

    private sealed record JdkInfo(int Major, string JavaExe, string JavacExe);

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

        public event EventHandler<SettingsChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<OptionDefinition> GetDefinitions(OptionScope? scope = null) => [];

        public OptionDefinition GetDefinition(string key) => throw new KeyNotFoundException(key);

        public T? Get<T>(string key, string? instanceId = null)
        {
            if (key == "game.windowWidth" && typeof(T) == typeof(int))
            {
                return (T)(object)854;
            }

            if (key == "game.windowHeight" && typeof(T) == typeof(int))
            {
                return (T)(object)480;
            }

            if (_values.TryGetValue(key, out var raw) && raw is T typed)
            {
                return typed;
            }

            return default;
        }

        public string GetRawString(string key, string? instanceId = null) =>
            _values.TryGetValue(key, out var val) ? val ?? string.Empty : string.Empty;

        public SettingsValueSource GetSource(string key, string? instanceId = null) => SettingsValueSource.Default;

        public bool IsVisible(OptionDefinition definition, string? instanceId = null) => true;

        public bool TrySetRaw(string key, string? rawValue, string? instanceId, out string? error)
        {
            _values[key] = rawValue;
            error = null;
            return true;
        }

        public bool TryClear(string key, string? instanceId, out string? error)
        {
            _values.Remove(key);
            error = null;
            return true;
        }
    }
}
