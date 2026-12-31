// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// 验证多 Java Audio Bridge Agent 推荐引擎（Java 8 / 17 / 21 / 25 + Universal Multi-Release）的版本与加载器映射策略。
/// 完整的多 JDK JVM Harness 端到端测试已迁移至独立的 Ender-Craft-Launcher-Additions 仓库。
/// </summary>
public sealed class AudioBridgeRecommendationTests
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
}
