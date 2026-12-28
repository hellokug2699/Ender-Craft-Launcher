// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Minecraft.GitHub;
using Xunit;

namespace Ecl.Tests.GitHub;

public sealed class GitHubAuthAndWriteTests
{
    [Fact]
    public async Task DeviceFlowStartsPollsRateLimitsAndStoresProtectedCredentialWithoutExposingToken()
    {
        var store = new MemoryCredentialStore();
        var now = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var phase = "pending";
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://github.com/login/device/code", StringComparison.Ordinal))
            {
                return Json(
                    """
                    {"device_code":"dev-secret","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}
                    """);
            }

            return phase switch
            {
                "pending" => Json("""{"error":"authorization_pending","error_description":"pending"}"""),
                "slow_down" => Json("""{"error":"slow_down","interval":10}"""),
                _ => Json(
                    """
                    {"access_token":"ghu_secret_token","expires_in":28800,"refresh_token":"ghr_refresh_token","refresh_token_expires_in":15897600,"token_type":"bearer"}
                    """),
            };
        });
        var auth = new GitHubAppAuthService(
            store,
            clientId: "Iv23liNYkfytw9kJmxuR",
            messageHandler: handler,
            utcNow: () => now);

        Assert.True(auth.IsSupported);
        Assert.Equal(GitHubAppDefaults.ClientId, auth.ClientId);

        var started = await auth.StartDeviceAuthorizationAsync();
        Assert.True(started.IsSuccess, started.Error?.ToString());
        Assert.Equal("ABCD-EFGH", started.Value!.UserCode);
        Assert.Equal("https://github.com/login/device", started.Value.VerificationUri);
        Assert.Contains("client_id=Iv23liNYkfytw9kJmxuR", handler.Requests[0].RequestUri!.Query);
        Assert.Contains("scope=offline_access", handler.Requests[0].RequestUri!.Query);

        var pending = await auth.PollAuthorizationAsync();
        Assert.True(pending.IsSuccess, pending.Error?.ToString());
        Assert.Equal(GitHubAuthorizationPollStatus.Pending, pending.Value!.Status);
        Assert.DoesNotContain("ghu_secret_token", JsonSerializer.Serialize(pending.Value));

        // 未达到最小轮询间隔时不重复请求 GitHub。
        var tooEarly = await auth.PollAuthorizationAsync();
        Assert.Equal(GitHubAuthorizationPollStatus.Pending, tooEarly.Value!.Status);
        Assert.Equal(2, handler.Requests.Count);

        now = now.AddSeconds(6);
        phase = "slow_down";
        var slow = await auth.PollAuthorizationAsync();
        Assert.Equal(GitHubAuthorizationPollStatus.SlowDown, slow.Value!.Status);
        Assert.Equal(10, slow.Value.RetryAfterSeconds);

        now = now.AddSeconds(11);
        phase = "success";
        var connected = await auth.PollAuthorizationAsync();
        Assert.True(connected.IsSuccess, connected.Error?.ToString());
        Assert.Equal(GitHubAuthorizationPollStatus.Connected, connected.Value!.Status);
        Assert.DoesNotContain("ghu_secret_token", JsonSerializer.Serialize(connected.Value));
        Assert.DoesNotContain("ghr_refresh_token", JsonSerializer.Serialize(connected.Value));
        Assert.Equal("ghu_secret_token", store.Credential!.AccessToken);
        Assert.Equal("ghr_refresh_token", store.Credential.RefreshToken);
        Assert.Equal(now.AddSeconds(28800), store.Credential.AccessTokenExpiresAtUtc);

        var isConnected = await auth.IsConnectedAsync();
        Assert.True(isConnected.IsSuccess && isConnected.Value);
        Assert.Equal("ghu_secret_token", await auth.GetValidAccessTokenAsync());

        var signedOut = await auth.SignOutAsync();
        Assert.True(signedOut.IsSuccess);
        Assert.Null(store.Credential);
    }

    [Fact]
    public async Task ExpiredAccessTokenIsRefreshedWithStoredRefreshToken()
    {
        var now = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var store = new MemoryCredentialStore
        {
            Credential = new GitHubStoredCredential(
                "ghu_old",
                "ghr_refresh_1",
                now.AddMinutes(-1),
                now.AddDays(30)),
        };
        var handler = new StubHandler(_ => Json(
            """
            {"access_token":"ghu_new","expires_in":28800,"refresh_token":"ghr_refresh_2","refresh_token_expires_in":15897600,"token_type":"bearer"}
            """));
        var auth = new GitHubAppAuthService(store, messageHandler: handler, utcNow: () => now);

        var token = await auth.GetValidAccessTokenAsync();
        Assert.Equal("ghu_new", token);
        Assert.Equal("ghu_new", store.Credential!.AccessToken);
        Assert.Equal("ghr_refresh_2", store.Credential.RefreshToken);
        Assert.Contains("grant_type=refresh_token", handler.Requests[0].RequestUri!.Query);
        Assert.Contains("refresh_token=ghr_refresh_1", handler.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task DeviceFlowDisabledIsReportedExplicitly()
    {
        var store = new MemoryCredentialStore();
        var auth = new GitHubAppAuthService(
            store,
            messageHandler: new StubHandler(_ => Json("""{"error":"device_flow_disabled"}""")));

        var started = await auth.StartDeviceAuthorizationAsync();
        Assert.False(started.IsSuccess);
        Assert.Equal("github.auth_device_flow_disabled", started.Error?.Code);
        Assert.Null(store.Credential);
    }

    [Fact]
    public async Task WindowsDpapiCredentialStoreRoundTripsWithoutPlaintextOnDisk()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var environment = new TestEnvironment();
        var store = new WindowsDpapiGitHubCredentialStore(environment.Paths);
        Assert.True(store.IsSupported);
        var credential = new GitHubStoredCredential(
            "ghu_dpapi_secret",
            "ghr_dpapi_refresh",
            DateTimeOffset.UtcNow.AddHours(1),
            DateTimeOffset.UtcNow.AddDays(30));

        var written = await store.WriteAsync(credential);
        Assert.True(written.IsSuccess, written.Error?.ToString());
        var loaded = await store.ReadAsync();
        Assert.True(loaded.IsSuccess, loaded.Error?.ToString());
        Assert.Equal(credential.AccessToken, loaded.Value!.AccessToken);
        Assert.Equal(credential.RefreshToken, loaded.Value.RefreshToken);

        var file = Directory.EnumerateFiles(environment.Paths.ConfigDirectory, "github-app-credentials.dat", SearchOption.AllDirectories).Single();
        var raw = await File.ReadAllBytesAsync(file);
        Assert.DoesNotContain("ghu_dpapi_secret", Encoding.UTF8.GetString(raw));

        var cleared = await store.ClearAsync();
        Assert.True(cleared.IsSuccess);
        var afterClear = await store.ReadAsync();
        Assert.True(afterClear.IsSuccess);
        Assert.Null(afterClear.Value);
    }

    [Fact]
    public async Task UpdateIssueAllowsAuthorAndRejectsOtherUsers()
    {
        using var environment = new TestEnvironment();
        var transport = new FakeTransport(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/user")
            {
                return Json(HttpStatusCode.OK, """{"login":"alice"}""");
            }

            if (path.EndsWith("/issues/7", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, IssueJson("alice", "NONE"));
            }

            if (path.EndsWith("/issues/7", StringComparison.Ordinal) && request.Method == HttpMethod.Patch)
            {
                return Json(HttpStatusCode.OK, IssueJson("alice", "NONE", "\"Updated\"", "\"New body\""));
            }

            throw new InvalidOperationException("未预期请求：" + request.Method + " " + path);
        });
        var client = new GitHubApiClient(transport, new FixedTokenStore("secret-token"), environment.Paths);

        var updated = await client.UpdateIssueAsync(7, "Updated", "New body");
        Assert.True(updated.IsSuccess, updated.Error?.ToString());
        Assert.Equal("Updated", updated.Value!.Title);
        var patch = Assert.Single(transport.Requests, request => request.Method == HttpMethod.Patch);
        Assert.Equal("Bearer", patch.AuthorizationScheme);
        Assert.Equal("secret-token", patch.AuthorizationParameter);
        Assert.Contains("\"title\":\"Updated\"", patch.Body);
        Assert.Contains("\"body\":\"New body\"", patch.Body);

        var otherTransport = new FakeTransport(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/user")
            {
                return Json(HttpStatusCode.OK, """{"login":"bob"}""");
            }

            return Json(HttpStatusCode.OK, IssueJson("alice", "NONE"));
        });
        var other = new GitHubApiClient(otherTransport, new FixedTokenStore("secret-token"), environment.Paths);
        var forbidden = await other.UpdateIssueAsync(7, "Updated", "Body");
        Assert.False(forbidden.IsSuccess);
        Assert.Equal("github.forbidden", forbidden.Error?.Code);
        Assert.DoesNotContain(otherTransport.Requests, request => request.Method == HttpMethod.Patch);

        var pullTransport = new FakeTransport(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path == "/user"
                ? Json(HttpStatusCode.OK, """{"login":"alice"}""")
                : Json(HttpStatusCode.OK, IssueJson("alice", "NONE", pullRequest: true));
        });
        var pullClient = new GitHubApiClient(pullTransport, new FixedTokenStore("secret-token"), environment.Paths);
        var pull = await pullClient.CloseIssueAsync(7);
        Assert.False(pull.IsSuccess);
        Assert.Equal("github.invalid_target", pull.Error?.Code);
    }

    [Fact]
    public async Task CloseIssueSendsClosedStateForAuthor()
    {
        using var environment = new TestEnvironment();
        var transport = new FakeTransport(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/user")
            {
                return Json(HttpStatusCode.OK, """{"login":"alice"}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, IssueJson("alice", "NONE"));
            }

            return Json(HttpStatusCode.OK, IssueJson("alice", "NONE", state: "closed"));
        });
        var client = new GitHubApiClient(transport, new FixedTokenStore("secret-token"), environment.Paths);

        var closed = await client.CloseIssueAsync(7);
        Assert.True(closed.IsSuccess, closed.Error?.ToString());
        Assert.Equal("closed", closed.Value!.State);
        var patch = Assert.Single(transport.Requests, request => request.Method == HttpMethod.Patch);
        Assert.Contains("\"state\":\"closed\"", patch.Body);
    }

    [Fact]
    public async Task HostGatewayShapesAuthorizedResponsesWithoutToken()
    {
        using var environment = new TestEnvironment();
        var transport = new FakeTransport(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/user")
            {
                return Json(HttpStatusCode.OK, """{"login":"alice"}""");
            }

            return Json(HttpStatusCode.Created, IssueJson("alice", "OWNER", number: 12));
        });
        var client = new GitHubApiClient(transport, new FixedTokenStore("secret-token"), environment.Paths);
        var gateway = new HostManagedGitHubGateway(client);

        var account = await gateway.ExecuteAsync(AdditionId.Parse("ecl.github-project-center"), "account", null);
        Assert.True(account.IsSuccess, account.Error?.ToString());
        Assert.Contains("\"login\":\"alice\"", account.Value);
        Assert.DoesNotContain("secret-token", account.Value);

        var created = await gateway.ExecuteAsync(
            AdditionId.Parse("ecl.github-project-center"),
            "create-issue",
            "{\"title\":\"Bug\",\"body\":\"Details\"}");
        Assert.True(created.IsSuccess, created.Error?.ToString());
        using (var document = JsonDocument.Parse(created.Value!))
        {
            Assert.Equal(12, document.RootElement.GetProperty("issue").GetProperty("number").GetInt32());
            Assert.Equal("https://github.com/hellokug2699/Ender-Craft-Launcher/issues/12",
                document.RootElement.GetProperty("issue").GetProperty("htmlUrl").GetString());
        }

        Assert.DoesNotContain("secret-token", created.Value);
        var invalid = await gateway.ExecuteAsync(
            AdditionId.Parse("ecl.github-project-center"),
            "create-issue",
            "{\"title\":\"Bug\",\"body\":\"Details\"");
        Assert.False(invalid.IsSuccess);
        Assert.Equal("github.payload_invalid", invalid.Error?.Code);
    }

    [Fact]
    public void GitHubAuthorizationCapabilitiesAreKnownAndRejectExtraTargets()
    {
        var read = AdditionCapabilityCatalog.ResolveDeclaration(new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.GitHubAuthorizedRead, "1.0.0", Required: false, Purpose: "read"));
        Assert.True(read.IsSuccess, read.Error?.ToString());

        var write = AdditionCapabilityCatalog.ResolveDeclaration(new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.GitHubAuthorizedWrite, "1.0.0", Required: false, Purpose: "write"));
        Assert.True(write.IsSuccess, write.Error?.ToString());
        Assert.True(write.Value!.Operations.HasFlag(AdditionCapabilityOperations.Create));
        Assert.True(write.Value.Operations.HasFlag(AdditionCapabilityOperations.Write));

        var withTarget = AdditionCapabilityCatalog.ResolveDeclaration(new AdditionCapabilityDeclaration(
            AdditionCapabilityCatalog.GitHubAuthorizedWrite, "1.0.0", Required: false, Purpose: "write")
        {
            Targets = ["https://api.github.com"],
        });
        Assert.False(withTarget.IsSuccess);
        Assert.Equal("additions.capability_target_unexpected", withTarget.Error?.Code);
    }

    private static string IssueJson(
        string author,
        string association,
        string title = "\"Title\"",
        string body = "\"Body\"",
        string state = "open",
        int number = 7,
        bool pullRequest = false) =>
        $$"""
        { "id": {{number}}, "number": {{number}}, "title": {{title}}, "body": {{body}}, "state": "{{state}}",
          "user": { "login": "{{author}}" }, "author_association": "{{association}}",
          "created_at": "2026-11-03T00:00:00Z", "updated_at": "2026-11-03T00:00:00Z",
          "html_url": "https://github.com/hellokug2699/Ender-Craft-Launcher/issues/{{number}}"
          {{(pullRequest ? ", \"pull_request\": { \"url\": \"https://api.github.com/repos/hellokug2699/Ender-Craft-Launcher/pulls/7\" }" : string.Empty)}} }
        """;

    private static HttpResponseMessage Json(string json) => Json(HttpStatusCode.OK, json);

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class MemoryCredentialStore : IGitHubCredentialStore
    {
        public bool IsSupported => true;

        public GitHubStoredCredential? Credential { get; set; }

        public Task<Result<GitHubStoredCredential?>> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<GitHubStoredCredential?>.Ok(Credential));

        public Task<Result> WriteAsync(GitHubStoredCredential credential, CancellationToken cancellationToken = default)
        {
            Credential = credential;
            return Task.FromResult(Result.Ok());
        }

        public Task<Result> ClearAsync(CancellationToken cancellationToken = default)
        {
            Credential = null;
            return Task.FromResult(Result.Ok());
        }
    }

    private sealed class FixedTokenStore(string? token) : IGitHubTokenStore
    {
        public Task<string?> GetTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(token);

        public Task SetTokenAsync(string value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeTransport(Func<HttpRequestMessage, HttpResponseMessage> handler) : IGitHubApiTransport
    {
        public List<RecordedRequest> Requests { get; } = [];

        public async Task<GitHubTransportResponse> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken = default)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                body));
            using var response = handler(request);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            return new GitHubTransportResponse(
                (int)response.StatusCode,
                content,
                response.Headers.ETag?.Tag,
                null,
                new Dictionary<string, string>());
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri? Uri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string Body);
}
