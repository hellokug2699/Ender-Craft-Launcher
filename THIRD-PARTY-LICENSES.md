# Third-Party Licenses and Notices

- Inventory branch: `nightly`
- Initial manifest-inspection snapshot: `f973e9aa6026dd59d94667de590afb0a824aa04c`\n- Current source/license migration snapshot: `5e302f51d74e4cfb80ac34d51ed86a6da8a7b322`
- Status: **In Progress — direct references and tracked assets inspected; transitive restore graph and final release payload still require per-build verification.**
- Scope: public ECL repository, including runtime dependencies, build/test dependencies, bundled fonts, and the .NET runtime included by self-contained publish targets.

This file records third-party material actually referenced or distributed by ECL. It does not relicense third-party works under the ECL project license.

## 1. Runtime dependencies used by ECL

The following are direct NuGet package references found in the project files and centrally pinned in `Directory.Packages.props`. They are application/build dependencies, not code authored by ECL.

| Component | Version | License | Use / source |
| --- | ---: | --- | --- |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | Runtime; [NuGet](https://www.nuget.org/packages/CommunityToolkit.Mvvm/8.4.2), [upstream license](https://github.com/CommunityToolkit/dotnet/blob/main/License.md) |
| Microsoft.Extensions.DependencyInjection | 10.0.14 | MIT | Runtime; [NuGet](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection/10.0.14), [.NET source license](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.14 | MIT | Runtime; [NuGet](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/10.0.14), [.NET source license](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) |
| Microsoft.Extensions.Logging | 10.0.14 | MIT | Runtime; [NuGet](https://www.nuget.org/packages/Microsoft.Extensions.Logging/10.0.14), [.NET source license](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) |
| Microsoft.Extensions.Logging.Abstractions | 10.0.14 | MIT | Runtime; [NuGet](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/10.0.14), [.NET source license](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) |
| Serilog | 4.4.0 | Apache-2.0 | Runtime logging; [NuGet](https://www.nuget.org/packages/Serilog/4.4.0), [upstream license](https://github.com/serilog/serilog/blob/dev/LICENSE) |
| Serilog.Extensions.Logging | 10.0.0 | Apache-2.0 | Runtime logging adapter; [NuGet](https://www.nuget.org/packages/Serilog.Extensions.Logging/10.0.0), [upstream license](https://github.com/serilog/serilog-extensions-logging/blob/dev/LICENSE) |
| Serilog.Sinks.Console | 6.1.1 | Apache-2.0 | Runtime logging sink; [NuGet](https://www.nuget.org/packages/Serilog.Sinks.Console/6.1.1), [upstream](https://github.com/serilog/serilog-sinks-console) |
| Serilog.Sinks.Debug | 3.0.0 | Apache-2.0 | Runtime logging sink; [NuGet](https://www.nuget.org/packages/Serilog.Sinks.Debug/3.0.0), [upstream license](https://github.com/serilog/serilog-sinks-debug/blob/dev/LICENSE) |
| Serilog.Sinks.File | 7.0.0 | Apache-2.0 | Runtime logging sink; [NuGet](https://www.nuget.org/packages/Serilog.Sinks.File/7.0.0), [upstream license](https://github.com/serilog/serilog-sinks-file/blob/dev/LICENSE) |

**Copyright / notice groups**

- .NET libraries: .NET Foundation and Contributors. MIT license text and copyright notice must be retained when redistributing the relevant package code.
- .NET Community Toolkit: .NET Foundation and Contributors. Retain its MIT license and notice.
- Serilog and its listed sinks/adapters: Serilog Contributors. Apache License 2.0 applies; provide a copy of the license and retain applicable copyright, attribution, and NOTICE information supplied by each package.

License texts: [MIT](https://opensource.org/license/mit) · [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0)

## 2. Build- and test-only dependencies

These direct package references occur in test projects. They are not direct dependencies of the ECL application publish projects and must not be described as shipped application components unless a future release starts packaging test tooling.

| Component | Version | License | Use / source |
| --- | ---: | --- | --- |
| Microsoft.NET.Test.Sdk | 18.11.0 | MIT | Test infrastructure; [NuGet](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/18.11.0), [upstream license](https://github.com/microsoft/vstest/blob/main/LICENSE) |
| xunit | 2.9.3 | Apache-2.0 + embedded MIT notice | Test framework; [NuGet](https://www.nuget.org/packages/xunit/2.9.3), [upstream license](https://github.com/xunit/xunit/blob/main/LICENSE) |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 + embedded MIT notice | Test runner adapter; [NuGet](https://www.nuget.org/packages/xunit.runner.visualstudio/3.1.5), [upstream license](https://github.com/xunit/visualstudio.xunit/blob/main/License.txt) |

The upstream license files for xUnit and its Visual Studio runner also preserve MIT notices for imported .NET utility code. Retain the complete upstream license files rather than reducing them to a single Apache-2.0 label. The test projects also restore transitive packages from these frameworks. Their exact versions and licenses must be taken from the resolved restore graph, not inferred from the three direct package references above.


## 2A. CI workflow actions (build infrastructure only)

The tracked GitHub Actions workflows invoke the following external actions. They execute in GitHub-hosted CI and are not included in ECL application binaries.

| Action | Pinned reference in workflow | License | Source |
| --- | --- | --- | --- |
| actions/checkout | v4 | MIT | [repository and license](https://github.com/actions/checkout) |
| actions/setup-dotnet | v4 | MIT | [repository and license](https://github.com/actions/setup-dotnet) |
| actions/setup-python | v5 | MIT | [repository and license](https://github.com/actions/setup-python) |
| actions/setup-node | v4 | MIT | [repository and license](https://github.com/actions/setup-node) |
| actions/upload-artifact | v4 | MIT | [repository and license](https://github.com/actions/upload-artifact) |

These are CI execution dependencies, not redistributable ECL runtime components. Review the exact action commit resolved by GitHub for each workflow run when performing a supply-chain audit; a mutable major-version tag is not an immutable source revision.

## 3. Bundled third-party font

### HarmonyOS Sans SC

- Copyright: Copyright 2021 Huawei Device Co., Ltd.
- Files: `src/ECL.App/Fonts/HarmonyOS_Sans_SC_Regular.ttf`, `HarmonyOS_Sans_SC_Medium.ttf`, and `HarmonyOS_Sans_SC_Bold.ttf`.
- License: **HarmonyOS Sans Fonts License Agreement** (Huawei's own agreement; not MIT, Apache-2.0, GPL, or an OSI-approved open-source license).
- Original agreement: [src/ECL.App/Fonts/HarmonyOS_Sans_LICENSE.txt](src/ECL.App/Fonts/HarmonyOS_Sans_LICENSE.txt).
- Provenance recorded by [docs/typography.md](docs/typography.md): the three font files were copied from the private Core repository's HarmonyOS Sans directory and are distributed unmodified.

The agreement expressly permits use, embedding, bundling, redistribution, and sale of unmodified font copies with software (excluding font software), subject to its conditions. It also requires a prominent notice in the software and retention of the copyright notice and agreement. It prohibits modifying the fonts and redistributing or selling them on a standalone basis. The agreement describes the grant as non-transferable and revocable.

ECL currently includes the original agreement in the application project and copies it to publish output; the About/typography UI identifies the font and its copyright. The font must **not** be relicensed as GPL-3.0-only or CC BY-SA 4.0. Downstream distributors reusing these font files must independently comply with Huawei's agreement; this inventory does not grant additional rights or remove its restrictions.

## 4. Microsoft .NET runtime in self-contained outputs

ECL targets .NET 10 and uses WPF/Windows Forms framework APIs. The release script publishes some components as self-contained, single-file Windows executables:

- `ECL.Bootstrapper`: self-contained single-file publish.
- `ECL.Uninstaller`: self-contained single-file publish.
- `ECL.Installer`: self-contained single-file publish.
- `ECL.App` and `ECL.LogHost`: self-contained or framework-dependent according to the release script's `-SelfContained` switch.

When a release includes the Windows .NET runtime / Windows Desktop runtime, the runtime distribution is subject to Microsoft's **.NET Library License** and the corresponding .NET third-party notices. This is distinct from the MIT license applying to .NET source/library NuGet packages. The runtime patch version is selected during publish and must be recorded for each release.

- [Microsoft .NET Library License](https://github.com/dotnet/runtime/blob/main/src/installer/pkg/LICENSE-MSFT.TXT)
- [.NET runtime third-party notices](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT)
- [.NET asset licensing model](https://github.com/dotnet/runtime/blob/main/docs/project/licensing-assets.md)

Release verification must confirm that the exact runtime license and third-party notices corresponding to the runtime pack used are preserved in the distributable package, including the standalone Installer/Bootstrapper/Uninstaller distribution path. Do not assume that a single-file executable makes these notice obligations disappear.

## 5. ECL-authored material and independent implementations — not third-party license entries

The following items were inspected and are **not** to be listed as third-party code/assets merely because they resemble, reference, or implement similar functionality to other products.

| ECL material | Classification | Reason |
| --- | --- | --- |
| `src/ECL.App/Themes/Brand.xaml` | ECL-authored visual work | The brand mark is expressed as original WPF vector geometry in the ECL repository. |
| `src/ECL.App/ECL.ico` | ECL-generated visual asset | The repository history records it as a multi-size ICO rendered from the existing ECL vector brand mark; it is not an imported icon pack. |\n| `docs/images/typography/before-home.png` and `after-home.png` | ECL documentation screenshots | They depict ECL's own UI before/after the typography change; they are project-generated documentation captures, not third-party artwork. |
| ECL WPF controls, page layouts, transitions, and UI styling | ECL implementation | No third-party UI component/icon package is referenced by the current project files for these elements. |
| `src/ECL.World/Semantic/nbt-semantics.json` | ECL-authored explanations over public format facts | The file explicitly identifies its explanatory text as project-authored and its source as Minecraft data-format facts. |
| `docs/shader-support/rules.json` and `docs/schematic-support/rules.json` | ECL-authored compatibility rules | These are ECL rule records that cite upstream product documentation; they are not the upstream mods' source code or binary assets. |
| `additions/vanilla-toolkit/data-template/samples/1.20.1/registry.json` | ECL-authored compact factual sample; provenance should be retained | The tracked file is a small curated set of identifiers/names, not a bundled Minecraft client, asset pack, or copied registry archive. Do not expand it by copying upstream datasets without a separate license review. |

HMCL/PCL2 appear as capability or product references in architecture documentation. The inspected public source tree and project dependency manifests do not show imported HMCL/PCL2 source code, binaries, or assets. Similarly, no direct source/resource/package dependency on Prism Launcher, AdGuard, or FluentCleaner was found in this snapshot. Studying a product, independently implementing a feature, or using public protocol/format facts does not by itself make that product's software license apply to ECL. If protected source expression, icons, images, fonts, or other assets are copied or adapted, the specific material must be reviewed and declared separately.

ECL's HTTP integrations with Mojang/Microsoft, Modrinth, and CurseForge are implemented in ECL code; no corresponding third-party SDK package was found in the current project files. Calling an API is not the same as redistributing its provider's SDK or source code. Content downloaded by users (Minecraft files, mods, modpacks, resource packs, shader packs, and similar materials) is not part of the ECL application license inventory merely because ECL can download or manage it; each downloaded work remains subject to its own rights and license.

## 6. Audit boundaries and required follow-up

The human-maintained tables above describe direct package references and tracked third-party assets. They are not a substitute for the resolved restore graph. The repository does not currently commit `packages.lock.json`; exact transitive versions therefore vary with the restore performed for each build and must be captured from the actual `project.assets.json` files.

The resolved restore graph is pinned in [`licenses/nuget-baseline.json`](licenses/nuget-baseline.json). CI compares each package ID, version, declared and reviewed license, copyright field, package hash, and notice-file list against that baseline. Legacy license metadata is accepted only through an explicit evidence record in [`licenses/package-review.json`](licenses/package-review.json); unknown or unreviewed expressions fail the check. Tracked visual material is pinned separately in [`licenses/visual-assets.json`](licenses/visual-assets.json), including its rights holder, source, license, evidence, and SHA-256; CI fails when a tracked visual file changes or appears without review.

The CI workflow now runs `scripts/export-third-party-license-audit.ps1` after restoring `ECL.sln`, preserves package-provided LICENSE/NOTICE/COPYING/PATENTS files, and uploads the generated `nuget-license-audit.json` / `.md` as a workflow artifact. `scripts/check-ecl-license-markers.ps1` also rejects obsolete GPL identifiers in ECL source and shared build metadata. See the [CI workflow](.github/workflows/ci.yml) and [audit exporter](scripts/export-third-party-license-audit.ps1). The first run for the migration commit is tracked at [GitHub Actions](https://github.com/hellokug2699/Ender-Craft-Launcher/actions/runs/46824622463).

`build/pack-release.ps1` adds the project and third-party notices, the resolved NuGet report and notice files, and the exact local SDK runtime `LICENSE.txt` / `ThirdPartyNotices.txt` to the ECL Package and embedded installer media whenever a self-contained build is made. The same exact runtime notices are embedded in the self-contained Installer, Bootstrapper and Uninstaller binaries. Installer exposes them through **许可证与通知** with an offline save action; Bootstrapper and Uninstaller expose them through `--notices`. The release smoke test executes both CLI paths and checks the embedded runtime notice, so a standalone user does not need a second release asset or network access to retain the notices. The package produced from a new commit still requires the normal post-publication anonymous audit before that specific release can be marked verified.

Before declaring the audit complete, the release process must:

1. Restore each publish project for each supported RID and capture the resolved package graph (including transitive packages and exact versions).
2. Capture test/build tool dependency graphs separately from runtime dependencies.
3. Inspect the actual `*.deps.json` files and published output for the App, LogHost, Installer, Bootstrapper, and Uninstaller.
4. Record each resolved package's license expression and preserve any package-specific copyright/NOTICE files; do not assume every package from one vendor shares the same license.
5. Preserve the exact Microsoft .NET runtime license and third-party notices for the runtime patch bundled in each self-contained release.
6. Verify that the HarmonyOS Sans font files remain unmodified and that the Huawei agreement accompanies every distribution containing them.
7. Re-run this inventory whenever package versions, publish modes, RIDs, fonts, icons, rule/data assets, or release contents change.

Unknown or unresolved transitive components must remain marked as unknown and must not be silently represented as covered by the license of their parent package.
