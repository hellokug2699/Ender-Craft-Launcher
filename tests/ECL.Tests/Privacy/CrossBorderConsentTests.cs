// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Http;
using Ecl.Auth;
using Ecl.Configuration;
using Ecl.Configuration.Network;
using Ecl.Configuration.Privacy;
using Ecl.Configuration.Settings;
using Ecl.Core;
using Ecl.Core.Privacy;
using Ecl.Deployment;
using Ecl.Download;
using Ecl.Minecraft.GitHub;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.Tests.Privacy;

public sealed class CrossBorderConsentTests
{
    [Fact]
    public void ConsentLifecyclePreservesChoiceAcrossOtaAndRepromptsOnReinstallOrVersionBump()
    {
        var settings = new InMemorySettingsService();
        var currentInstallId = "install-1";
        var service = new CrossBorderConsentService(settings, () => currentInstallId);

        Assert.Equal(CrossBorderConsentStatus.Unset, service.Status);
        Assert.False(service.IsRestricted);
        Assert.True(service.NeedsPrompt);

        var changedCount = 0;
        service.Changed += (_, _) => changedCount++;

        service.Decline();
        Assert.Equal(CrossBorderConsentStatus.Declined, service.Status);
        Assert.True(service.IsRestricted);
        Assert.False(service.NeedsPrompt);
        Assert.Equal("install-1", service.ConsentedInstallInstanceId);
        Assert.Equal(1, changedCount);

        // OTA 升级不改变 installInstanceId，因此保留用户决定，不重新弹出。
        var afterOta = new CrossBorderConsentService(settings, () => "install-1");
        Assert.True(afterOta.IsRestricted);
        Assert.False(afterOta.NeedsPrompt);

        // 覆盖重装生成新 installInstanceId，应重新征询。
        currentInstallId = "install-2";
        Assert.True(service.NeedsPrompt);

        service.Accept();
        Assert.Equal(CrossBorderConsentStatus.Accepted, service.Status);
        Assert.False(service.IsRestricted);
        Assert.False(service.NeedsPrompt);
        Assert.Equal("install-2", service.ConsentedInstallInstanceId);
        Assert.Equal(2, changedCount);

        // 告知书版本变更时应重新征询。
        settings.TrySetRaw(LauncherKeys.CrossBorderConsentNoticeVersion, "2026-01-01", null, out _);
        Assert.True(service.NeedsPrompt);
    }

    [Fact]
    public async Task InstallManifestWritesAndReadsUniqueInstallInstanceId()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ecl-manifest-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var first = InstallManifestStore.Create(root, "0.9.5");
            var second = InstallManifestStore.Create(root, "0.9.5");
            Assert.False(string.IsNullOrWhiteSpace(first.InstallInstanceId));
            Assert.NotEqual(first.InstallInstanceId, second.InstallInstanceId);

            var written = await InstallManifestStore.WriteAsync(root, first);
            Assert.True(written.IsSuccess);
            Assert.Equal(first.InstallInstanceId, InstallManifestStore.TryReadInstallInstanceId(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://localhost:8080/callback", true)]
    [InlineData("http://127.0.0.1:25565/test", true)]
    [InlineData("https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json", true)]
    [InlineData("https://download.mcbbs.net/maven/test.jar", true)]
    [InlineData("https://mirrors.tuna.tsinghua.edu.cn/test", true)]
    [InlineData("https://api.endercraftlauncher.top/v1/mods/search", false)]
    [InlineData("https://api.modrinth.com/v2/search", false)]
    [InlineData("https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher", false)]
    [InlineData("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", false)]
    [InlineData("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", false)]
    public void HostClassifierAllowsOnlyLoopbackAndKnownDomesticMirrors(string rawUri, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, CrossBorderHostClassifier.IsAllowedInRestrictedMode(new Uri(rawUri)));
    }

    [Fact]
    public async Task RestrictedPolicyHardBlocksHttpMicrosoftAppearanceAndGitHub()
    {
        var policy = new DeclinedPolicy();

        // 1. SettingsHttpClientProvider
        var settings = new InMemorySettingsService();
        settings.TrySetRaw(ProxySettings.ModeKey, "none", null, out _);
        var provider = new SettingsHttpClientProvider(
            settings,
            new NoopProxyCredentialStore(),
            NullLogger<SettingsHttpClientProvider>.Instance,
            policy);
        using var http = provider.CreateClient();
        var blockedHttp = await Assert.ThrowsAsync<HttpRequestException>(() =>
            http.GetAsync("https://api.endercraftlauncher.top/v1/mods/search"));
        Assert.Contains("跨境数据传输", blockedHttp.Message, StringComparison.Ordinal);

        // 2. MicrosoftAuthenticationService
        var ms = new MicrosoftAuthenticationService(new HttpClient(), NullLogger<MicrosoftAuthenticationService>.Instance, policy);
        var begin = ms.BeginSignIn(
            new MicrosoftAuthenticationOptions { ClientId = "a1e97b44-9c00-4a60-8e32-1119fefe7aab" },
            _ => throw new InvalidOperationException("Must not open browser when declined."));
        Assert.False(begin.IsSuccess);
        Assert.Equal(CrossBorderErrors.DeclinedCode, begin.Error?.Code);

        var refresh = await ms.RefreshAsync(
            new MicrosoftAuthenticationOptions { ClientId = "a1e97b44-9c00-4a60-8e32-1119fefe7aab" },
            "refresh-token");
        Assert.False(refresh.IsSuccess);
        Assert.Equal(CrossBorderErrors.DeclinedCode, refresh.Error?.Code);

        // 3. AccountAppearanceService (Microsoft)
        using var env = new TestEnvironment();
        using var di = env.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, Ecl.Tests.Auth.InMemoryCredentialStore>());
        var accounts = di.GetRequiredService<IAccountService>();
        var msAccount = await accounts.AddMicrosoftAsync(
            new Account
            {
                Id = "ms-blocked",
                Type = AccountType.Microsoft,
                Name = "BlockedMs",
                Uuid = "00000000-0000-0000-0000-000000000099",
            },
            new AccountCredentials { MinecraftAccessToken = "token", MicrosoftRefreshToken = "refresh" });
        Assert.True(msAccount.IsSuccess);
        var appearanceService = new AccountAppearanceService(
            accounts,
            di.GetRequiredService<IAuthServerService>(),
            NullLogger<AccountAppearanceService>.Instance,
            new HttpClient(),
            policy);
        var appearance = await appearanceService.GetCurrentAsync(msAccount.Value!);
        Assert.Equal(AccountAppearanceState.Unavailable, appearance.State);
        Assert.Equal("appearance.cross_border_declined", appearance.ReasonCode);

        // 4. GitHubAppAuthService & HttpGitHubApiTransport
        using var ghAuth = new GitHubAppAuthService(new SupportedEmptyGitHubStore(), crossBorderPolicy: policy);
        var startGh = await ghAuth.StartDeviceAuthorizationAsync();
        Assert.False(startGh.IsSuccess);
        Assert.Equal(CrossBorderErrors.DeclinedCode, startGh.Error?.Code);
        Assert.Null(await ghAuth.GetValidAccessTokenAsync());

        using var ghTransport = new HttpGitHubApiTransport(policy);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            ghTransport.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/releases")));
    }

    private sealed class DeclinedPolicy : ICrossBorderTransferPolicy
    {
        public CrossBorderConsentStatus Status => CrossBorderConsentStatus.Declined;

        public string NoticeVersion => "2027-01-02";

        public event EventHandler? Changed { add { } remove { } }

        public bool IsHostAllowed(Uri uri) => CrossBorderHostClassifier.IsAllowedInRestrictedMode(uri);
    }

    private sealed class NoopProxyCredentialStore : IProxyCredentialStore
    {
        public bool IsSupported => false;

        public Result<ProxyCredential?> Read(ProxyEndpoint endpoint) => Result<ProxyCredential?>.Ok(null);

        public Result Save(ProxyEndpoint endpoint, ProxyCredential credential) => Result.Ok();

        public Result Delete(ProxyEndpoint endpoint) => Result.Ok();
    }

    private sealed class SupportedEmptyGitHubStore : IGitHubCredentialStore
    {
        public bool IsSupported => true;

        public Task<Result<GitHubStoredCredential?>> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<GitHubStoredCredential?>.Ok(null));

        public Task<Result> WriteAsync(GitHubStoredCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<Result> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public event EventHandler<SettingsChangedEventArgs>? Changed;

        public IReadOnlyList<OptionDefinition> GetDefinitions(OptionScope? scope = null) => [];

        public OptionDefinition GetDefinition(string key) => throw new KeyNotFoundException(key);

        public T? Get<T>(string key, string? instanceId = null)
        {
            if (!_values.TryGetValue(key, out var raw))
            {
                return default;
            }

            if (typeof(T) == typeof(string))
            {
                return (T)(object)raw;
            }

            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b))
            {
                return (T)(object)b;
            }

            return default;
        }

        public string GetRawString(string key, string? instanceId = null) =>
            _values.TryGetValue(key, out var raw) ? raw : string.Empty;

        public SettingsValueSource GetSource(string key, string? instanceId = null) =>
            _values.ContainsKey(key) ? SettingsValueSource.Global : SettingsValueSource.Default;

        public bool IsVisible(OptionDefinition definition, string? instanceId = null) => true;

        public bool TrySetRaw(string key, string? rawValue, string? instanceId, out string? error)
        {
            error = null;
            if (rawValue is null)
            {
                _values.Remove(key);
            }
            else
            {
                _values[key] = rawValue;
            }

            Changed?.Invoke(this, new SettingsChangedEventArgs(key, instanceId));
            return true;
        }

        public bool TryClear(string key, string? instanceId, out string? error)
        {
            error = null;
            _values.Remove(key);
            Changed?.Invoke(this, new SettingsChangedEventArgs(key, instanceId));
            return true;
        }
    }
}
