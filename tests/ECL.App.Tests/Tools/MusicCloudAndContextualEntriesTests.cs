// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.App.Shell;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.Deployment;
using Ecl.Minecraft.Instances;
using Xunit;

namespace Ecl.App.Tests.Tools;

/// <summary>
/// 覆盖本次 4 项用户反馈的关键回归：
/// 1) 全局流体云音乐播放器胶囊状态与控制；
/// 2) 音乐播放器扩展安装态同步与 ABA 按钮可点击/可选能力授权引导；
/// 3) 工具中心状态热刷新与实例上下文预选（IInstanceScopedToolPage）。
/// </summary>
public sealed class MusicCloudAndContextualEntriesTests
{
    [Fact]
    public async Task MusicCloudReflectsLivePlaybackControlsAndAdditionStateChanges()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var audio = new FakeCoreAudioPlaybackService();
        var additions = new ReactiveAdditionsService();
        using var cloud = new MusicCloudViewModel(localizer, audio, additions);

        Assert.False(cloud.IsInstalled);
        Assert.False(cloud.IsPlaying);
        Assert.Equal(localizer.Get("music.cloud.pillIdle"), cloud.PillText);

        additions.SetInstalled("ecl.music-player", enabled: true);
        Assert.True(cloud.IsInstalled);
        Assert.Equal(localizer.Get("music.cloud.state.stopped"), cloud.StateBadgeText);

        audio.Publish(new CoreAudioPlaybackSnapshot(
            "playing",
            "C418 - Sweden",
            0.65,
            30_000,
            120_000,
            true,
            CanPrevious: true,
            CanNext: true,
            QueueCount: 3,
            QueueIndex: 1));
        Assert.True(cloud.IsPlaying);
        Assert.True(cloud.CanSeek);
        Assert.True(cloud.CanPrevious);
        Assert.True(cloud.CanNext);
        Assert.Equal("2 / 3", cloud.QueueBadgeText);
        Assert.Equal("C418 - Sweden", cloud.PillText);
        Assert.Equal("00:30 / 02:00", cloud.TimeText);
        Assert.Equal(25.0, cloud.ProgressPercent);
        Assert.Equal(65.0, cloud.VolumePercent);
        Assert.Equal("⏸", cloud.PlayPauseSymbol);

        cloud.ProgressPercent = 50;
        Assert.Equal(60_000, audio.LastSeekPositionMs);

        await cloud.NextTrackCommand.ExecuteAsync(null);
        Assert.Equal(1, audio.NextTrackCount);

        await cloud.PreviousTrackCommand.ExecuteAsync(null);
        Assert.Equal(1, audio.PreviousTrackCount);

        await cloud.TogglePlayPauseCommand.ExecuteAsync(null);
        Assert.True(cloud.IsPaused);
        Assert.False(cloud.IsPlaying);
        Assert.Equal("▶", cloud.PlayPauseSymbol);

        await cloud.TogglePlayPauseCommand.ExecuteAsync(null);
        Assert.True(cloud.IsPlaying);

        cloud.VolumePercent = 40;
        Assert.Equal(0.4, audio.LastRequestedVolume, precision: 2);

        await cloud.StopCommand.ExecuteAsync(null);
        Assert.False(cloud.IsActivePlayback);

        var openedPlayer = false;
        cloud.OpenMusicPlayer = () => openedPlayer = true;
        cloud.IsPopoverOpen = true;
        cloud.OpenPlayerPageCommand.Execute(null);
        Assert.True(openedPlayer);
        Assert.False(cloud.IsPopoverOpen);
    }

    [Fact]
    public async Task MusicPlayerAbaButtonGuidesMissingInstallAndGrantsOptionalCapability()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var featureService = new StubAdditionFeatureService();
        var audio = new FakeCoreAudioPlaybackService();
        var instances = new FakeInstanceService();
        instances.Instances.Add(new GameInstance
        {
            Id = "demo-1201",
            Name = "Demo 1.20.1",
            GameVersion = "1.20.1",
            VersionId = "1.20.1",
            Loader = "fabric",
        });
        var additions = new ReactiveAdditionsService();
        var dialogs = new AlwaysConfirmDialogService();

        var page = new MusicPlayerPageViewModel(
            instances,
            featureService,
            audio,
            localizer,
            javaSelection: null,
            additionsService: additions,
            dialogs: dialogs);
        var openedManagement = false;
        page.OpenAdditionsManagement = () => openedManagement = true;

        await page.ActivateAsync();
        Assert.False(page.IsReady);
        Assert.True(page.CanClickInstallAba);

        // 未安装扩展时点击 ABA 按钮不会静默失效，而是明确引导至扩展管理。
        await page.InstallRecommendedAbaCommand.ExecuteAsync(null);
        Assert.True(openedManagement);
        Assert.Contains("音乐播放器", page.Status, StringComparison.Ordinal);

        // 模拟已安装但尚未授予可选音频桥接能力 ecl.minecraft.audio-bridge。
        additions.SetInstalled("ecl.music-player", enabled: true);
        featureService.States["ecl.music-player"] = new AdditionFeatureState(true, true, true, "0.9.4", null, [])
        {
            GrantedCapabilities = ["ecl.audio.playback"],
        };
        featureService.CommandResults[("ecl.music-player", "bridge.configure")] = Result<string?>.Ok(
            """{"configured":true,"enabled":true,"message":"Audio Bridge Agent 已成功配置。"}""");

        await page.ActivateAsync();
        Assert.True(page.IsReady);
        Assert.False(page.IsAudioBridgeGranted);
        Assert.Contains("游戏内音频桥接", page.AbaActionNotice, StringComparison.Ordinal);
        Assert.True(page.CanClickInstallAba);

        await page.InstallRecommendedAbaCommand.ExecuteAsync(null);
        Assert.Contains("ecl.minecraft.audio-bridge", additions.GrantedCapabilities);
        Assert.Contains("Audio Bridge Agent", page.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolsViewModelRefreshesSelectedToolOnAdditionsStateChangeAndFocusesInstance()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var additions = new ReactiveAdditionsService();
        var scopedPage = new StubScopedToolPage();
        var catalog = new StubToolsCatalog(
        [
            new ToolsCenterTool(
                "nbt-explorer-addition",
                "NBT",
                "desc",
                localizer.Get("tools.entry.status.addition"),
                "note",
                scopedPage,
                () => scopedPage.ActivateAsync()),
        ]);

        var tools = new ToolsViewModel(additions, catalog, localizer);
        await tools.OpenToolByKeyAsync("nbt-explorer-addition", "inst-42");

        Assert.NotNull(tools.SelectedTool);
        Assert.Equal("inst-42", scopedPage.FocusedInstanceId);
        var beforeActivations = scopedPage.ActivationCount;

        // 在设置 → 扩展管理安装/启用扩展后，已打开的工具页必须立即刷新安装状态。
        additions.SetInstalled("ecl.nbt-explorer", enabled: true);
        await Task.Delay(50);

        Assert.True(scopedPage.ActivationCount > beforeActivations);
    }

    private sealed class StubToolsCatalog(IReadOnlyList<ToolsCenterTool> entries) : IToolsCenterCatalog
    {
        public IReadOnlyList<ToolsCenterTool> GetTools() => entries;
    }

    private sealed class StubScopedToolPage : IInstanceScopedToolPage
    {
        public int ActivationCount { get; private set; }

        public string? FocusedInstanceId { get; private set; }

        public Task ActivateAsync()
        {
            ActivationCount++;
            return Task.CompletedTask;
        }

        public void FocusInstance(string instanceId) => FocusedInstanceId = instanceId;
    }

    private sealed class StubAdditionFeatureService : IAdditionFeatureService
    {
        public Dictionary<string, AdditionFeatureState> States { get; } = new(StringComparer.Ordinal);

        public Dictionary<(string AdditionId, string Command), Result<string?>> CommandResults { get; } = [];

        public Task<Result<AdditionFeatureState>> GetStateAsync(
            AdditionId id,
            CancellationToken cancellationToken = default)
        {
            var state = States.TryGetValue(id.Value, out var found)
                ? found
                : new AdditionFeatureState(false, false, false, null, null, []);
            return Task.FromResult(Result<AdditionFeatureState>.Ok(state));
        }

        public Task<Result<string?>> ExecuteCommandAsync(
            AdditionId id,
            string command,
            string? payload = null,
            CancellationToken cancellationToken = default)
        {
            var result = CommandResults.TryGetValue((id.Value, command), out var found)
                ? found
                : Result<string?>.Fail("stub.missing", $"No stub for {id.Value}/{command}");
            return Task.FromResult(result);
        }

        public Task<Result<byte[]>> ReadDataFileAsync(
            AdditionId id,
            string relativePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<byte[]>.Fail("stub.missing", relativePath));
    }

    private sealed class FakeCoreAudioPlaybackService : ICoreAudioPlaybackService
    {
        private CoreAudioPlaybackSnapshot _snapshot = new("stopped", null, 0.8, 0, 0, false);

        public double LastRequestedVolume { get; private set; } = 0.8;

        public long LastSeekPositionMs { get; private set; }

        public int NextTrackCount { get; private set; }

        public int PreviousTrackCount { get; private set; }

        public event EventHandler<CoreAudioPlaybackSnapshot>? StateChanged;

        public CoreAudioPlaybackSnapshot GetSnapshot() => _snapshot;

        public void Publish(CoreAudioPlaybackSnapshot snapshot)
        {
            _snapshot = snapshot;
            StateChanged?.Invoke(this, snapshot);
        }

        public Task<Result<string>> ExecuteAsync(
            AdditionId caller,
            string action,
            string? resolvedAbsoluteAudioPath,
            double? volume,
            long? positionMs,
            string? trackTitle,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Ok("{}"));

        public Task<Result<CoreAudioPlaybackSnapshot>> QuickPauseAsync(CancellationToken cancellationToken = default)
        {
            Publish(_snapshot with { State = "paused" });
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }

        public Task<Result<CoreAudioPlaybackSnapshot>> QuickResumeAsync(CancellationToken cancellationToken = default)
        {
            Publish(_snapshot with { State = "playing" });
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }

        public Task<Result<CoreAudioPlaybackSnapshot>> QuickStopAsync(CancellationToken cancellationToken = default)
        {
            Publish(_snapshot with { State = "stopped", PositionMs = 0 });
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }

        public Task<Result<CoreAudioPlaybackSnapshot>> SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
        {
            LastRequestedVolume = volume;
            Publish(_snapshot with { Volume = volume });
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }

        public Task<Result<CoreAudioPlaybackSnapshot>> SeekAsync(long positionMs, CancellationToken cancellationToken = default)
        {
            LastSeekPositionMs = positionMs;
            Publish(_snapshot with { PositionMs = positionMs });
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }

        public Task<Result<CoreAudioPlaybackSnapshot>> NextTrackAsync(CancellationToken cancellationToken = default)
        {
            NextTrackCount++;
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }

        public Task<Result<CoreAudioPlaybackSnapshot>> PreviousTrackAsync(CancellationToken cancellationToken = default)
        {
            PreviousTrackCount++;
            return Task.FromResult(Result<CoreAudioPlaybackSnapshot>.Ok(_snapshot));
        }
    }

    private sealed class ReactiveAdditionsService : IAdditionsService
    {
        private readonly List<InstalledAddition> _installed = [];

        public List<string> GrantedCapabilities { get; } = [];

        public event EventHandler? StateChanged;

        public void SetInstalled(string id, bool enabled)
        {
            _installed.RemoveAll(item => string.Equals(item.Id.Value, id, StringComparison.Ordinal));
            _installed.Add(new InstalledAddition(
                AdditionId.Parse(id),
                AdditionType.Feature,
                ReleaseVersion.Parse("0.9.4"),
                $"additions/{id}",
                null,
                enabled,
                null,
                [],
                DateTimeOffset.UtcNow));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public AdditionStateLoad LoadState() =>
            new(new InstalledAdditionsDocument { Additions = [.. _installed] }, false, null);

        public Task<Result<AdditionCatalogSnapshot>> GetCatalogAsync(
            bool refresh = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionCatalogSnapshot>.Fail("not.implemented", "stub"));

        public Task<Result<AdditionInstallPlan>> CreatePlanAsync(
            IReadOnlyList<AdditionId> targets,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionInstallPlan>.Fail("not.implemented", "stub"));

        public Task<Result<AdditionConsentPrompt>> CreateConsentPromptAsync(
            AdditionInstallPlan plan,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionConsentPrompt>.Fail("not.implemented", "stub"));

        public Task<Result> ApplyPlanAsync(
            AdditionInstallPlan plan,
            AdditionConsentDecision? decision = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("not.implemented", "stub"));

        public Task<Result<IReadOnlyList<AdditionCapabilityState>>> GetCapabilityStatesAsync(
            AdditionId id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<IReadOnlyList<AdditionCapabilityState>>.Fail("not.implemented", "stub"));

        public Task<Result> RevokeCapabilityAsync(
            AdditionId id,
            string capabilityId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("not.implemented", "stub"));

        public Task<Result> GrantCapabilityAsync(
            AdditionId id,
            string capabilityId,
            CancellationToken cancellationToken = default)
        {
            GrantedCapabilities.Add(capabilityId);
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Result.Ok());
        }

        public Task<Result> SetEnabledAsync(
            AdditionId id,
            bool enabled,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("not.implemented", "stub"));

        public Task<Result> UninstallAsync(
            AdditionId id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Fail("not.implemented", "stub"));

        public Task<Result<InstalledAddition>> RollbackAsync(
            AdditionId id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<InstalledAddition>.Fail("not.implemented", "stub"));
    }

    private sealed class AlwaysConfirmDialogService : IDialogService
    {
        public bool Confirm(
            string title,
            string message,
            string? acknowledgementToken = null,
            ConfirmationKind kind = ConfirmationKind.Mandatory) => true;

        public InstanceDeletionChoice ChooseInstanceDeletion(string title, string message, bool canDeleteManagedData) =>
            InstanceDeletionChoice.Cancel;

        public void ShowInfo(string title, string message)
        {
        }

        public void ShowError(string title, string message)
        {
        }

        public string? PickOpenFile(string title, string filter) => null;

        public IReadOnlyList<string> PickOpenFiles(string title, string filter) => [];

        public string? PickSaveFile(string title, string filter, string? defaultFileName = null) => null;

        public string? PickFolder(string title) => null;

        public bool OpenUrl(string url) => false;
    }
}
