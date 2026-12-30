// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>ADR 0054：官方 Additions 登记 Manifest Schema 语义、README 与 catalog 一致性校验。</summary>
public sealed class AdditionRegistryTests
{
    [Fact]
    public async Task OfficialRegistryPassesManifestAndConsistencyValidation()
    {
        var root = FindRepositoryRoot();
        Assert.NotNull(root);
        if (!File.Exists(Path.Combine(root!, "docs", "additions", "README.md")))
        {
            return;
        }

        var report = await AdditionRegistryValidator.ValidateAsync(root!);

        Assert.True(
            report.IsValid,
            string.Join(Environment.NewLine, report.Violations.Select(item => $"{item.Code}: {item.Path}: {item.Message}")));
    }

    [Fact]
    public async Task ValidatorRejectsReadmeMismatchBrokenLinksUnknownCapabilitiesAndBadAssets()
    {
        using var repo = new TempRegistry();
        repo.WriteEntry("ecl.demo", "Demo", "Feature", status: "Planned", currentVersion: null, tag: "demo");
        var valid = await AdditionRegistryValidator.ValidateAsync(repo.Root);
        Assert.True(valid.IsValid, string.Join(Environment.NewLine, valid.Violations.Select(item => item.Message)));

        repo.WriteEntry("ecl.demo", "Demo", "Feature", status: "Planned", currentVersion: null, tag: "mismatch", readmeStatus: "In Development");
        var mismatch = await AdditionRegistryValidator.ValidateAsync(repo.Root);
        Assert.Contains(mismatch.Violations, item => item.Code == "registry.readme_status_mismatch");

        repo.WriteEntry("ecl.demo", "Demo", "Feature", status: "Planned", currentVersion: null, tag: "link", documentPath: "../../adr/missing.md");
        var link = await AdditionRegistryValidator.ValidateAsync(repo.Root);
        Assert.Contains(link.Violations, item => item.Code == "registry.document_missing");

        repo.WriteEntry(
            "ecl.demo",
            "Demo",
            "Feature",
            status: "Planned",
            currentVersion: null,
            tag: "capability",
            capabilityStatus: "defined",
            capabilityId: "ecl.unknown.capability");
        var capability = await AdditionRegistryValidator.ValidateAsync(repo.Root);
        Assert.Contains(capability.Violations, item => item.Code == "registry.capability_unknown");

        repo.WriteEntry("ecl.demo", "Demo", "Feature", status: "Available", currentVersion: "1.0.0", tag: "asset");
        var asset = await AdditionRegistryValidator.ValidateAsync(repo.Root);
        Assert.Contains(asset.Violations, item => item.Code == "registry.available_without_asset");

        repo.WriteEntry("ecl.demo", "Demo", "Feature", status: "Planned", currentVersion: null, tag: "dependency", dependencies: ["ecl.absent"]);
        var dependency = await AdditionRegistryValidator.ValidateAsync(repo.Root);
        Assert.Contains(dependency.Violations, item => item.Code == "registry.dependency_unknown");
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

    private sealed class TempRegistry : IDisposable
    {
        public TempRegistry()
        {
            Root = Path.Combine(Path.GetTempPath(), "ecl-addition-registry-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(Root, "docs", "additions", "ecl.demo"));
            Directory.CreateDirectory(Path.Combine(Root, "docs", "adr"));
            File.WriteAllText(Path.Combine(Root, "docs", "adr", "demo.md"), "# Demo ADR\n");
            File.WriteAllText(Path.Combine(Root, "docs", "adr", "demo2.md"), "# Demo ADR 2\n");
        }

        public string Root { get; }

        public void WriteEntry(
            string id,
            string name,
            string type,
            string status,
            string? currentVersion,
            string tag,
            string? readmeStatus = null,
            string? documentPath = "../../adr/demo.md",
            string capabilityStatus = "pending-definition",
            string? capabilityId = null,
            string[]? dependencies = null)
        {
            var directory = Path.Combine(Root, "docs", "additions", id);
            Directory.CreateDirectory(directory);
            var isAvailable = status == "Available";
            var capability = capabilityId is null
                ? null
                : new
                {
                    id = capabilityId,
                    version = "1.0.0",
                    required = true,
                    purpose = (string?)null,
                };
            var manifest = new
            {
                manifestSchemaVersion = "1.0.0",
                additionId = id,
                name,
                type,
                category = "Test",
                summary = "Demo summary.",
                registryStatus = status,
                currentVersion,
                coreApiCompatibility = isAvailable
                    ? (object)new { status = "defined", minimum = "1.0.0", maximum = "9.9.9" }
                    : new { status = "pending-definition", minimum = (string?)null, maximum = (string?)null },
                dependencies = new
                {
                    requiredAdditions = dependencies ?? [],
                    optionalAdditions = Array.Empty<string>(),
                    conflicts = Array.Empty<string>(),
                },
                capabilitiesPermissions = new
                {
                    status = capabilityStatus,
                    declaredCapabilities = capabilityStatus == "defined"
                        ? (capability is null ? Array.Empty<object>() : new object[] { capability })
                        : Array.Empty<object>(),
                },
                environmentCompatibility = isAvailable
                    ? new { status = "validated", minecraft = Array.Empty<string>(), loaders = Array.Empty<string>(), platforms = new[] { "windows" } }
                    : new { status = "pending-validation", minecraft = Array.Empty<string>(), loaders = Array.Empty<string>(), platforms = Array.Empty<string>() },
                dataSchema = (object?)null,
                releaseAssets = Array.Empty<object>(),
                licenseDataSources = isAvailable
                    ? (object)new { status = "reviewed", codeLicense = "GPL-3.0-only", dataSources = Array.Empty<object>() }
                    : new { status = "pending-review", codeLicense = (string?)null, dataSources = Array.Empty<object>() },
                relatedDocuments = documentPath is null ? Array.Empty<string>() : [documentPath],
                lifecycleMetadata = new
                {
                    firstRegistered = "2026-12-26",
                    lastUpdated = "2026-12-26",
                    deprecation = (string?)null,
                    replacement = (string?)null,
                },
            };
            var json = System.Text.Json.JsonSerializer.Serialize(manifest, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                WriteIndented = true,
            });
            File.WriteAllText(Path.Combine(directory, "manifest.json"), json);
            File.WriteAllText(
                Path.Combine(directory, "README.md"),
                $"""
                # {name}

                - Addition ID: `{id}`
                - Type: `{type}`
                - Category: Test
                - Registry Status: `{readmeStatus ?? status}`
                - Current Version: {(currentVersion is null ? "尚未发布" : currentVersion)}
                """);
            var section = type == "Data" ? "Data Additions" : "Feature Additions";
            File.WriteAllText(
                Path.Combine(Root, "docs", "additions", "README.md"),
                $"""
                # Registry

                ### {section}

                | Addition | ID | Status | Summary | ADR |
                |---|---|---|---|---|
                | {name} | [`{id}`]({id}/README.md) | {readmeStatus ?? status} | Demo summary | [ADR](../../adr/demo.md) |
                """);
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
            catch (IOException)
            {
            }
        }
    }
}
