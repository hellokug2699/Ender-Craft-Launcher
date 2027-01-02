// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core;
using Ecl.Core.Localization;
using Ecl.VanillaToolkit;

namespace Ecl.App.ViewModels;

/// <summary>
/// 工具中心「原版工具数据」原生页（P1 优先级 2）。页面只在已安装并启用
/// <c>ecl.vanilla-toolkit-data</c> 时，通过受控 <see cref="IAdditionFeatureService"/> 读取并校验数据包，
/// 再交给官方数据加载/查询实现呈现结构化结果；未安装或校验失败都如实显示，不猜测数据内容。
/// </summary>
public sealed partial class VanillaToolkitPageViewModel : ObservableObject
{
    public static readonly AdditionId DataAdditionId = AdditionId.Parse("ecl.vanilla-toolkit-data");

    private readonly IAdditionFeatureService _additions;
    private readonly ILocalizer _localizer;
    private LoadedVanillaDataPack? _pack;
    private RegistryQueryService? _queryService;

    public VanillaToolkitPageViewModel(IAdditionFeatureService additions, ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(localizer);
        _additions = additions;
        _localizer = localizer;
        Kinds =
        [
            new KindOption(string.Empty, localizer.Get("additions.toolkit.kind.all")),
            new KindOption("block", localizer.Get("additions.toolkit.kind.block")),
            new KindOption("item", localizer.Get("additions.toolkit.kind.item")),
            new KindOption("biome", localizer.Get("additions.toolkit.kind.biome")),
            new KindOption("entity", localizer.Get("additions.toolkit.kind.entity")),
        ];
        _selectedKind = Kinds[0];
        _availabilityText = localizer.Get("tools.additions.status.loading");
        _status = string.Empty;
        RefreshCommandTemplates();
    }

    /// <summary>打开设置中心「扩展管理」并定位到本扩展（由 Shell 注入）。</summary>
    public Action? OpenAdditionsManagement { get; set; }

    [RelayCommand]
    private void ManageAdditions() => OpenAdditionsManagement?.Invoke();

    public ObservableCollection<RegistryResultRow> Results { get; } = [];

    public ObservableCollection<VanillaToolkitCalculators.CommandTemplate> CommandTemplates { get; } = [];

    public IReadOnlyList<KindOption> Kinds { get; }

    [ObservableProperty]
    private KindOption? _selectedKind;

    [ObservableProperty]
    private string _queryText = string.Empty;

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private bool _showInstallHint;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _availabilityText;

    [ObservableProperty]
    private string _versionText = string.Empty;

    [ObservableProperty]
    private string _dataVersionText = string.Empty;

    [ObservableProperty]
    private string _minecraftVersionText = string.Empty;

    [ObservableProperty]
    private string _entryCountText = string.Empty;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private bool _hasResults;

    [ObservableProperty]
    private bool _showNoResults;

    // 离线原版计算器与指令辅助状态（ADR 0040：纯本地结构化工具，显式标注适用版本与精确性）。
    [ObservableProperty]
    private string _coordXText = "0";

    [ObservableProperty]
    private string _coordYText = "64";

    [ObservableProperty]
    private string _coordZText = "0";

    [ObservableProperty]
    private bool _coordFromNether;

    [ObservableProperty]
    private string _coordinateResultText = string.Empty;

    [ObservableProperty]
    private string _xpFromLevelText = "0";

    [ObservableProperty]
    private string _xpToLevelText = "30";

    [ObservableProperty]
    private string _xpResultText = string.Empty;

    [ObservableProperty]
    private string _anvilTargetWorkText = "0";

    [ObservableProperty]
    private string _anvilSacrificeWorkText = "0";

    [ObservableProperty]
    private string _anvilBaseCostText = "4";

    [ObservableProperty]
    private bool _anvilRename;

    [ObservableProperty]
    private string _anvilEnchantmentsText = "sharpness, mending";

    [ObservableProperty]
    private string _anvilResultText = string.Empty;

    [ObservableProperty]
    private string _commandVersionText = "1.20.1";

    public async Task ActivateAsync()
    {
        Results.Clear();
        HasResults = false;
        ShowNoResults = false;
        _pack = null;
        _queryService = null;
        IsReady = false;
        ShowInstallHint = false;
        Status = _localizer.Get("tools.additions.status.loading");

        Result<AdditionFeatureState> state;
        try
        {
            state = await _additions.GetStateAsync(DataAdditionId).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            state = Result<AdditionFeatureState>.Fail("additions.state_unreadable", exception.Message);
        }

        if (!state.IsSuccess)
        {
            AvailabilityText = _localizer.Get("additions.page.state.stateCorrupt");
            Status = _localizer.Get("additions.page.stateFailed", state.Error?.Message ?? "error");
            return;
        }

        var value = state.Value!;
        AvailabilityText = AdditionAvailabilityText.Describe(value, _localizer);
        VersionText = value.Version is null ? string.Empty : _localizer.Get("additions.page.version", value.Version);
        if (!value.IsReady)
        {
            ShowInstallHint = true;
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        IsBusy = true;
        try
        {
            Status = _localizer.Get("additions.toolkit.status.loading");
            var loaded = await LoadInstalledPackAsync().ConfigureAwait(true);
            if (!loaded.IsSuccess)
            {
                Status = _localizer.Get("additions.toolkit.status.failed", loaded.Error?.Message ?? "error");
                return;
            }

            _pack = loaded.Value!;
            _queryService = new RegistryQueryService(_pack, _pack.Manifest.MinecraftVersions[0]);
            IsReady = true;
            DataVersionText = _localizer.Get("additions.toolkit.dataVersion", _pack.Manifest.DataVersion);
            MinecraftVersionText = _localizer.Get("additions.toolkit.minecraftVersion", string.Join(", ", _pack.Manifest.MinecraftVersions));
            EntryCountText = _localizer.Get("additions.toolkit.entryCount", _pack.Registry.Count);
            CommandVersionText = _pack.Manifest.MinecraftVersions[0];
            RefreshCommandTemplates();
            Status = _localizer.Get(
                "additions.toolkit.status.ready",
                _pack.Manifest.MinecraftVersions[0],
                _pack.Registry.Count);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task QueryAsync()
    {
        if (!IsReady || _queryService is null)
        {
            Status = _localizer.Get("additions.page.notReadyAction");
            return;
        }

        if (string.IsNullOrWhiteSpace(QueryText))
        {
            Status = _localizer.Get("additions.toolkit.query.empty");
            return;
        }

        var kind = string.IsNullOrWhiteSpace(SelectedKind?.Value) ? null : SelectedKind!.Value;
        var result = _queryService.Query(QueryText, kind, _localizer.Culture.Name);
        Results.Clear();
        if (!result.IsSuccess)
        {
            Status = _localizer.Get("additions.toolkit.query.failed", result.Error?.Message ?? "error");
            HasResults = false;
            ShowNoResults = false;
            return;
        }

        foreach (var item in result.Value!.Results)
        {
            Results.Add(new RegistryResultRow(
                item.Entry.Id,
                RegistryQueryService.DisplayName(item.Entry, _localizer.Culture.Name),
                _localizer.Get($"additions.toolkit.kind.{item.Entry.Kind}"),
                MatchText(item.Match),
                QualityText(item.Quality),
                item.SourceId ?? string.Empty));
        }

        HasResults = Results.Count > 0;
        ShowNoResults = Results.Count == 0;
        Status = Results.Count == 0
            ? _localizer.Get("additions.toolkit.query.noResults")
            : _localizer.Get("additions.toolkit.query.resultCount", Results.Count);
        await Task.CompletedTask.ConfigureAwait(true);
    }

    [RelayCommand]
    private void CalculateCoordinates()
    {
        if (!int.TryParse(CoordXText.Trim(), out var x) ||
            !int.TryParse(CoordYText.Trim(), out var y) ||
            !int.TryParse(CoordZText.Trim(), out var z))
        {
            CoordinateResultText = _localizer.Get("additions.toolkit.calc.invalidNumber");
            return;
        }

        var result = VanillaToolkitCalculators.CalculateCoordinates(x, y, z, CoordFromNether);
        CoordinateResultText =
            $"主世界 ({result.OverworldX}, {result.InputY}, {result.OverworldZ}) ↔ 下界 ({result.NetherX}, {result.InputY}, {result.NetherZ})\n" +
            $"区块 ({result.ChunkX}, {result.ChunkZ}) · 区块内 ({result.LocalChunkX}, {result.LocalChunkZ}) · Region {result.RegionFileName}\n" +
            $"{result.VersionScope} · {result.AccuracyNote}";
    }

    [RelayCommand]
    private void CalculateExperience()
    {
        if (!int.TryParse(XpFromLevelText.Trim(), out var from) ||
            !int.TryParse(XpToLevelText.Trim(), out var to) ||
            from < 0 ||
            to < 0)
        {
            XpResultText = _localizer.Get("additions.toolkit.calc.invalidNumber");
            return;
        }

        var result = VanillaToolkitCalculators.CalculateExperience(from, to);
        XpResultText =
            $"当前等级 {result.Level}（累计 {result.TotalExperienceAtLevel:N0} XP，升至下一级需 {result.ExperienceForNextLevel:N0} XP）\n" +
            $"与目标等级 {result.TargetLevel} 相差 {result.DeltaExperience:N0} XP\n" +
            $"{result.VersionScope} · {result.AccuracyNote}";
    }

    [RelayCommand]
    private void CalculateAnvil()
    {
        if (!int.TryParse(AnvilTargetWorkText.Trim(), out var left) ||
            !int.TryParse(AnvilSacrificeWorkText.Trim(), out var right) ||
            !int.TryParse(AnvilBaseCostText.Trim(), out var baseCost) ||
            left < 0 || right < 0 || baseCost < 0)
        {
            AnvilResultText = _localizer.Get("additions.toolkit.calc.invalidNumber");
            return;
        }

        var enchants = (AnvilEnchantmentsText ?? string.Empty)
            .Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        var result = VanillaToolkitCalculators.CalculateAnvil(left, right, baseCost, AnvilRename, enchants);
        var conflictLine = result.Conflicts.Count == 0
            ? "未检出互斥附魔冲突。"
            : $"存在互斥附魔冲突：{string.Join("；", result.Conflicts)}";
        var capNote = result.SurvivalTooExpensive ? "（生存模式 ≥40 级：过于昂贵！）" : "（生存模式可执行）";
        AnvilResultText =
            $"总消耗 {result.TotalLevelCost} 级{capNote} · 累计惩罚 {result.PriorWorkPenalty} 级 · 合并后操作次数 {result.ResultingPriorWork}\n" +
            $"{conflictLine}\n" +
            $"{result.VersionScope} · {result.AccuracyNote}";
    }

    [RelayCommand]
    private void RefreshCommandTemplates()
    {
        CommandTemplates.Clear();
        foreach (var template in VanillaToolkitCalculators.GetCommandTemplates(CommandVersionText))
        {
            CommandTemplates.Add(template);
        }
    }

    private async Task<Result<LoadedVanillaDataPack>> LoadInstalledPackAsync()
    {
        var manifest = await _additions.ReadDataFileAsync(DataAdditionId, "data/manifest.json").ConfigureAwait(true);
        if (!manifest.IsSuccess)
        {
            return Result<LoadedVanillaDataPack>.Fail(manifest.Error!);
        }

        var files = new List<(string RelativePath, byte[] Bytes)>
        {
            ("manifest.json", manifest.Value!),
        };
        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(manifest.Value!));
            if (document.RootElement.TryGetProperty("domains", out var domains) &&
                domains.ValueKind == JsonValueKind.Array)
            {
                foreach (var domain in domains.EnumerateArray())
                {
                    if (!domain.TryGetProperty("file", out var fileElement) ||
                        fileElement.GetString() is not { Length: > 0 } file)
                    {
                        continue;
                    }

                    var normalized = file.Replace('\\', '/');
                    if (Path.IsPathRooted(normalized) ||
                        normalized.Split('/').Any(segment => segment is "." or ".." or ""))
                    {
                        return Result<LoadedVanillaDataPack>.Fail(
                            "toolkit.domain_invalid",
                            $"数据包声明了无效的数据域路径：{file}");
                    }

                    var bytes = await _additions
                        .ReadDataFileAsync(DataAdditionId, $"data/{normalized}")
                        .ConfigureAwait(true);
                    if (!bytes.IsSuccess)
                    {
                        return Result<LoadedVanillaDataPack>.Fail(bytes.Error!);
                    }

                    files.Add((normalized, bytes.Value!));
                }
            }
        }
        catch (JsonException exception)
        {
            return Result<LoadedVanillaDataPack>.Fail("toolkit.manifest_invalid", "数据包清单不是有效的 JSON。", exception.Message);
        }

        var temporary = Path.Combine(Path.GetTempPath(), "ecl-vanilla-toolkit-ui", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            foreach (var (relativePath, bytes) in files)
            {
                var destination = Path.Combine(temporary, relativePath.Replace('/', Path.DirectorySeparatorChar));
                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                await File.WriteAllBytesAsync(destination, bytes).ConfigureAwait(true);
            }

            return await VanillaDataPackLoader.LoadAsync(temporary).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Result<LoadedVanillaDataPack>.Fail("toolkit.cache_failed", "无法准备本地校验目录。", exception.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(temporary))
                {
                    Directory.Delete(temporary, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private string MatchText(RegistryMatchKind match) => match switch
    {
        RegistryMatchKind.ExactId => _localizer.Get("additions.toolkit.match.exactId"),
        RegistryMatchKind.ExactName => _localizer.Get("additions.toolkit.match.exactName"),
        RegistryMatchKind.Alias => _localizer.Get("additions.toolkit.match.alias"),
        _ => _localizer.Get("additions.toolkit.match.partial"),
    };

    private string QualityText(VanillaDataQuality quality) => quality switch
    {
        VanillaDataQuality.Verified => _localizer.Get("additions.toolkit.quality.verified"),
        VanillaDataQuality.Derived => _localizer.Get("additions.toolkit.quality.derived"),
        VanillaDataQuality.Community => _localizer.Get("additions.toolkit.quality.community"),
        _ => _localizer.Get("additions.toolkit.quality.unverified"),
    };
}

public sealed record KindOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record RegistryResultRow(
    string Id,
    string Name,
    string KindText,
    string MatchText,
    string QualityText,
    string SourceId);
