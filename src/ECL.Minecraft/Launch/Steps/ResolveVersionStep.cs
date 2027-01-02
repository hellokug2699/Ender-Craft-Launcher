// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core.Localization;
using Ecl.Minecraft.Versions;

namespace Ecl.Minecraft.Launch.Steps;

internal sealed class ResolveVersionStep(IVersionResolver versionResolver, ILocalizer localizer) : ILaunchStep
{
    public string Id => "version";

    public int Order => 150;

    public async Task<LaunchStepResult> ExecuteAsync(LaunchContext context, CancellationToken cancellationToken = default)
    {
        // Prism / MultiMC 特殊实例（如 GTNH Java 17-25 + LWJGL3ify）：优先通过 mmc-pack.json 与 patches/*.json 解析。
        var prismCandidate = context.Instance.PrismInstanceRoot;
        if (string.IsNullOrWhiteSpace(prismCandidate) && !string.IsNullOrWhiteSpace(context.Instance.GameDirectory))
        {
            var gameDir = context.Instance.GameDirectory;
            if (Instances.PrismInstanceParser.IsPrismInstanceDirectory(gameDir))
            {
                prismCandidate = gameDir;
            }
            else if (Directory.GetParent(gameDir)?.FullName is { } parentDir &&
                     Instances.PrismInstanceParser.IsPrismInstanceDirectory(parentDir))
            {
                prismCandidate = parentDir;
            }
        }

        if (!string.IsNullOrWhiteSpace(prismCandidate))
        {
            var prismResult = Instances.PrismInstanceParser.TryParseDirectory(prismCandidate);
            if (prismResult.IsSuccess)
            {
                var prism = prismResult.Value!;
                context.PrismInfo = prism;
                context.Version = prism.ResolvedVersion;
                context.ExtraClasspathEntries.AddRange(prism.LocalLibraryPaths);
                context.ExtraPrismJvmArguments.AddRange(prism.ExtraPatchJvmArgs);
                context.ExtraTweakers.AddRange(prism.Tweakers);
                var existingUserArgs = context.Settings.Get<string?>("instance.java.extraArguments", context.Instance.Id);
                if (string.IsNullOrWhiteSpace(existingUserArgs) && !string.IsNullOrWhiteSpace(prism.ExtraJvmArgs))
                {
                    var existingSet = new HashSet<string>(context.ExtraPrismJvmArguments, StringComparer.Ordinal);
                    foreach (var arg in CommandLineBuilder.SplitArguments(prism.ExtraJvmArgs))
                    {
                        if (!string.IsNullOrWhiteSpace(arg) && existingSet.Add(arg))
                        {
                            context.ExtraPrismJvmArguments.Add(arg);
                        }
                    }
                }
                return new LaunchStepResult(
                    Id,
                    LaunchStepStatus.Success,
                    $"已解析 Prism/MultiMC 实例补丁：{prism.DisplayName}（MC {prism.GameVersion}，本地库 {prism.LocalLibraryPaths.Count} 个）");
            }
        }

        var result = await versionResolver.ResolveAsync(context.Instance.VersionId, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            var message = localizer.Get(
                context.DryRun ? "launch.version.missing.preview" : "launch.version.missing",
                context.Instance.VersionId);

            // 继承链缺父版本、版本 JSON 损坏时，失败原因（缺失的具体文件/解析错误）
            // 比“找不到版本文件”更有助于定位问题。
            if (!string.IsNullOrWhiteSpace(result.Error?.Detail))
            {
                message = $"{message} {localizer.Get("launch.version.detail", result.Error.Detail)}";
            }

            return new LaunchStepResult(
                Id,
                context.DryRun ? LaunchStepStatus.Warning : LaunchStepStatus.Failed,
                message);
        }

        context.Version = result.Value;

        return new LaunchStepResult(
            Id,
            LaunchStepStatus.Success,
            localizer.Get("launch.version.found", context.Instance.VersionId));
    }
}
