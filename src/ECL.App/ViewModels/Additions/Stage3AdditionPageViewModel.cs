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
        Actions.Add(new Stage2PageAction("下界传送门换算", PortalLinkCommand));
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
            worldName = string.IsNullOrWhiteSpace(PrimaryInput) ? "New World" : PrimaryInput.Trim(),
            seed = PrimaryInput,
            minecraftVersion = SecondaryInput,
            dimension = "overworld",
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task PortalLinkAsync()
    {
        var parts = (PrimaryInput ?? string.Empty).Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        var x = parts.Length > 0 && int.TryParse(parts[0], out var px) ? px : 0;
        var y = parts.Length > 1 && int.TryParse(parts[1], out var py) ? py : 64;
        var z = parts.Length > 2 && int.TryParse(parts[2], out var pz) ? pz : 0;
        return ExecuteAdditionCommandAsync("portal.link", new
        {
            sourceDimension = "overworld",
            blockX = x,
            blockY = y,
            blockZ = z,
        }, nativeUiPropertyName: null);
    }
}

/// <summary>Rank 19: ECL AI Agent Runtime（ADR 0062）原生工具中心入口页。</summary>
public sealed partial class AiAgentRuntimePageViewModel : Stage2AdditionPageViewModel
{
    public static readonly AdditionId Id = AdditionId.Parse("ecl.ai-agent-runtime");

    public AiAgentRuntimePageViewModel(
        IAdditionFeatureService additions,
        ILocalizer localizer,
        IInstanceService? instances = null)
        : base(
            Id,
            localizer.Get("tools.entry.ai-agent-runtime.title"),
            localizer.Get("tools.entry.ai-agent-runtime.description"),
            localizer.Get("tools.entry.ai-agent-runtime.boundary"),
            additions,
            localizer,
            instances)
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
        targetId = SelectedInstance?.Id ?? "default-target",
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
        Actions.Add(new Stage2PageAction("刷新历史会话", ListConversationsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.ai.probeProvider"), ProbeProviderCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.ai.status"), ShowStatusCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "提问或崩溃日志片段";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "工作模式";
    public override IReadOnlyList<string> SecondaryInputChoices => ["chat", "knowledge", "diagnostic"];

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        var raw = await ExecuteAdditionCommandAsync("chat.send", new
        {
            mode = SecondaryInput,
            prompt = PrimaryInput,
            instanceId = SelectedInstance?.Id,
            includeSharedKnowledge = true,
            allowWebSearch = false,
        }).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("reply", out var reply) && reply.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var text = reply.GetString() ?? string.Empty;
                    var extras = new List<string>();
                    if (doc.RootElement.TryGetProperty("inferenceSource", out var src) && src.ValueKind == JsonValueKind.String)
                    {
                        extras.Add($"来源：{src.GetString()}");
                    }

                    if (doc.RootElement.TryGetProperty("citations", out var cits) && cits.ValueKind == JsonValueKind.Array && cits.GetArrayLength() > 0)
                    {
                        var links = cits.EnumerateArray().Select(c => c.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).Take(5);
                        extras.Add("参考：" + string.Join(" | ", links));
                    }

                    FormattedOutput = extras.Count > 0 ? text + "\n\n" + string.Join("\n", extras) : text;
                }
                else if (doc.RootElement.TryGetProperty("answer", out var ans) && ans.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    FormattedOutput = ans.GetString() ?? string.Empty;
                }
                else if (doc.RootElement.TryGetProperty("summary", out var sum) && sum.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    FormattedOutput = sum.GetString() ?? string.Empty;
                }
            }
            catch (System.Text.Json.JsonException)
            {
            }
        }
    }

    [RelayCommand]
    private Task InspectRequestAsync() => ExecuteAdditionCommandAsync("request.inspect", new
    {
        mode = SecondaryInput,
        prompt = PrimaryInput,
        includeSharedKnowledge = true,
        allowWebSearch = false,
    });

    [RelayCommand]
    private async Task ListConversationsAsync()
    {
        var raw = await ExecuteAdditionCommandAsync("conversation.list", new { }, nativeUiPropertyName: null).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var items = new List<Stage2SelectableItem>();
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("conversations", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in arr.EnumerateArray())
                    {
                        var cid = c.TryGetProperty("conversationId", out var idEl) ? idEl.GetString() : null;
                        var title = c.TryGetProperty("title", out var tEl) ? tEl.GetString() : cid;
                        var mode = c.TryGetProperty("mode", out var mEl) ? mEl.GetString() : "";
                        var turns = c.TryGetProperty("turnCount", out var tc) ? tc.GetInt32() : 0;
                        if (!string.IsNullOrWhiteSpace(cid))
                        {
                            items.Add(new Stage2SelectableItem(title ?? cid, $"模式：{mode} · {turns} 条消息", cid));
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }

            ReplaceQuickListItems(items);
        }
    }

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
        Actions.Add(new Stage2PageAction("模组差异对比", DiffModsCommand));
        Actions.Add(new Stage2PageAction("关闭会话", CloseSessionCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.mp.switchLanTcp"), SwitchLanTcpCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.mp.status"), ShowStatusCommand));
    }

    private string? _lastSessionId;

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "本地游戏端口（默认 25565）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "私人邀请令牌（eclmp_...）";

    [RelayCommand]
    private async Task CreateSessionAsync()
    {
        var port = int.TryParse(PrimaryInput, out var p) ? p : 25565;
        var raw = await ExecuteAdditionCommandAsync("session.create", new
        {
            instanceId = SelectedInstance?.Id ?? "local-host",
            minecraftVersion = ExtractVersionHint(SelectedInstance?.Name),
            loader = "fabric",
            localGamePort = port,
            inviteTtlMinutes = 30,
        }).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("session", out var s) &&
                    s.TryGetProperty("sessionId", out var sid))
                {
                    _lastSessionId = sid.GetString();
                }

                if (doc.RootElement.TryGetProperty("invite", out var inv) &&
                    inv.TryGetProperty("token", out var tk))
                {
                    var token = tk.GetString() ?? string.Empty;
                    SecondaryInput = token;
                    FormattedOutput = $"会话已创建：{_lastSessionId}\n邀请令牌（已填入输入框）：{token}";
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    [RelayCommand]
    private Task DiffModsAsync() => ExecuteAdditionCommandAsync("mods.diff", new
    {
        hostMods = Array.Empty<object>(),
        localMods = Array.Empty<object>(),
    }, nativeUiPropertyName: null);

    [RelayCommand]
    private async Task CloseSessionAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastSessionId))
        {
            Status = "当前没有已创建的会话。";
            return;
        }

        await ExecuteAdditionCommandAsync("session.close", new { sessionId = _lastSessionId }, nativeUiPropertyName: null).ConfigureAwait(true);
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
    public override string PrimaryInputLabel => "官方场景";
    public override IReadOnlyList<string> PrimaryInputChoices =>
        ["standard-natural", "biome-snowy-taiga", "biome-desert", "biome-lush-caves", "biome-jungle"];
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "时间光照预设";
    public override IReadOnlyList<string> SecondaryInputChoices =>
        ["sunrise", "day", "sunset", "night"];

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
    private Task InspectOptionsAsync() => ExecuteAdditionCommandAsync("pack.options", new { useDemoSample = true }, nativeUiPropertyName: null);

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
        SecondaryInput = "bing";
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.navigate"), NavigateCommand, true));
        Actions.Add(new Stage2PageAction("切换搜索引擎", SetSearchEngineCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.searchEngines"), ListSearchEnginesCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.checkProtection"), CheckProtectionCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.checkRuntime"), CheckRuntimeCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.probeRuntime"), ProbeRuntimeCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.listTabs"), ListTabsCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.saveBookmark"), SaveBookmarkCommand));
        Actions.Add(new Stage2PageAction(localizer.Get("tools.stage3.browser.listProfiles"), ListProfilesCommand));
        Actions.Add(new Stage2PageAction("在系统浏览器打开", OpenInSystemBrowserCommand));
    }

    public override bool ShowPrimaryInput => true;
    public override string PrimaryInputLabel => "目标网页 URL 或搜索关键词（默认 Bing，支持 @mcw / @wiki / @mod）";
    public override bool ShowSecondaryInput => true;
    public override string SecondaryInputLabel => "搜索引擎";
    public override IReadOnlyList<string> SecondaryInputChoices =>
        ["bing", "google", "duckduckgo", "startpage", "baidu"];

    [RelayCommand]
    private Task NavigateAsync() => ExecuteAdditionCommandAsync("navigate", new { url = PrimaryInput.Trim() });

    /// <summary>尝试在内置浏览器扩展中打开指定网址；未安装或未就绪时返回 false，由调用方回退系统浏览器。</summary>
    public async Task<bool> TryOpenUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        await ActivateAsync().ConfigureAwait(true);
        if (!IsReady)
        {
            return false;
        }

        PrimaryInput = url.Trim();
        await NavigateAsync().ConfigureAwait(true);
        return true;
    }

    [RelayCommand]
    private Task SetSearchEngineAsync() => ExecuteAdditionCommandAsync("search.engine", new { operation = "set", engineId = SecondaryInput.Trim() }, nativeUiPropertyName: null);

    [RelayCommand]
    private void OpenInSystemBrowser()
    {
        var url = PrimaryInput.Trim();
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.ToString(),
                UseShellExecute = true,
            });
            Status = $"已在系统默认浏览器打开：{uri.Host}";
        }
        else
        {
            Status = "仅支持使用系统浏览器打开有效的 https:// 网址。";
        }
    }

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
