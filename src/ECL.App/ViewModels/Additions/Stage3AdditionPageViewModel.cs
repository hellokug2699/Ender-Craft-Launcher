// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core.Json;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;

namespace Ecl.App.ViewModels;

/// <summary>Rank 18: World Generation Analysis（ADR 0028）原生工具中心入口页。</summary>
public sealed partial class WorldGenerationAnalysisPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.world-generation-analysis");

    public WorldGenerationAnalysisPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.world-generation-analysis.title"),
            localizer.Get("tools.entry.world-generation-analysis.description"),
            localizer.Get("tools.entry.world-generation-analysis.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "123456789";
        SecondaryInput = "1.21.4";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.worldgen.analyzeSeed"), AnalyzeSeedCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.worldgen.slimeCheck"), CheckSlimeChunksCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.worldgen.strongholds"), EstimateStrongholdsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.worldgen.inspectWorld"), InspectWorldSeedCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.worldgen.analyzeDatapacks"), AnalyzeDataPacksCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.worldgen.compareOverlay"), CompareOverlayCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "世界种子或存档目录名（用于读取 level.dat）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "Minecraft 版本（例如 1.21.4 / 1.20.1 / 1.18.2 / 26.1）";

    [RelayCommand]
    private Task AnalyzeSeedAsync() => ExecuteAdditionCommandAsync("seed.analyze", new
    {
        seed = PrimaryInput,
        minecraftVersion = SecondaryInput,
        dimension = "overworld",
        radiusChunks = 4,
    });

    [RelayCommand]
    private Task CheckSlimeChunksAsync() => ExecuteAdditionCommandAsync("slime.check", new
    {
        seed = PrimaryInput,
        centerChunkX = 0,
        centerChunkZ = 0,
        radiusChunks = 4,
    });

    [RelayCommand]
    private Task EstimateStrongholdsAsync() => ExecuteAdditionCommandAsync("stronghold.estimate", new
    {
        seed = PrimaryInput,
        maxCount = 12,
    }, nativeUiPropertyName: null);

    [RelayCommand]
    private async Task InspectWorldSeedAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择受管理实例。";
            return;
        }

        await ExecuteAdditionCommandAsync("world.inspect-seed", new
        {
            instanceId = SelectedInstance.Id,
            worldName = string.IsNullOrWhiteSpace(PrimaryInput) ? "New World" : PrimaryInput.Trim(),
            minecraftVersion = SecondaryInput,
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AnalyzeDataPacksAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择受管理实例。";
            return;
        }

        await ExecuteAdditionCommandAsync("datapack.analyze", new
        {
            instanceId = SelectedInstance.Id,
            worldName = string.IsNullOrWhiteSpace(PrimaryInput) ? "New World" : PrimaryInput.Trim(),
        }, nativeUiPropertyName: null).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CompareOverlayAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择受管理实例。";
            return;
        }

        await ExecuteAdditionCommandAsync("overlay.compare", new
        {
            instanceId = SelectedInstance.Id,
            worldName = "New World",
            seed = PrimaryInput,
            minecraftVersion = SecondaryInput,
            dimension = "overworld",
        }).ConfigureAwait(true);
    }
}

/// <summary>Rank 19: ECL AI Agent Runtime（ADR 0062）原生工具中心入口页。</summary>
public sealed partial class AiAgentRuntimePageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.ai-agent-runtime");

    public AiAgentRuntimePageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.ai-agent-runtime.title"),
            localizer.Get("tools.entry.ai-agent-runtime.description"),
            localizer.Get("tools.entry.ai-agent-runtime.boundary"),
            additions,
            localizer)
    {
        PrimaryInput = "检查目标实例选项并生成受控变更计划";
        SecondaryInput = string.Empty;
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.agent.listTools"), ListToolsCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.agent.createPlan"), CreatePlanCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.agent.inspectStatus"), InspectStatusCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "任务目标（Goal）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "计划 ID（用于检查点操作）";

    [RelayCommand]
    private Task ListToolsAsync() => ExecuteAdditionCommandAsync("tools.list", nativeUiPropertyName: null);

    [RelayCommand]
    private Task CreatePlanAsync() => ExecuteAdditionCommandAsync("plan.create", new
    {
        goal = PrimaryInput,
        targetKind = "instance",
        targetId = "selected-instance",
    });

    [RelayCommand]
    private Task InspectStatusAsync() => string.IsNullOrWhiteSpace(SecondaryInput)
        ? ExecuteAdditionCommandAsync("status", nativeUiPropertyName: null)
        : ExecuteAdditionCommandAsync("checkpoint.manage", new { planId = SecondaryInput.Trim(), action = "inspect" }, nativeUiPropertyName: null);
}

/// <summary>Rank 20: ECL AI（ADR 0061）原生工具中心入口页。</summary>
public sealed partial class AiPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.ai");

    public AiPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.ai.title"),
            localizer.Get("tools.entry.ai.description"),
            localizer.Get("tools.entry.ai.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "UnsupportedClassVersionError: class file version 65.0";
        SecondaryInput = "diagnostic";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.ai.send"), SendMessageCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.ai.inspectRequest"), InspectRequestCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.ai.probeProvider"), ProbeProviderCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.ai.status"), ShowStatusCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "提问或崩溃日志片段";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "工作模式（chat / knowledge / diagnostic）";

    [RelayCommand]
    private Task SendMessageAsync() => ExecuteAdditionCommandAsync("chat.send", new
    {
        mode = SecondaryInput,
        prompt = PrimaryInput,
        instanceId = SelectedInstance?.Id,
        includeSharedKnowledge = true,
        allowWebSearch = false,
    });

    [RelayCommand]
    private Task InspectRequestAsync() => ExecuteAdditionCommandAsync("request.inspect", new
    {
        mode = SecondaryInput,
        prompt = PrimaryInput,
        includeSharedKnowledge = true,
        allowWebSearch = false,
    });

    [RelayCommand]
    private Task ProbeProviderAsync() => ExecuteAdditionCommandAsync("provider.probe", new { }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task ShowStatusAsync() => ExecuteAdditionCommandAsync("status", nativeUiPropertyName: null);
}

/// <summary>Rank 21: ECL Multiplayer（ADR 0057）原生工具中心入口页。</summary>
public sealed partial class MultiplayerPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.multiplayer");

    public MultiplayerPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.multiplayer.title"),
            localizer.Get("tools.entry.multiplayer.description"),
            localizer.Get("tools.entry.multiplayer.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "25565";
        SecondaryInput = string.Empty;
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.mp.createSession"), CreateSessionCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.mp.joinSession"), JoinSessionCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.mp.switchLanTcp"), SwitchLanTcpCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.mp.status"), ShowStatusCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "本地游戏端口（默认 25565）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "私人邀请令牌（eclmp_...）";

    [RelayCommand]
    private Task CreateSessionAsync()
    {
        var port = int.TryParse(PrimaryInput, out var p) ? p : 25565;
        return ExecuteAdditionCommandAsync("session.create", new
        {
            instanceId = SelectedInstance?.Id ?? "local-host",
            minecraftVersion = ExtractVersionHint(SelectedInstance?.Name),
            loader = "fabric",
            localGamePort = port,
            inviteTtlMinutes = 30,
        });
    }

    [RelayCommand]
    private Task JoinSessionAsync() => ExecuteAdditionCommandAsync("session.join", new
    {
        token = SecondaryInput.Trim(),
        peerName = "local-player",
        clientMinecraftVersion = ExtractVersionHint(SelectedInstance?.Name),
    });

    private static string ExtractVersionHint(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "1.21.4";
        }

        var idx = displayName.LastIndexOf('·');
        return idx >= 0 && idx + 1 < displayName.Length ? displayName[(idx + 1)..].Trim() : "1.21.4";
    }

    [RelayCommand]
    private Task SwitchLanTcpAsync() => ExecuteAdditionCommandAsync("transport.switch", new { adapterId = "lan-tcp" });

    [RelayCommand]
    private Task ShowStatusAsync() => ExecuteAdditionCommandAsync("status", nativeUiPropertyName: null);
}

/// <summary>Rank 22: Shader Studio（ADR 0059 / 0060）原生工具中心入口页。</summary>
public sealed partial class ShaderStudioPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.shader-studio");

    public ShaderStudioPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.shader-studio.title"),
            localizer.Get("tools.entry.shader-studio.description"),
            localizer.Get("tools.entry.shader-studio.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "standard-natural";
        SecondaryInput = "day";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.shader.listScenes"), ListScenesCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.shader.renderPreview"), RenderPreviewCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.shader.probeGraphics"), ProbeGraphicsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.shader.analyzeSample"), AnalyzeSampleCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.shader.inspectOptions"), InspectOptionsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.shader.resetBaseline"), ResetBaselineCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "官方场景 ID（standard-natural / biome-snowy-taiga / biome-desert / biome-lush-caves / biome-jungle）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "时间光照预设（sunrise / day / sunset / night）";

    [RelayCommand]
    private Task ListScenesAsync() => ExecuteAdditionCommandAsync("scenes.list", nativeUiPropertyName: null);

    [RelayCommand]
    private Task RenderPreviewAsync() => ExecuteAdditionCommandAsync("preview.render", new
    {
        sceneId = PrimaryInput.Trim(),
        lightingId = SecondaryInput.Trim(),
        compositionMode = "C",
    });

    [RelayCommand]
    private Task AnalyzeSampleAsync() => ExecuteAdditionCommandAsync("shader.analyze", new
    {
        hasShadersProperties = true,
    }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task InspectOptionsAsync() => ExecuteAdditionCommandAsync("pack.options", new { }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task ProbeGraphicsAsync() => ExecuteAdditionCommandAsync("render.probe", new { }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task ResetBaselineAsync() => ExecuteAdditionCommandAsync("preview.render", new
    {
        sceneId = PrimaryInput.Trim(),
        lightingId = SecondaryInput.Trim(),
        resetToBaseline = true,
        compositionMode = "C",
    });
}

/// <summary>Rank 23: Publisher Trust Database（Data Addition，ADR 0043）原生只读查看页。</summary>
public sealed partial class PublisherTrustDatabasePageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.publisher-trust-database");
    private readonly IAdditionFeatureService _featureService;

    public PublisherTrustDatabasePageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.publisher-trust-database.title"),
            localizer.Get("tools.entry.publisher-trust-database.description"),
            localizer.Get("tools.entry.publisher-trust-database.boundary"),
            additions,
            localizer)
    {
        _featureService = additions;
        PrimaryInput = "fabricmc";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.trustdb.loadSummary"), LoadSummaryCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.trustdb.lookup"), LookupEntryCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "查询发布者 ID、项目 ID、SHA-256 或分发来源 URL";

    [RelayCommand]
    private async Task LoadSummaryAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        IsBusy = true;
        try
        {
            var manifest = await _featureService.ReadDataFileAsync(Id, "data/manifest.json").ConfigureAwait(true);
            if (!manifest.IsSuccess)
            {
                Status = $"{manifest.Error!.Code}: {manifest.Error.Message}";
                return;
            }

            ResultSummary = Encoding.UTF8.GetString(manifest.Value!);
            Status = "已读取并通过完整性校验的本地发布者信任数据库元数据。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static readonly JsonSerializerOptions PrettyCamelJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [RelayCommand]
    private async Task LookupEntryAsync()
    {
        if (!IsReady)
        {
            Status = AvailabilityText;
            return;
        }

        IsBusy = true;
        try
        {
            var reader = new PublisherTrustDatabaseReader(new FeatureServiceDataGatewayAdapter(_featureService));
            var loaded = await reader.LoadAsync().ConfigureAwait(true);
            if (!loaded.IsSuccess)
            {
                Status = $"{loaded.Error!.Code}: {loaded.Error.Message}";
                return;
            }

            var q = PrimaryInput.Trim();
            var match = PublisherTrustDatabaseReader.Lookup(loaded.Value, sha256: q, projectId: q, publisherId: q, origin: q);
            ResultSummary = JsonSerializer.Serialize(match, PrettyCamelJsonOptions);
            Status = $"查询完成：状态 {match.Status}（匹配方式：{match.MatchKind}）。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private sealed class FeatureServiceDataGatewayAdapter(IAdditionFeatureService service) : IAdditionDataGateway
    {
        public Task<Ecl.Core.Result<byte[]>> ReadFileAsync(AdditionId additionId, string relativePath, CancellationToken cancellationToken = default) =>
            service.ReadDataFileAsync(additionId, relativePath, cancellationToken);
    }
}

/// <summary>Rank 24: ECL Browser（ADR 0074）原生工具中心入口页。</summary>
public sealed partial class BrowserPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.browser");

    public BrowserPageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.browser.title"),
            localizer.Get("tools.entry.browser.description"),
            localizer.Get("tools.entry.browser.boundary"),
            additions,
            localizer)
    {
        PrimaryInput = "https://minecraft.wiki/";
        SecondaryInput = "default";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.navigate"), NavigateCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.searchEngines"), ListSearchEnginesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.checkProtection"), CheckProtectionCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.probeRuntime"), ProbeRuntimeCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.listTabs"), ListTabsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.saveBookmark"), SaveBookmarkCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.listProfiles"), ListProfilesCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "目标网页 URL 或搜索关键词（默认 Bing，支持 @mcw / @wiki / @mod）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "Profile ID 或搜索引擎 ID（bing / google / duckduckgo / baidu）";

    [RelayCommand]
    private Task NavigateAsync() => ExecuteAdditionCommandAsync("navigate", new { url = PrimaryInput.Trim() });

    [RelayCommand]
    private Task ListSearchEnginesAsync() => ExecuteAdditionCommandAsync("search.engine", new { operation = "list" }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task CheckProtectionAsync() => ExecuteAdditionCommandAsync("protection.evaluate", new { url = PrimaryInput.Trim() }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task CheckRuntimeAsync() => ExecuteAdditionCommandAsync("runtime.check", new { detectedChromiumMajor = 138 }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task ProbeRuntimeAsync() => ExecuteAdditionCommandAsync("runtime.probe", new { }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task ListTabsAsync() => ExecuteAdditionCommandAsync("tabs.manage", new { operation = "list" });

    [RelayCommand]
    private Task SaveBookmarkAsync() => ExecuteAdditionCommandAsync("bookmarks.manage", new { operation = "add", url = PrimaryInput.Trim() }, nativeUiPropertyName: null);

    [RelayCommand]
    private Task ListProfilesAsync() => ExecuteAdditionCommandAsync("profile.manage", new { operation = "list" }, nativeUiPropertyName: null);
}

/// <summary>Rank 25: ECL Recipe Explorer（ADR 0077）JEI/EMI 风格 L3 混合配方图鉴原生入口页。</summary>
public sealed partial class RecipeExplorerPageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.recipe-explorer");

    public RecipeExplorerPageViewModel(
        IInstanceService instances,
        IAdditionFeatureService additions,
        ILocalizer localizer)
        : base(
            Id,
            localizer.Get("tools.entry.recipe-explorer.title"),
            localizer.Get("tools.entry.recipe-explorer.description"),
            localizer.Get("tools.entry.recipe-explorer.boundary"),
            additions,
            localizer,
            instances)
    {
        PrimaryInput = "minecraft:crafting_table";
        SecondaryInput = "4";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.buildIndex"), BuildIndexCommand, true));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.search"), SearchRecipesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.lookup"), LookupRecipesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.uses"), LookupUsesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.tree"), BuildCraftingTreeCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.recipe.bridgeSpec"), ShowBridgeSpecCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "物品 ID 或中英文关键词（例如 minecraft:crafting_table / 工作台）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "合成树目标数量（默认 4）";

    [RelayCommand]
    private async Task BuildIndexAsync()
    {
        if (SelectedInstance is null)
        {
            Status = "请先选择受管理实例以建立配方索引。";
            return;
        }

        await ExecuteAdditionCommandAsync("index.build", new
        {
            instanceId = SelectedInstance.Id,
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task SearchRecipesAsync() => ExecuteAdditionCommandAsync("recipe.search", new
    {
        query = PrimaryInput.Trim(),
        limit = 30,
    });

    [RelayCommand]
    private Task LookupRecipesAsync() => ExecuteAdditionCommandAsync("recipe.lookup", new
    {
        itemId = PrimaryInput.Trim(),
    });

    [RelayCommand]
    private Task LookupUsesAsync() => ExecuteAdditionCommandAsync("recipe.uses", new
    {
        itemId = PrimaryInput.Trim(),
    });

    [RelayCommand]
    private Task BuildCraftingTreeAsync()
    {
        var count = int.TryParse(SecondaryInput.Trim(), out var parsed) && parsed > 0 ? parsed : 1;
        return ExecuteAdditionCommandAsync("recipe.tree", new
        {
            itemId = PrimaryInput.Trim(),
            count,
        });
    }

    [RelayCommand]
    private Task ShowBridgeSpecAsync() => ExecuteAdditionCommandAsync("bridge.spec", new { }, nativeUiPropertyName: null);
}
