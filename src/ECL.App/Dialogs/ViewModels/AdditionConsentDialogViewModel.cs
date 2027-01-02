// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.Additions;
using Ecl.App.Services;
using Ecl.Core.Localization;
using Ecl.Minecraft.Instances;

namespace Ecl.App.Dialogs.ViewModels;

/// <summary>
/// 安装前知情授权弹窗（ADR 0053 §3）。逐项展示扩展身份、验证结果、用途、依赖与能力范围；
/// 可选能力默认不勾选，必需能力固定勾选。主确认按钮在完整呈现后等待 5 秒阅读缓冲才可点击，
/// 倒计时结束不会自动授权；用户可以随时拒绝或关闭，不产生安装副作用。
/// </summary>
public sealed partial class AdditionConsentDialogViewModel : ObservableObject, IDialogSessionAware
{
    public const int DefaultBufferSeconds = 5;

    private readonly int _bufferSeconds;
    private readonly TimeProvider _timeProvider;
    private readonly ILocalizer _localizer;
    private readonly SynchronizationContext? _syncContext;
    private readonly CancellationTokenSource _closed = new();
    private IDialogSession? _session;
    private CancellationTokenSource? _countdownCancellation;

    public AdditionConsentDialogViewModel(
        AdditionConsentPrompt prompt,
        ILocalizer localizer,
        TimeProvider? timeProvider = null,
        int bufferSeconds = DefaultBufferSeconds,
        IReadOnlyList<GameInstance>? managedInstances = null,
        AdditionInstallVerificationMode verificationMode = AdditionInstallVerificationMode.OnlineCatalogVerified)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(localizer);
        _localizer = localizer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _bufferSeconds = Math.Max(0, bufferSeconds);
        _syncContext = SynchronizationContext.Current;
        VerificationMode = verificationMode;

        Entries = prompt.Entries.Select(entry => new AdditionConsentEntryViewModel(
            entry,
            entry.Capabilities.Select(capability => new AdditionCapabilityConsentViewModel(capability, localizer)).ToArray(),
            localizer,
            managedInstances)).ToArray();
        CapabilityHeading = localizer.Get("settings.page.additions.consent.capabilities");
        DeclineText = localizer.Get("settings.page.additions.consent.decline");
        SecondsRemaining = _bufferSeconds;
        ApproveText = BuildApproveText();
        BufferNotice = IsOfflineUnverified
            ? localizer.Get("settings.page.additions.consent.unverifiedBufferNotice", _bufferSeconds)
            : localizer.Get("settings.page.additions.consent.bufferNotice", _bufferSeconds);
    }

    public AdditionInstallVerificationMode VerificationMode { get; }

    public bool IsOfflineUnverified => VerificationMode == AdditionInstallVerificationMode.OfflineUnverified;

    public bool IsLocalCatalogVerified => VerificationMode == AdditionInstallVerificationMode.LocalPackageCatalogVerified;

    public bool IsOnlineCatalogVerified => VerificationMode == AdditionInstallVerificationMode.OnlineCatalogVerified;

    public string VerificationBannerTitle => VerificationMode switch
    {
        AdditionInstallVerificationMode.OfflineUnverified => _localizer.Get("settings.page.additions.consent.tierC.title"),
        AdditionInstallVerificationMode.LocalPackageCatalogVerified => _localizer.Get("settings.page.additions.consent.tierB.title"),
        _ => _localizer.Get("settings.page.additions.consent.tierA.title"),
    };

    public string VerificationBannerDetail => VerificationMode switch
    {
        AdditionInstallVerificationMode.OfflineUnverified => _localizer.Get("settings.page.additions.consent.tierC.detail"),
        AdditionInstallVerificationMode.LocalPackageCatalogVerified => _localizer.Get("settings.page.additions.consent.tierB.detail"),
        _ => _localizer.Get("settings.page.additions.consent.tierA.detail"),
    };

    public IReadOnlyList<AdditionConsentEntryViewModel> Entries { get; }

    public string Title => _localizer.Get("settings.page.additions.consent.title");

    public string Subtitle => _localizer.Get("settings.page.additions.consent.subtitle");

    public string CapabilityHeading { get; }

    public string DeclineText { get; }

    public string BufferNotice { get; }

    public bool CanApprove => SecondsRemaining == 0 && _session is { IsOpen: true };

    public bool IsCountingDown => SecondsRemaining > 0 && _session is not { IsOpen: false };

    public string ApproveText { get; private set; }

    public string? StatusMessage { get; private set; }

    [ObservableProperty]
    private int _secondsRemaining;

    public int BufferSeconds => _bufferSeconds;

    void IDialogSessionAware.Attach(IDialogSession session)
    {
        _session = session;
        session.Closed += OnSessionClosed;
        NotifyApproveState();
        if (SecondsRemaining > 0)
        {
            StartCountdown();
        }
    }

    /// <summary>重新从完整阅读缓冲开始计时；弹窗隐藏或权限清单变化时调用，不会自动授权。</summary>
    public void RestartCountdown()
    {
        if (_session is { IsOpen: false })
        {
            return;
        }

        SecondsRemaining = _bufferSeconds;
        NotifyApproveState();
        StartCountdown();
    }

    /// <summary>弹窗不可见时暂停计时，返回可见后从剩余秒数继续。</summary>
    public void SetVisible(bool visible)
    {
        if (!visible)
        {
            _countdownCancellation?.Cancel();
            _countdownCancellation?.Dispose();
            _countdownCancellation = null;
            return;
        }

        if (SecondsRemaining > 0)
        {
            StartCountdown();
        }
    }

    partial void OnSecondsRemainingChanged(int value)
    {
        ApproveText = BuildApproveText();
        NotifyApproveState();
    }

    private void StartCountdown()
    {
        _countdownCancellation?.Cancel();
        _countdownCancellation?.Dispose();
        _countdownCancellation = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _ = RunCountdownAsync(_countdownCancellation.Token);
    }

    private async Task RunCountdownAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (SecondsRemaining > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                PostToUi(() =>
                {
                    if (!cancellationToken.IsCancellationRequested && SecondsRemaining > 0)
                    {
                        SecondsRemaining--;
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnSessionClosed(object? sender, EventArgs e)
    {
        _closed.Cancel();
        _countdownCancellation?.Cancel();
    }

    [RelayCommand]
    private void Approve()
    {
        if (!CanApprove || _session is null)
        {
            return;
        }

        var approvedAdditions = Entries.Select(entry => entry.Entry.Entry.Id).ToArray();
        var approvals = Entries
            .SelectMany(entry => entry.Capabilities
                .Where(capability => capability.IsRequired || capability.IsApproved)
                .Select(capability => new AdditionCapabilityApproval(
                    entry.Entry.Entry.Id,
                    capability.CapabilityId,
                    capability.CapabilityVersion,
                    capability.IsRequired)))
            .ToArray();
        var decision = new AdditionConsentDecision(approvedAdditions, approvals, _timeProvider.GetUtcNow());
        _session.TryClose(DialogOutcome.Primary, decision);
    }

    [RelayCommand]
    private void Decline()
    {
        StatusMessage = _localizer.Get("settings.page.additions.consent.declined");
        _session?.TryClose(DialogOutcome.Cancel);
    }

    private string BuildApproveText()
    {
        if (IsOfflineUnverified)
        {
            return SecondsRemaining > 0
                ? _localizer.Get("settings.page.additions.consent.approveUnverifiedCountdown", SecondsRemaining)
                : _localizer.Get("settings.page.additions.consent.approveUnverified");
        }

        return SecondsRemaining > 0
            ? _localizer.Get("settings.page.additions.consent.approveCountdown", SecondsRemaining)
            : _localizer.Get("settings.page.additions.consent.approve");
    }

    private void NotifyApproveState()
    {
        OnPropertyChanged(nameof(CanApprove));
        OnPropertyChanged(nameof(IsCountingDown));
        OnPropertyChanged(nameof(ApproveText));
    }

    private void PostToUi(Action action)
    {
        if (_syncContext is null)
        {
            action();
            return;
        }

        _syncContext.Post(_ => action(), null);
    }
}

public sealed record AdditionAbaInstanceRecommendationViewModel(
    string InstanceHeader,
    string RecommendedVariant,
    string Detail);

public sealed class AdditionConsentEntryViewModel
{
    public AdditionConsentEntryViewModel(
        AdditionConsentPromptEntry entry,
        IReadOnlyList<AdditionCapabilityConsentViewModel> capabilities,
        ILocalizer localizer,
        IReadOnlyList<GameInstance>? managedInstances = null)
    {
        Entry = entry;
        Capabilities = capabilities;
        Name = entry.Entry.Name;
        IdText = entry.Entry.Id.Value;
        VersionText = localizer.Get("settings.page.additions.consent.version", entry.Entry.Version);
        TypeText = entry.Entry.Type == AdditionType.Feature
            ? localizer.Get("settings.page.additions.row.type.feature")
            : localizer.Get("settings.page.additions.row.type.data");
        PublisherText = localizer.Get("settings.page.additions.consent.publisher", entry.PublisherKeyId);
        VerificationText = entry.SignatureVerified
            ? localizer.Get("settings.page.additions.consent.verified")
            : localizer.Get("settings.page.additions.consent.unverified");
        DependenciesText = entry.Entry.Dependencies.Count == 0
            ? localizer.Get("settings.page.additions.consent.noDependencies")
            : localizer.Get(
                "settings.page.additions.consent.dependencies",
                string.Join(", ", entry.Entry.Dependencies.Select(dependency => dependency.Id.Value)));
        ImpactText = entry.IsUpdate
            ? localizer.Get("settings.page.additions.consent.impact.update")
            : localizer.Get("settings.page.additions.consent.impact.install");
        CapabilitiesNote = capabilities.Count == 0
            ? localizer.Get("settings.page.additions.consent.noCapabilities")
            : localizer.Get("settings.page.additions.consent.capabilityNote");
        RequiresProcessModificationWarning = capabilities.Any(item => item.Definition.RequiresProcessModificationWarning);
        ProcessModificationWarningHeadline = AdditionCapabilityCatalog.ProcessModificationWarningHeadline;
        ProcessModificationWarningDetail = AdditionCapabilityCatalog.ProcessModificationWarningDetail;

        if (RequiresProcessModificationWarning)
        {
            AbaRecommendations = BuildAbaRecommendations(managedInstances);
        }
        else
        {
            AbaRecommendations = [];
        }
    }

    public AdditionConsentPromptEntry Entry { get; }

    public bool RequiresProcessModificationWarning { get; }

    public string ProcessModificationWarningHeadline { get; }

    public string ProcessModificationWarningDetail { get; }

    public IReadOnlyList<AdditionAbaInstanceRecommendationViewModel> AbaRecommendations { get; }

    public bool HasAbaRecommendations => AbaRecommendations.Count > 0;

    public string AbaRecommendationsHeading => "按本机实例自动推荐的 Audio Bridge Agent (ABA) 版本";

    private static IReadOnlyList<AdditionAbaInstanceRecommendationViewModel> BuildAbaRecommendations(
        IReadOnlyList<GameInstance>? instances)
    {
        if (instances is not { Count: > 0 })
        {
            return
            [
                new AdditionAbaInstanceRecommendationViewModel(
                    "尚未检测到已登记实例（多 Java 变体已随包内置）",
                    "支持 Java 8 / 17 / 21 / 25 + Universal Multi-Release 兜底",
                    "1.7.10–1.16.5 → Java 8 · 1.17–1.20.4 → Java 17 · 1.20.5–1.21.x & Cleanroom → Java 21 · 26.1+ → Java 25；选择目标实例时自动推荐匹配变体。"),
            ];
        }

        return instances.Select(instance =>
        {
            var rec = AudioBridgeRecommendationEngine.Recommend(
                instance.GameVersion,
                instance.Loader,
                instance.LoaderVersion);
            var variant = rec.RecommendedVariant?.DisplayName ?? "未找到兼容变体";
            var header = $"{instance.Name}（Minecraft {instance.GameVersion} · {AudioBridgeRecommendationEngine.FormatLoaderName(rec.Loader)}）";
            var detail = $"推荐：{variant} · 映射：{rec.AdapterProfile.MappingNamespace} · Java {rec.EffectiveJavaMajor?.ToString() ?? "8+"}";
            return new AdditionAbaInstanceRecommendationViewModel(header, variant, detail);
        }).ToArray();
    }

    public string Name { get; }

    public string IdText { get; }

    public string VersionText { get; }

    public string TypeText { get; }

    public string PublisherText { get; }

    public string VerificationText { get; }

    public string DependenciesText { get; }

    public string ImpactText { get; }

    public string CapabilitiesNote { get; }

    public IReadOnlyList<AdditionCapabilityConsentViewModel> Capabilities { get; }
}

public sealed partial class AdditionCapabilityConsentViewModel : ObservableObject
{
    public AdditionCapabilityConsentViewModel(AdditionCapabilityPrompt capability, ILocalizer localizer)
    {
        Definition = capability.Definition;
        IsRequired = capability.Declaration.Required;
        IsApproved = capability.Declaration.Required;
        Name = capability.Definition.Name;
        IdText = $"{capability.Definition.Id} {capability.Definition.Version}";
        Description = capability.Definition.Description;
        ScopeText = localizer.Get("settings.page.additions.consent.scope", capability.Definition.Scope);
        TargetsText = capability.Declaration.Targets.Count == 0
            ? string.Empty
            : localizer.Get("settings.page.additions.consent.targets", string.Join(", ", capability.Declaration.Targets));
        OperationsText = localizer.Get(
            "settings.page.additions.consent.operations",
            FormatOperations(capability.Definition.Operations, localizer));
        PurposeText = string.IsNullOrWhiteSpace(capability.Declaration.Purpose)
            ? localizer.Get("settings.page.additions.consent.trigger", capability.Definition.Trigger)
            : capability.Declaration.Purpose;
        RequiredText = capability.Declaration.Required
            ? localizer.Get("settings.page.additions.consent.required")
            : localizer.Get("settings.page.additions.consent.optional");
        ExistingGrantText = capability.AlreadyGranted
            ? localizer.Get("settings.page.additions.consent.alreadyGranted")
            : string.Empty;
    }

    public AdditionCapabilityDefinition Definition { get; }

    public string CapabilityId => Definition.Id;

    public string CapabilityVersion => Definition.Version;

    public string Name { get; }

    public string IdText { get; }

    public string Description { get; }

    public string ScopeText { get; }

    public string TargetsText { get; }

    public bool HasTargets => !string.IsNullOrEmpty(TargetsText);

    public string OperationsText { get; }

    public string PurposeText { get; }

    public string RequiredText { get; }

    public string ExistingGrantText { get; }

    public bool IsRequired { get; }

    public bool CanToggle => !IsRequired;

    [ObservableProperty]
    private bool _isApproved;

    private static string FormatOperations(AdditionCapabilityOperations operations, ILocalizer localizer)
    {
        var parts = new List<string>();
        foreach (var (flag, key) in new[]
                 {
                     (AdditionCapabilityOperations.Read, "settings.page.additions.consent.operation.read"),
                     (AdditionCapabilityOperations.Write, "settings.page.additions.consent.operation.write"),
                     (AdditionCapabilityOperations.Create, "settings.page.additions.consent.operation.create"),
                     (AdditionCapabilityOperations.Delete, "settings.page.additions.consent.operation.delete"),
                     (AdditionCapabilityOperations.Network, "settings.page.additions.consent.operation.network"),
                     (AdditionCapabilityOperations.Execute, "settings.page.additions.consent.operation.execute"),
                 })
        {
            if (operations.HasFlag(flag))
            {
                parts.Add(localizer.Get(key));
            }
        }

        return parts.Count == 0
            ? localizer.Get("settings.page.additions.consent.operation.none")
            : string.Join("、", parts);
    }
}
