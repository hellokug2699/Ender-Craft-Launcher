// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Auth;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Download;
using Ecl.Minecraft.Engine.Files;
using Ecl.Minecraft.Engine.Transactions;
using Ecl.Minecraft.Instances;
using Ecl.TestAddition;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecl.Tests.Additions;

/// <summary>
/// ADR 0053/0055 扩展层次：网络（声明来源）、实例（元数据/文件读取/事务写入）、凭据代理（脱敏）
/// 的能力校验、目标范围与调用边界；以及 Core 网关与隔离进程 IPC 的端到端连接。
/// </summary>
public sealed class AdditionGatewayTests
{
    [Fact]
    public void NetworkCapabilityRequiresDeclaredHttpsOriginsAndRejectsRawCredentialCapabilities()
    {
        var missing = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.NetworkHttpRequest,
            "1.0.0",
            Required: true);
        Assert.Equal(
            "additions.capability_scope_missing",
            AdditionCapabilityCatalog.ResolveDeclaration(missing).Error?.Code);

        var insecure = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.NetworkHttpRequest,
            "1.0.0",
            Required: true)
        {
            Targets = ["http://api.example.com"],
        };
        Assert.Equal(
            "additions.capability_target_invalid",
            AdditionCapabilityCatalog.ResolveDeclaration(insecure).Error?.Code);

        var valid = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.NetworkHttpRequest,
            "1.0.0",
            Required: true)
        {
            Targets = ["https://api.example.com:443"],
        };
        Assert.True(AdditionCapabilityCatalog.ResolveDeclaration(valid).IsSuccess);
        Assert.Equal("https://api.example.com", AdditionCapabilityCatalog.EffectiveScope(
            AdditionCapabilityCatalog.Supported.Single(item => item.Id == AdditionCapabilityCatalog.NetworkHttpRequest),
            valid));

        var unexpected = new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.SelfDataRead,
            "1.0.0",
            Required: false)
        {
            Targets = ["https://api.example.com"],
        };
        Assert.Equal(
            "additions.capability_target_unexpected",
            AdditionCapabilityCatalog.ResolveDeclaration(unexpected).Error?.Code);

        var rawCredential = new AdditionCapabilityDeclaration("ecl.auth.credentials.read", "1.0.0", Required: true);
        Assert.Equal(
            "additions.capability_unknown",
            AdditionCapabilityCatalog.ResolveDeclaration(rawCredential).Error?.Code);
    }

    [Fact]
    public async Task BrokerEnforcesNetworkInstanceAndCredentialCallsAndRevocation()
    {
        using var fixture = new GatewayFixture();
        var declarations = AllCapabilityDeclarations();
        var installed = await fixture.InstallAndGrantAsync(declarations);
        var network = new FakeNetworkGateway();
        var instances = new FakeInstanceGateway();
        var credentials = new FakeCredentialGateway();
        var broker = new AdditionResourceBroker(
            fixture.StateStore,
            fixture.Manager,
            fixture.AdditionsRoot,
            new AdditionRuntimeGateways(network, instances, credentials));

        var allowed = await broker.SendHttpAsync(
            installed.Id,
            new AdditionHttpRequest("GET", "https://api.example.com/v1/ping", new Dictionary<string, string>(), null));
        Assert.True(allowed.Success);
        Assert.Equal(200, allowed.StatusCode);
        Assert.Equal("pong", Encoding.UTF8.GetString(allowed.Content!));
        Assert.Single(network.Requests);

        var deniedTarget = await broker.SendHttpAsync(
            installed.Id,
            new AdditionHttpRequest("GET", "https://evil.example.com/v1", new Dictionary<string, string>(), null));
        Assert.Equal("additions.capability_target_denied", deniedTarget.ErrorCode);
        Assert.Single(network.Requests);

        var invalidUrl = await broker.SendHttpAsync(
            installed.Id,
            new AdditionHttpRequest("GET", "http://api.example.com/v1", new Dictionary<string, string>(), null));
        Assert.Equal("additions.network_url_invalid", invalidUrl.ErrorCode);

        var forbiddenHeader = await broker.SendHttpAsync(
            installed.Id,
            new AdditionHttpRequest(
                "GET",
                "https://api.example.com/v1",
                new Dictionary<string, string> { ["Authorization"] = "Bearer secret" },
                null));
        Assert.Equal("additions.network_header_denied", forbiddenHeader.ErrorCode);

        var forbiddenMethod = await broker.SendHttpAsync(
            installed.Id,
            new AdditionHttpRequest("DELETE", "https://api.example.com/v1", new Dictionary<string, string>(), null));
        Assert.Equal("additions.network_method_denied", forbiddenMethod.ErrorCode);

        var listed = await broker.ListInstancesAsync(installed.Id);
        Assert.True(listed.IsSuccess);
        Assert.Equal(["inst-a", "inst-b"], listed.Value!.Select(item => item.Id).ToArray());

        var read = await broker.ReadInstanceFileAsync(installed.Id, "inst-a", "config/example.toml");
        Assert.True(read.Success);
        Assert.Equal("value", Encoding.UTF8.GetString(read.Content!));

        var escaped = await broker.ReadInstanceFileAsync(installed.Id, "inst-a", "../outside.txt");
        Assert.Equal("additions.instance_path_invalid", escaped.ErrorCode);

        var written = await broker.WriteInstanceFileAsync(
            installed.Id,
            "inst-a",
            "config/example.toml",
            Encoding.UTF8.GetBytes("new"));
        Assert.True(written.Success);
        Assert.Equal("new", Encoding.UTF8.GetString(instances.LastWritten!));

        var credential = await broker.ExecuteCredentialOperationAsync(installed.Id, "account.summary", null);
        Assert.True(credential.Success);
        Assert.Equal("{\"id\":\"acc-1\"}", credential.PayloadJson);

        var credentialInvalid = await broker.ExecuteCredentialOperationAsync(installed.Id, "raw tokens", null);
        Assert.Equal("additions.credential_operation_invalid", credentialInvalid.ErrorCode);

        // 撤销网络与实例写入授权后，后续调用立即被拒绝且不触达网关。
        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.NetworkHttpRequest).IsSuccess);
        var networkCallsBefore = network.Requests.Count;
        var revokedNetwork = await broker.SendHttpAsync(
            installed.Id,
            new AdditionHttpRequest("GET", "https://api.example.com/v1", new Dictionary<string, string>(), null));
        Assert.Equal("additions.capability_denied", revokedNetwork.ErrorCode);
        Assert.Equal(networkCallsBefore, network.Requests.Count);

        Assert.True(fixture.Manager.RevokeCapability(installed, AdditionCapabilityCatalog.InstanceFilesWrite).IsSuccess);
        var revokedWrite = await broker.WriteInstanceFileAsync(
            installed.Id,
            "inst-a",
            "config/example.toml",
            Encoding.UTF8.GetBytes("blocked"));
        Assert.Equal("additions.capability_denied", revokedWrite.ErrorCode);
        Assert.Equal("new", Encoding.UTF8.GetString(instances.LastWritten!));

        var noGateway = new AdditionResourceBroker(fixture.StateStore, fixture.Manager, fixture.AdditionsRoot);
        var unavailable = await noGateway.ExecuteCredentialOperationAsync(installed.Id, "account.summary", null);
        Assert.Equal("additions.gateway_unavailable", unavailable.ErrorCode);
    }

    [Fact]
    public async Task RuntimeBridgesNetworkInstanceAndCredentialHostApiOverIpc()
    {
        using var fixture = new GatewayFixture();
        var declarations = AllCapabilityDeclarations();
        var package = AdditionsTestData.CreatePackage(
            fixture.PackageDirectory,
            "ecl.gateway",
            "1.0.0",
            capabilities: declarations);
        Assert.True((await fixture.Installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions")).IsSuccess);
        var record = fixture.StateStore.Load().Document.Additions.Single();
        AdditionsTestData.GrantAll(fixture.Manager, package.Entry, record, "ecl-additions");

        var network = new FakeNetworkGateway();
        var instances = new FakeInstanceGateway();
        var credentials = new FakeCredentialGateway();
        var runtime = new AdditionRuntime(
            fixture.StateStore,
            fixture.AdditionsRoot,
            ReleaseVersion.Parse("1.0.0"),
            capabilityManager: fixture.Manager,
            gateways: new AdditionRuntimeGateways(network, instances, credentials));
        await using var _ = runtime;
        var activated = await runtime.ActivateAsync(package.Entry.Id);
        Assert.True(activated.IsSuccess, activated.Error?.ToString());

        var http = await runtime.ExecuteAsync(package.Entry.Id, "http", "https://api.example.com/v1");
        Assert.True(http.IsSuccess, http.Error?.ToString());
        Assert.Equal("200|pong", http.Value);

        var listed = await runtime.ExecuteAsync(package.Entry.Id, "instances");
        Assert.True(listed.IsSuccess, listed.Error?.ToString());
        Assert.Equal("inst-a,inst-b", listed.Value);

        var read = await runtime.ExecuteAsync(package.Entry.Id, "read-instance", "inst-a|config/example.toml");
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Equal("value", read.Value);

        var write = await runtime.ExecuteAsync(package.Entry.Id, "write-instance", "inst-a|config/example.toml|new");
        Assert.True(write.IsSuccess, write.Error?.ToString());
        Assert.Equal("written", write.Value);
        Assert.Equal("new", Encoding.UTF8.GetString(instances.LastWritten!));

        var credential = await runtime.ExecuteAsync(package.Entry.Id, "credential", "account.summary");
        Assert.True(credential.IsSuccess, credential.Error?.ToString());
        Assert.Equal("{\"id\":\"acc-1\"}", credential.Value);
        Assert.Single(network.Requests);
        Assert.Equal(1, instances.ListCalls);
        Assert.Equal(1, credentials.Calls);
    }

    [Fact]
    public async Task HostManagedInstanceGatewayUsesInstanceEngineAndTransactions()
    {
        using var environment = new TestEnvironment();
        await using var provider = environment.CreateServices();
        var instances = provider.GetRequiredService<IInstanceService>();
        var created = await instances.CreateAsync("Gateway", "1.21.1");
        Assert.True(created.IsSuccess, created.Error?.ToString());
        var instance = created.Value!;
        var gameDirectory = environment.Paths.GetInstanceGameDirectory(instance.Id);
        Directory.CreateDirectory(Path.Combine(gameDirectory, "config"));
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "config", "example.toml"), "key = \"value\"\n");

        var gateway = new HostManagedInstanceGateway(
            instances,
            provider.GetRequiredService<InstanceFileAccessService>(),
            provider.GetRequiredService<IInstanceTransactionService>());

        var listed = await gateway.ListAsync();
        Assert.True(listed.IsSuccess, listed.Error?.ToString());
        var summary = Assert.Single(listed.Value!);
        Assert.Equal(instance.Id, summary.Id);
        Assert.Equal("Gateway", summary.Name);

        var read = await gateway.ReadFileAsync(instance.Id, "config/example.toml");
        Assert.True(read.IsSuccess, read.Error?.ToString());
        Assert.Contains("value", Encoding.UTF8.GetString(read.Value!));

        var escaped = await gateway.ReadFileAsync(instance.Id, "../outside.txt");
        Assert.Equal("additions.instance_path_invalid", escaped.Error?.Code);

        var written = await gateway.WriteFileAsync(
            instance.Id,
            "config/example.toml",
            Encoding.UTF8.GetBytes("key = \"new\"\n"));
        Assert.True(written.IsSuccess, written.Error?.ToString());
        Assert.Equal("key = \"new\"\n", await File.ReadAllTextAsync(Path.Combine(gameDirectory, "config", "example.toml")));

        var invalidWrite = await gateway.WriteFileAsync(instance.Id, "../outside.txt", [1]);
        Assert.False(invalidWrite.IsSuccess);

        var missing = await gateway.ReadFileAsync("not-an-instance", "config/example.toml");
        Assert.False(missing.IsSuccess);
    }

    [Fact]
    public async Task HostManagedCredentialGatewayReturnsOnlySanitizedSummary()
    {
        var account = new Account
        {
            Id = "acc-1",
            Type = AccountType.Microsoft,
            Name = "Player",
            Uuid = "00000000000000000000000000000001",
            AccessToken = "secret-access-token",
            RefreshToken = "secret-refresh-token",
            ClientToken = "secret-client-token",
        };
        var gateway = new HostManagedCredentialGateway(new FakeAccountService(account));

        var result = await gateway.ExecuteAsync(AdditionId.Parse("ecl.demo"), AdditionCredentialOperations.AccountSummary, null);
        Assert.True(result.IsSuccess, result.Error?.ToString());
        Assert.Contains("acc-1", result.Value);
        Assert.Contains("Player", result.Value);
        Assert.DoesNotContain("secret-access-token", result.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-refresh-token", result.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-client-token", result.Value, StringComparison.Ordinal);

        var denied = await gateway.ExecuteAsync(AdditionId.Parse("ecl.demo"), "tokens.read", null);
        Assert.Equal("additions.credential_operation_denied", denied.Error?.Code);

        var payload = await gateway.ExecuteAsync(AdditionId.Parse("ecl.demo"), AdditionCredentialOperations.AccountSummary, "{\"accountId\":\"other\"}");
        Assert.Equal("additions.credential_payload_invalid", payload.Error?.Code);

        var noAccount = new HostManagedCredentialGateway(new FakeAccountService(null));
        Assert.Equal(
            "additions.credential_no_account",
            (await noAccount.ExecuteAsync(AdditionId.Parse("ecl.demo"), AdditionCredentialOperations.AccountSummary, null)).Error?.Code);

        // 白名单新增 account.list：只返回脱敏摘要列表，不接受参数，也不暴露令牌字段。
        var list = await gateway.ExecuteAsync(AdditionId.Parse("ecl.demo"), AdditionCredentialOperations.AccountList, "{}");
        Assert.True(list.IsSuccess, list.Error?.ToString());
        Assert.Contains("acc-1", list.Value);
        Assert.Contains("\"count\":1", list.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-access-token", list.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-refresh-token", list.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-client-token", list.Value, StringComparison.Ordinal);
        Assert.Equal(3, AdditionCredentialOperations.Supported.Count);
        Assert.True(AdditionCredentialOperations.Supported.ContainsKey(AdditionCredentialOperations.AccountSummary));
        Assert.True(AdditionCredentialOperations.Supported.ContainsKey(AdditionCredentialOperations.AccountList));
        Assert.True(AdditionCredentialOperations.Supported.ContainsKey(AdditionCredentialOperations.AccountCapabilities));

        var listWithPayload = await gateway.ExecuteAsync(
            AdditionId.Parse("ecl.demo"),
            AdditionCredentialOperations.AccountList,
            "{\"includeTokens\":true}");
        Assert.Equal("additions.credential_payload_invalid", listWithPayload.Error?.Code);
        var rawToken = await gateway.ExecuteAsync(AdditionId.Parse("ecl.demo"), "account.token", null);
        Assert.Equal("additions.credential_operation_denied", rawToken.Error?.Code);
    }

    [Fact]
    public async Task HostManagedNetworkGatewayUsesNoRedirectClientAndBoundsResponse()
    {
        var provider = new FakeHttpClientProvider((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Content = new StringContent("moved"),
            Headers = { Location = new Uri("https://other.example.com/") },
        }));
        var gateway = new HostManagedNetworkGateway(provider);
        var response = await gateway.SendAsync(new AdditionHttpRequest(
            "GET",
            "https://api.example.com/v1",
            new Dictionary<string, string> { ["Accept"] = "application/json" },
            null));
        Assert.True(response.Success);
        Assert.Equal(302, response.StatusCode);
        Assert.Equal("https://other.example.com/", response.Location);
        Assert.True(provider.UpdateClientRequested);
        Assert.False(provider.RedirectClientRequested);
        Assert.Equal("moved", Encoding.UTF8.GetString(response.Content!));

        var largeProvider = new FakeHttpClientProvider((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[AdditionNetworkPolicy.MaxResponseBytes + 1]),
        }));
        var tooLarge = await new HostManagedNetworkGateway(largeProvider)
            .SendAsync(new AdditionHttpRequest("GET", "https://api.example.com/v1", new Dictionary<string, string>(), null));
        Assert.False(tooLarge.Success);
        Assert.Equal("additions.network_response_too_large", tooLarge.ErrorCode);
    }

    private static IReadOnlyList<AdditionCapabilityDeclaration> AllCapabilityDeclarations() =>
    [
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataRead, "1.0.0", Required: false),
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.SelfDataWrite, "1.0.0", Required: false),
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.NetworkHttpRequest, "1.0.0", Required: true)
        {
            Targets = ["https://api.example.com"],
        },
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceMetadataRead, "1.0.0", Required: false),
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesRead, "1.0.0", Required: false),
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.InstanceFilesWrite, "1.0.0", Required: false),
        new AdditionCapabilityDeclaration(AdditionCapabilityCatalog.CredentialProxyRequest, "1.0.0", Required: false),
    ];

    private sealed class GatewayFixture : IDisposable
    {
        public GatewayFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "ecl-addition-gateway-tests", Guid.NewGuid().ToString("N"));
            PackageDirectory = Path.Combine(Root, "packages");
            AdditionsRoot = Path.Combine(Root, "additions");
            Directory.CreateDirectory(PackageDirectory);
            StateStore = new AdditionStateStore(Path.Combine(AdditionsRoot, "installed.json"));
            Manager = new AdditionCapabilityManager(new AdditionGrantStore(Path.Combine(AdditionsRoot, "grants.json")));
            Installer = new AdditionInstaller(
                new LocalAdditionPackageProvider(PackageDirectory),
                StateStore,
                AdditionsRoot);
        }

        public string Root { get; }

        public string PackageDirectory { get; }

        public string AdditionsRoot { get; }

        public AdditionStateStore StateStore { get; }

        public AdditionCapabilityManager Manager { get; }

        public AdditionInstaller Installer { get; }

        public async Task<InstalledAddition> InstallAndGrantAsync(
            IReadOnlyList<AdditionCapabilityDeclaration> capabilities)
        {
            var package = AdditionsTestData.CreatePackage(
                PackageDirectory,
                "ecl.gateway",
                "1.0.0",
                capabilities: capabilities);
            var installed = await Installer.InstallAsync(package.Entry, publisherKeyId: "ecl-additions");
            Assert.True(installed.IsSuccess, installed.Error?.ToString());
            var record = StateStore.Load().Document.Additions.Single();
            AdditionsTestData.GrantAll(Manager, package.Entry, record, "ecl-additions");
            return record;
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
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeNetworkGateway : IAdditionNetworkGateway
    {
        public List<AdditionHttpRequest> Requests { get; } = [];

        public Task<AdditionHttpResponse> SendAsync(AdditionHttpRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AdditionHttpResponse(
                true,
                200,
                "text/plain",
                Encoding.UTF8.GetBytes("pong"),
                null,
                null,
                null));
        }
    }

    private sealed class FakeInstanceGateway : IAdditionInstanceGateway
    {
        public int ListCalls { get; private set; }

        public byte[]? LastWritten { get; private set; }

        public Task<Result<IReadOnlyList<AdditionInstanceSummary>>> ListAsync(CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult(Result<IReadOnlyList<AdditionInstanceSummary>>.Ok(
            [
                new AdditionInstanceSummary("inst-a", "Instance A", "1.21.1", "fabric", "0.16.0"),
                new AdditionInstanceSummary("inst-b", "Instance B", "1.20.1", "vanilla", null),
            ]));
        }

        public Task<Result<byte[]>> ReadFileAsync(
            string instanceId,
            string relativePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                instanceId == "inst-a" && relativePath == "config/example.toml"
                    ? Result<byte[]>.Ok(Encoding.UTF8.GetBytes("value"))
                    : Result<byte[]>.Fail("additions.instance_path_invalid", "测试路径无效。"));

        public Task<Result> WriteFileAsync(
            string instanceId,
            string relativePath,
            byte[] content,
            CancellationToken cancellationToken = default)
        {
            LastWritten = content;
            return Task.FromResult(Result.Ok());
        }

        public Task<Result<AdditionInstanceFileRange>> ReadFileRangeAsync(
            string instanceId,
            string relativePath,
            long offset,
            int length,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionInstanceFileRange>.Fail("additions.instance_stream_unavailable", "测试网关不支持分块读取。"));

        public Task<Result<AdditionInstanceDirectoryListing>> ListDirectoryAsync(
            string instanceId,
            string relativePath,
            int maxEntries,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AdditionInstanceDirectoryListing>.Fail("additions.instance_list_unavailable", "测试网关不支持目录列举。"));
    }

    private sealed class FakeCredentialGateway : IAdditionCredentialGateway
    {
        public int Calls { get; private set; }

        public Task<Result<string>> ExecuteAsync(
            AdditionId caller,
            string operation,
            string? payloadJson,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Result<string>.Ok("{\"id\":\"acc-1\"}"));
        }
    }

    private sealed class FakeAccountService(Account? account) : IAccountService
    {
        public Task<IReadOnlyList<Account>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Account>>(account is null ? [] : [account]);

        public Task<Account?> GetDefaultAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(account);

        public Task<Account?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(account is not null && account.Id == accountId ? account : null);

        public Task<Result<Account>> AddOfflineAsync(string name, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> AddAsync(Account item, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> AddMicrosoftAsync(Account item, AccountCredentials credentials, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> AddThirdPartyAsync(Account item, AccountCredentials credentials, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> RemoveAsync(string accountId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> SetDefaultAsync(string accountId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> RefreshAsync(string accountId, MicrosoftAuthenticationOptions options, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> EnsureFreshAsync(Account item, MicrosoftAuthenticationOptions options, TimeSpan margin, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> EnsureThirdPartyFreshAsync(Account item, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> SignInThirdPartyAsync(string authServerId, string username, string password, bool makeDefault = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> ReauthenticateThirdPartyAsync(string accountId, string password, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<AuthlibSession>> PrepareThirdPartyReauthenticationAsync(string accountId, string password, AuthServer targetServer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Account>> ApplyThirdPartyReauthenticationAsync(string accountId, AuthlibSession session, AuthServer targetServer, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeHttpClientProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : IHttpClientProvider
    {
        public bool UpdateClientRequested { get; private set; }

        public bool RedirectClientRequested { get; private set; }

        public HttpClient CreateClient()
        {
            RedirectClientRequested = true;
            return new HttpClient(new DelegateHandler(handler));
        }

        public HttpClient CreateUpdateClient()
        {
            UpdateClientRequested = true;
            return new HttpClient(new DelegateHandler(handler));
        }

        private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                handler(request, cancellationToken);
        }
    }
}
