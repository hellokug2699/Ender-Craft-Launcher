// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using Ecl.Core.Localization;
using Xunit;

namespace Ecl.Tests.Core;

public sealed class LocalizationTests
{
    [Fact]
    public void ChineseAndEnglishCatalogsHaveTheSameKeys()
    {
        var zh = Load("zh-CN");
        var en = Load("en-US");

        Assert.Equal(en.Keys.OrderBy(key => key, StringComparer.Ordinal),
            zh.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.All(en.Values, Assert.NotEmpty);
        Assert.All(zh.Values, Assert.NotEmpty);
    }

    [Fact]
    public void UserFacingCopyDoesNotUseInternalAuthorityAsTheReason()
    {
        string[] forbidden =
        [
            "ADR ",
            "ADR ",
            "维护者要求",
            "开发者明确要求",
            "任务要求",
            "规范要求",
            "maintainer requires",
            "developer requires",
            "specification requires",
        ];

        foreach (var catalog in new[] { Load("zh-CN"), Load("en-US") })
        {
            foreach (var pair in catalog)
            {
                foreach (var phrase in forbidden)
                {
                    Assert.False(
                        pair.Value.Contains(phrase, StringComparison.OrdinalIgnoreCase),
                        $"{pair.Key} contains internal-authority wording: {phrase}");
                }
            }
        }
    }

    [Fact]
    public void CurseForgeQuotaCopyExplainsImpactAndRemainsLocalized()
    {
        var zh = new JsonLocalizer(new System.Globalization.CultureInfo("zh-CN"));
        var en = new JsonLocalizer(new System.Globalization.CultureInfo("en-US"));
        var error = new Ecl.Core.EclError("curseforge.quota_exhausted", "raw upstream body");

        var zhText = UserFacingErrorText.Format(zh, error);
        var enText = UserFacingErrorText.Format(en, error);

        Assert.Contains("今日", zhText);
        Assert.Contains("已安装内容", zhText);
        Assert.Contains("today", enText);
        Assert.Contains("Installed content", enText);
        Assert.DoesNotContain("raw upstream body", zhText);
        Assert.DoesNotContain("raw upstream body", enText);
    }

    private static Dictionary<string, string> Load(string culture)
    {
        var assembly = typeof(JsonLocalizer).Assembly;
        var suffix = $".Locales.{culture}.json";
        var name = assembly.GetManifestResourceNames()
            .Single(resource => resource.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }
}
