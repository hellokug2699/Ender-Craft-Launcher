// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Ecl.Additions;
using Ecl.App.Dialogs;
using Ecl.App.Dialogs.ViewModels;
using Ecl.App.Services;
using Ecl.App.Tests.Support;
using Ecl.Core.Localization;
using Ecl.Deployment;
using Xunit;

namespace Ecl.App.Tests.Settings;

/// <summary>
/// ADR 0053 §3 的知情授权弹窗：必需/可选能力区分、5 秒阅读缓冲、倒计时不自动授权、
/// 拒绝随时可用，以及隐藏/重置时暂停或重新开始计时。
/// </summary>
public sealed class AdditionsConsentTests
{
    private static readonly ILocalizer Localizer =
        new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));

    [Fact]
    public async Task RequiredAndOptionalCapabilitiesAreDistinguishedAndBufferPreventsEarlyApproval()
    {
        var clock = new FakeTimeProvider();
        var prompt = CreatePrompt();
        var viewModel = new AdditionConsentDialogViewModel(prompt, Localizer, clock);
        var session = new FakeDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        var entry = Assert.Single(viewModel.Entries);
        Assert.Equal("ecl.demo", entry.IdText);
        Assert.Equal("ecl-additions", entry.Entry.PublisherKeyId);
        Assert.Equal(2, entry.Capabilities.Count);
        var required = entry.Capabilities.Single(item => item.CapabilityId == AdditionCapabilityCatalog.SelfDataWrite);
        var optional = entry.Capabilities.Single(item => item.CapabilityId == AdditionCapabilityCatalog.SelfDataRead);
        Assert.True(required.IsRequired);
        Assert.True(required.IsApproved);
        Assert.False(required.CanToggle);
        Assert.False(optional.IsRequired);
        Assert.False(optional.IsApproved);
        Assert.True(optional.CanToggle);
        Assert.Contains("允许并安装（5s）", viewModel.ApproveText);
        Assert.False(viewModel.CanApprove);

        viewModel.ApproveCommand.Execute(null);
        Assert.Null(session.Result);

        await AdvanceSecondAsync(clock, viewModel, 1);
        Assert.Equal(4, viewModel.SecondsRemaining);
        Assert.Contains("（4s）", viewModel.ApproveText);
        Assert.False(viewModel.CanApprove);

        await AdvanceSecondAsync(clock, viewModel, 1);
        await AdvanceSecondAsync(clock, viewModel, 1);
        await AdvanceSecondAsync(clock, viewModel, 1);
        await AdvanceSecondAsync(clock, viewModel, 1);
        await WaitUntilAsync(() => viewModel.SecondsRemaining == 0);
        Assert.Equal("允许并安装", viewModel.ApproveText);
        Assert.True(viewModel.CanApprove);
        // 倒计时结束不会自动授权，必须由用户主动确认。
        Assert.Null(session.Result);

        optional.IsApproved = true;
        viewModel.ApproveCommand.Execute(null);
        Assert.Equal(DialogOutcome.Primary, session.Result?.Outcome);
        var decision = Assert.IsType<AdditionConsentDecision>(session.Result?.Value);
        Assert.Equal([AdditionId.Parse("ecl.demo")], decision.ApprovedAdditions);
        Assert.Equal(2, decision.ApprovedCapabilities.Count);
    }

    [Fact]
    public async Task DeclineIsAvailableDuringBufferAndDeniedOptionalIsNotGranted()
    {
        var clock = new FakeTimeProvider();
        var viewModel = new AdditionConsentDialogViewModel(CreatePrompt(), Localizer, clock);
        var session = new FakeDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        viewModel.DeclineCommand.Execute(null);

        Assert.Equal(DialogOutcome.Cancel, session.Result?.Outcome);
        Assert.Null(session.Result?.Value);
        Assert.False(viewModel.IsCountingDown);
    }

    [Fact]
    public async Task OfflineUnverifiedTierShowsWarningBannerAndFiveSecondCountdownBeforeInstall()
    {
        var clock = new FakeTimeProvider();
        var entry = new AdditionEntry(
            AdditionId.Parse("ecl.offline-custom"),
            AdditionType.Feature,
            "Offline Custom",
            "Offline manually downloaded package",
            ReleaseVersion.Parse("1.0.0"),
            new AdditionPackage("https://local-import.invalid/ecl.offline-custom-1.0.0.zip", 1024, new string('b', 64)),
            new AdditionCoreApiRange(ReleaseVersion.Parse("1.0.0"), ReleaseVersion.Parse("1.0.0")),
            [],
            [],
            DataSchemaVersion: null,
            [],
            Withdrawn: false);
        var prompt = new AdditionConsentPrompt(
        [
            new AdditionConsentPromptEntry(
                entry,
                "local-import",
                SignatureVerified: false,
                IsUpdate: false,
                RequiresAuthorization: true,
                Capabilities: []),
        ]);

        var viewModel = new AdditionConsentDialogViewModel(
            prompt,
            Localizer,
            clock,
            verificationMode: AdditionInstallVerificationMode.OfflineUnverified);
        var session = new FakeDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);

        Assert.True(viewModel.IsOfflineUnverified);
        Assert.Contains("无法检验扩展完整性和安全性", viewModel.VerificationBannerTitle);
        Assert.Contains("已知风险，继续安装（5s）", viewModel.ApproveText);
        Assert.False(viewModel.CanApprove);

        // 倒计时未完成前点击安装无效。
        viewModel.ApproveCommand.Execute(null);
        Assert.Null(session.Result);

        for (var i = 0; i < 5; i++)
        {
            await AdvanceSecondAsync(clock, viewModel, 1);
        }

        await WaitUntilAsync(() => viewModel.SecondsRemaining == 0);
        Assert.Equal("已知风险，继续安装", viewModel.ApproveText);
        Assert.True(viewModel.CanApprove);
        Assert.Null(session.Result);

        viewModel.ApproveCommand.Execute(null);
        Assert.Equal(DialogOutcome.Primary, session.Result?.Outcome);
        var decision = Assert.IsType<AdditionConsentDecision>(session.Result?.Value);
        Assert.Equal([entry.Id], decision.ApprovedAdditions);
        Assert.Empty(decision.ApprovedCapabilities);
    }

    [Fact]
    public async Task HidingPausesCountdownAndRestartResetsBuffer()
    {
        var clock = new FakeTimeProvider();
        var viewModel = new AdditionConsentDialogViewModel(CreatePrompt(), Localizer, clock);
        var session = new FakeDialogSession();
        ((IDialogSessionAware)viewModel).Attach(session);
        await AdvanceSecondAsync(clock, viewModel, 1);
        Assert.Equal(4, viewModel.SecondsRemaining);

        viewModel.SetVisible(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Assert.Equal(4, viewModel.SecondsRemaining);

        viewModel.SetVisible(true);
        await AdvanceSecondAsync(clock, viewModel, 1);
        Assert.Equal(3, viewModel.SecondsRemaining);

        viewModel.RestartCountdown();
        Assert.Equal(5, viewModel.SecondsRemaining);
        Assert.False(viewModel.CanApprove);
        Assert.Contains("（5s）", viewModel.ApproveText);
    }

    [Fact]
    public void NetworkCapabilityDisplaysDeclaredTargetOrigins()
    {
        var entry = new AdditionEntry(
            AdditionId.Parse("ecl.net"),
            AdditionType.Feature,
            "Net",
            "net purpose",
            Ecl.Deployment.ReleaseVersion.Parse("1.0.0"),
            new AdditionPackage("https://example.invalid/net.zip", 10, new string('a', 64)),
            new AdditionCoreApiRange(Ecl.Deployment.ReleaseVersion.Parse("1.0.0"), Ecl.Deployment.ReleaseVersion.Parse("1.0.0")),
            [],
            [],
            DataSchemaVersion: null,
            Platforms: ["windows"],
            Withdrawn: false);
        var prompt = new AdditionConsentPrompt(
        [
            new AdditionConsentPromptEntry(
                entry,
                "ecl-additions",
                SignatureVerified: true,
                IsUpdate: false,
                RequiresAuthorization: true,
                [
                    new AdditionCapabilityPrompt(
                        AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.NetworkHttpRequest),
                        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.NetworkHttpRequest, "1.0.0", Required: false)
                        {
                            Targets = ["https://api.example.com", "https://cdn.example.com"],
                        },
                        AlreadyGranted: false),
                ]),
        ]);

        var viewModel = new AdditionConsentDialogViewModel(prompt, Localizer, new FakeTimeProvider());
        var capability = Assert.Single(Assert.Single(viewModel.Entries).Capabilities);

        Assert.True(capability.HasTargets);
        Assert.Contains("https://api.example.com", capability.TargetsText);
        Assert.Contains("https://cdn.example.com", capability.TargetsText);
    }

    private static AdditionConsentPrompt CreatePrompt()
    {
        var entry = new AdditionEntry(
            AdditionId.Parse("ecl.demo"),
            AdditionType.Feature,
            "Demo",
            "demo purpose",
            Ecl.Deployment.ReleaseVersion.Parse("1.0.0"),
            new AdditionPackage("https://example.invalid/demo.zip", 10, new string('a', 64)),
            new AdditionCoreApiRange(Ecl.Deployment.ReleaseVersion.Parse("1.0.0"), Ecl.Deployment.ReleaseVersion.Parse("1.0.0")),
            [],
            [],
            DataSchemaVersion: null,
            Platforms: ["windows"],
            Withdrawn: false);
        return new AdditionConsentPrompt(
        [
            new AdditionConsentPromptEntry(
                entry,
                "ecl-additions",
                SignatureVerified: true,
                IsUpdate: false,
                RequiresAuthorization: true,
                [
                    new AdditionCapabilityPrompt(
                        AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.SelfDataRead),
                        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
                        AlreadyGranted: false),
                    new AdditionCapabilityPrompt(
                        AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.SelfDataWrite),
                        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: true),
                        AlreadyGranted: false),
                ]),
        ]);
    }

    private static async Task AdvanceSecondAsync(FakeTimeProvider clock, AdditionConsentDialogViewModel viewModel, int seconds)
    {
        var target = viewModel.SecondsRemaining - seconds;
        clock.Advance(TimeSpan.FromSeconds(seconds));
        await WaitUntilAsync(() => viewModel.SecondsRemaining <= target);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "条件未在超时内满足。");
    }

    private sealed class FakeDialogSession : IDialogSession
    {
        public bool IsOpen { get; private set; } = true;

        public bool IsBusy => false;

        public DialogResult? Result { get; private set; }

        public event EventHandler? Closed;

        public void SetBusy(bool isBusy)
        {
        }

        public bool TryClose(DialogOutcome outcome, object? value = null)
        {
            if (!IsOpen)
            {
                return false;
            }

            IsOpen = false;
            Result = new DialogResult(outcome, value);
            Closed?.Invoke(this, EventArgs.Empty);
            return true;
        }
    }
}
