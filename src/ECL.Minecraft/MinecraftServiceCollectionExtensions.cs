// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Configuration;
using Ecl.Core;
using Ecl.Core.Storage;
using Ecl.Diagnostics;
using Ecl.Java;
using Ecl.Minecraft.Content;
using Ecl.Minecraft.CurseForge;
using Ecl.Minecraft.Diagnostics;
using Ecl.Minecraft.Engine.Files;
using Ecl.Minecraft.Engine.Identity;
using Ecl.Minecraft.Engine.Inventory;
using Ecl.Minecraft.Engine.Lifecycle;
using Ecl.Minecraft.Engine.Snapshots;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Eula;
using Ecl.Minecraft.Export;
using Ecl.Minecraft.GitHub;
using Ecl.Minecraft.Install;
using Ecl.Minecraft.Instances;
using Ecl.Minecraft.Java;
using Ecl.Minecraft.Launch;
using Ecl.Minecraft.Launch.Steps;
using Ecl.Minecraft.Loaders;
using Ecl.Minecraft.Modrinth;
using Ecl.Minecraft.Mods;
using Ecl.Minecraft.Network;
using Ecl.Minecraft.News;
using Ecl.Minecraft.Performance;
using Ecl.Minecraft.Schematics;
using Ecl.Minecraft.Screenshots;
using Ecl.Minecraft.Security;
using Ecl.Minecraft.Storage;
using Ecl.Minecraft.Versions;
using Ecl.Minecraft.World;
using Ecl.Sessions;
using Ecl.World.Diagnostics;
using Ecl.World.Recent;
using Ecl.World.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ecl.Minecraft;

public static class MinecraftServiceCollectionExtensions
{
    public static IServiceCollection AddEclMinecraft(this IServiceCollection services)
    {
        services.AddEclSessions();
        services.AddSingleton<IOptionProvider, MinecraftOptionsProvider>();
        services.AddSingleton<IJavaSearchRootProvider, SettingsJavaSearchRootProvider>();
        services.AddSingleton<IInstanceStore, FileSystemInstanceStore>();
        services.AddSingleton<InstanceIdentityService>();
        services.AddSingleton<InstanceFileAccessService>();
        services.AddSingleton<IInstanceInventoryService, InstanceInventoryScanner>();
        services.AddSingleton<IInstanceWriteGate, InstanceWriteGate>();
        services.AddSingleton<InstanceDataGeneration>();
        services.AddSingleton<IInstancePathPolicy, InstancePathPolicy>();
        services.AddSingleton<IInstanceOwnershipClassifier, InstanceOwnershipClassifier>();
        services.AddSingleton<IInstanceActivityGuard, InstanceActivityGuard>();
        services.AddSingleton<IInstanceLifecycleLock, InstanceLifecycleLock>();
        services.AddSingleton<InstanceLifecycleJournalStore>();
        services.AddSingleton<IInstanceDeletionService, InstanceDeletionService>();
        services.AddSingleton<IInstanceRelocationService, InstanceRelocationService>();
        services.AddSingleton<IInstanceMoveService, InstanceMoveService>();
        services.AddSingleton<IInstanceReconfigureService, InstanceReconfigureService>();
        services.AddSingleton<IInstanceLifecycleRecoveryService, InstanceLifecycleRecoveryService>();
        services.AddSingleton<InstanceTransactionCoordinator>();
        services.AddSingleton<IInstanceTransactionService>(provider =>
            provider.GetRequiredService<InstanceTransactionCoordinator>());
        services.AddSingleton<SharedJsonTransactionCoordinator>();
        services.AddSingleton<ISharedJsonTransactionService>(provider =>
            provider.GetRequiredService<SharedJsonTransactionCoordinator>());
        services.AddSingleton<InstanceSnapshotService>();
        services.AddSingleton<IInstanceSnapshotService>(provider =>
            provider.GetRequiredService<InstanceSnapshotService>());
        services.AddSingleton<ISnapshotMaintenanceService>(provider =>
            provider.GetRequiredService<InstanceSnapshotService>());
        services.AddSingleton<ISnapshotProtectionService>(provider =>
            provider.GetRequiredService<InstanceSnapshotService>());
        services.AddSingleton<IInstanceService, InstanceService>();
        services.AddSingleton<IExternalInstanceImportService, ExternalInstanceImportService>();
        services.AddSingleton<IInstanceSourceActivityProbe, InstanceSourceActivityProbe>();
        services.AddSingleton<IVersionResolver, VersionResolver>();
        services.AddSingleton<IVersionCatalog, MojangVersionCatalog>();
        services.AddSingleton<IVersionDownloadSizeEstimator, VersionDownloadSizeEstimator>();
        services.AddSingleton<SystemProcessLauncher>();
        services.AddSingleton<LogHostProcessLauncher>();
        services.AddSingleton<IProcessLauncher, HybridProcessLauncher>();
        services.AddSingleton<ILoaderCatalog, LoaderCatalog>();
        services.AddSingleton<IForgeProcessorRunner, ForgeProcessorRunner>();
        services.AddSingleton<VanillaInstallService>();
        services.AddSingleton<IVersionInstallService>(provider =>
            provider.GetRequiredService<VanillaInstallService>());
        services.AddSingleton<IInstanceConfigurationInstaller>(provider =>
            provider.GetRequiredService<VanillaInstallService>());
        services.AddSingleton<IJavaSelectionService, JavaSelectionService>();
        services.AddSingleton<IJavaRequirementProvider, ModJavaRequirementProvider>();
        services.AddSingleton<IMemoryAllocationService, MemoryAllocationService>();

        // Java 管理页的卸载安全探测：实例固定引用与活动游戏会话由本层提供，
        // 领域层（ECL.Java）只负责所有权校验与文件删除。
        services.AddSingleton<IJavaRuntimeUsageProvider, InstanceJavaRuntimeUsageProvider>();
        services.AddSingleton<IEulaService, FileEulaService>();
        services.AddSingleton<IModService, ModService>();
        services.AddSingleton<IModDependencyInstaller, ModDependencyInstaller>();
        services.AddSingleton<IModpackService, ModpackService>();
        services.AddSingleton<ICurseForgeClient, CurseForgeClient>();
        services.AddSingleton<ICurseForgeInstallRecordStore, CurseForgeInstallRecordStore>();
        services.AddSingleton<ICurseForgeService, CurseForgeService>();
        services.AddSingleton<IModrinthClient, ModrinthClient>();
        services.AddSingleton<IContentSearchService, ContentSearchService>();
        services.AddSingleton<IContentVersionCatalog, ContentVersionCatalog>();
        services.AddSingleton<IDependencyResolver, DependencyResolver>();
        services.AddSingleton<IContentInstallPlanner, ContentInstallPlanner>();
        services.AddSingleton<IContentPlanExecutor, ContentPlanExecutor>();
        services.AddSingleton<IInstanceContentUpdatePolicyService, InstanceContentUpdatePolicyService>();
        services.AddSingleton<IContentUpdateService, ContentUpdateService>();
        services.AddSingleton<IContentBatchUpdateService, ContentBatchUpdateService>();
        services.AddSingleton<IContentInstallService, ContentInstallService>();
        services.AddSingleton<IContentPackService, ContentPackService>();
        services.AddSingleton<IDatapackService, DatapackService>();
        services.AddSingleton<IShaderSupportService, ShaderSupportService>();
        services.AddSingleton<IScreenshotService, ScreenshotService>();
        services.AddSingleton<ISchematicService, SchematicService>();
        services.AddSingleton<ISchematicSupportService, SchematicSupportService>();
        services.AddSingleton<IVersionNewsService, MojangVersionNewsService>();
        services.AddSingleton<ICrashReportService, CrashReportService>();
        services.AddSingleton<IDiagnosticPackageService, DiagnosticPackageService>();
        services.AddSingleton<IInstanceExportService, InstanceExportService>();
        services.AddSingleton<IThreatProtectionService, ThreatProtectionService>();
        services.AddSingleton<IProcessMetricsProbe, ProcessMetricsProbe>();
        services.AddSingleton<IGameTelemetryProbe, JsonLinesGameTelemetryProbe>();
        services.AddSingleton<IPerformanceMonitorService, PerformanceMonitorService>();
        services.AddSingleton<IJfrProcessInspector, JfrProcessInspector>();
        services.AddSingleton<IJfrToolLocator, JfrToolLocator>();
        services.AddSingleton<IJfrCommandRunner, SystemJfrCommandRunner>();
        services.AddSingleton<IProfilerBackend, JfrProfilerBackend>();
        services.AddSingleton<ProfilerSessionManager>();
        services.AddSingleton<ProfilerSessionCoordinator>();
        services.AddSingleton<IGameTickTelemetryCollector, MinecraftJfrTickTelemetryCollector>();
        services.AddSingleton<INetworkPathProvider, SettingsNetworkPathProvider>();
        services.AddSingleton<INetworkProbe, HttpNetworkProbe>();
        services.AddSingleton<INetworkDiagnosticsService, NetworkDiagnosticsService>();
        services.AddSingleton<IGitHubApiTransport, HttpGitHubApiTransport>();
        services.AddSingleton<IGitHubCredentialStore, WindowsDpapiGitHubCredentialStore>();
        services.AddSingleton<GitHubAppAuthService>();
        services.AddSingleton<IGitHubAuthService>(provider => provider.GetRequiredService<GitHubAppAuthService>());
        services.AddSingleton<IGitHubTokenStore>(provider => new GitHubAuthTokenStore(provider.GetRequiredService<IGitHubAuthService>()));
        services.AddSingleton<GitHubApiClient>();
        services.AddSingleton<StorageAnalysisService>();
        services.AddSingleton<StorageCleanupService>();
        services.AddSingleton<IStorageInventoryService, StorageInventoryService>();
        services.AddSingleton<ServerPingService>();
        services.AddSingleton<WorldDiagnosticsParser>();
        services.AddSingleton(provider => new RecentAccessStore(
            Path.Combine(provider.GetRequiredService<IAppPaths>().ConfigDirectory, "recent-access.json")));
        services.AddSingleton(provider => new DiagnosticReportStore(
            Path.Combine(provider.GetRequiredService<IAppPaths>().ConfigDirectory, "diagnostics")));
        services.AddSingleton<WorldWorkbenchService>();

        // F-10 本地诊断：引擎与历史存储只读本地会话证据；用 TryAdd 避免与宿主重复注册冲突。
        services.TryAddSingleton<DiagnosticEngine>();
        services.TryAddSingleton(_ => new DiagnosticInputLoader());
        services.TryAddSingleton(provider => new DiagnosticHistoryStore(
            Path.Combine(provider.GetRequiredService<IAppPaths>().ConfigDirectory, "diagnostics")));
        // F-10 S4/S9：会话 manifest 与 Mod 关系事实源各注册一次；TryAddEnumerable 按实现类型去重。
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDiagnosticFactSource, SessionFactSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDiagnosticFactSource, ModRelationshipFactSource>());
        services.TryAddSingleton<IDiagnosticWorldFactSource, WorldEventFactSource>();
        services.TryAddSingleton<IDiagnosticAnalysisService, DiagnosticAnalysisService>();

        services.AddSingleton<ILaunchStep, ValidateInstanceStep>();
        services.AddSingleton<ILaunchStep, ResolveJavaStep>();
        services.AddSingleton<ILaunchStep, ResolveVersionStep>();
        services.AddSingleton<ILaunchStep, ValidateGameFilesStep>();
        services.AddSingleton<ILaunchStep, ExtractNativesStep>();
        services.AddSingleton<ILaunchStep, EnsureEulaStep>();
        services.AddSingleton<IAuthlibInjectorService, AuthlibInjectorService>();
        services.AddSingleton<ILaunchStep, AuthlibInjectorStep>();
        services.AddSingleton<ILaunchStep, AudioBridgeLaunchStep>();
        services.AddSingleton<ILaunchStep, BuildCommandStep>();
        services.AddSingleton<ILaunchStep, SecurityGateStep>();
        services.AddSingleton<ILaunchStep, StartGameStep>();
        services.AddSingleton<ILaunchStatusStore, LaunchStatusStore>();
        services.AddSingleton<ILaunchService, LaunchService>();

        return services;
    }
}
