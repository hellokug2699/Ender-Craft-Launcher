// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Ecl.Auth;
using Ecl.Core;
using Ecl.Core.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecl.Tests.Auth;

/// <summary>
/// ADR 0070 的基础外观读取：Core 复用现有账户认证上下文读取当前皮肤，失败/缺失返回明确状态；
/// 第三方材质严格受认证服务器 skinDomains 约束。
/// </summary>
public sealed class AccountAppearanceTests
{
    [Fact]
    public async Task OfflineAccountIsExplicitlyUnavailableWithoutAnyNetworkRequest()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, InMemoryCredentialStore>());
        var accounts = provider.GetRequiredService<IAccountService>();
        var added = await accounts.AddOfflineAsync("LocalPlayer", makeDefault: true);
        Assert.True(added.IsSuccess);
        var handler = new StubHandler(_ => throw new InvalidOperationException("Offline appearance must not access the network."));
        var service = new AccountAppearanceService(
            accounts,
            new FakeAuthServerService(),
            NullLogger<AccountAppearanceService>.Instance,
            new HttpClient(handler));

        var appearance = await service.GetCurrentAsync(added.Value!);

        Assert.Equal(AccountAppearanceState.Unavailable, appearance.State);
        Assert.Equal(AccountAppearanceSource.Offline, appearance.Source);
        Assert.Equal("appearance.offline", appearance.ReasonCode);
        Assert.Null(appearance.SkinPng);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MicrosoftReadsTheActiveSkinWithExistingAccountCredentials()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, InMemoryCredentialStore>());
        var accounts = provider.GetRequiredService<IAccountService>();
        var account = new Account
        {
            Id = "ms-account",
            Type = AccountType.Microsoft,
            Name = "SkinPlayer",
            Uuid = "00000000-0000-0000-0000-000000000010",
        };
        var added = await accounts.AddMicrosoftAsync(
            account,
            new AccountCredentials
            {
                MinecraftAccessToken = "minecraft-access-token",
                MicrosoftRefreshToken = "microsoft-refresh-token",
                MinecraftTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            },
            makeDefault: true);
        Assert.True(added.IsSuccess);
        var png = CreatePng(64, 64);
        var handler = new StubHandler(request => request.RequestUri!.Host switch
        {
            "api.minecraftservices.com" => JsonResponse(new
            {
                id = account.Uuid,
                name = account.Name,
                skins = new[]
                {
                    new { id = "inactive", state = "INACTIVE", url = "https://textures.minecraft.net/texture/inactive", variant = "CLASSIC" },
                    new { id = "active", state = "ACTIVE", url = "http://textures.minecraft.net/texture/active", variant = "SLIM" },
                },
            }),
            "textures.minecraft.net" => BytesResponse(png),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var service = new AccountAppearanceService(
            accounts,
            new FakeAuthServerService(),
            NullLogger<AccountAppearanceService>.Instance,
            new HttpClient(handler));

        var appearance = await service.GetCurrentAsync(added.Value!);

        Assert.Equal(AccountAppearanceState.Available, appearance.State);
        Assert.Equal(AccountAppearanceSource.Microsoft, appearance.Source);
        Assert.Equal(AccountSkinModel.Slim, appearance.Model);
        Assert.Equal(png, appearance.SkinPng);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("Bearer minecraft-access-token", handler.Requests[0].Authorization);
        Assert.Equal(new Uri("https://textures.minecraft.net/texture/active"), handler.Requests[1].Uri);
    }

    [Fact]
    public async Task ThirdPartyReadsSkinThroughItsServerAndAllowsSubdomainOfDeclaredSkinDomain()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, InMemoryCredentialStore>());
        var accounts = provider.GetRequiredService<IAccountService>();
        var account = new Account
        {
            Id = "third-party-account",
            Type = AccountType.ThirdParty,
            Name = "YggdrasilPlayer",
            Uuid = "00000000-0000-0000-0000-000000000020",
            AuthServerId = "server-1",
        };
        var added = await accounts.AddThirdPartyAsync(
            account,
            new AccountCredentials { MinecraftAccessToken = "yggdrasil-token", AuthlibClientToken = "client-token" },
            makeDefault: true);
        Assert.True(added.IsSuccess);
        var skinJson = JsonSerializer.Serialize(new
        {
            textures = new
            {
                SKIN = new
                {
                    url = "https://cdn.textures.example.test/skin.png",
                    metadata = new { model = "classic" },
                },
            },
        });
        var png = CreatePng(64, 32);
        var handler = new StubHandler(request => request.RequestUri!.Host switch
        {
            "auth.example.test" => JsonResponse(new
            {
                id = account.Uuid.Replace("-", string.Empty),
                name = account.Name,
                properties = new[]
                {
                    new { name = "textures", value = Convert.ToBase64String(Encoding.UTF8.GetBytes(skinJson)) },
                },
            }),
            "cdn.textures.example.test" => BytesResponse(png),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var servers = new FakeAuthServerService();
        servers.Servers.Add(new AuthServer
        {
            Id = "server-1",
            Url = "https://auth.example.test/api/yggdrasil",
            Name = "Example Yggdrasil",
            SkinDomains = ["textures.example.test"],
        });
        var service = new AccountAppearanceService(
            accounts,
            servers,
            NullLogger<AccountAppearanceService>.Instance,
            new HttpClient(handler));

        var appearance = await service.GetCurrentAsync(added.Value!);

        Assert.Equal(AccountAppearanceState.Available, appearance.State);
        Assert.Equal(AccountAppearanceSource.ThirdParty, appearance.Source);
        Assert.Equal(AccountSkinModel.Classic, appearance.Model);
        Assert.Equal(png, appearance.SkinPng);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(
            "https://auth.example.test/api/yggdrasil/sessionserver/session/minecraft/profile/00000000000000000000000000000020",
            handler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task ThirdPartyRejectsTextureOutsideSkinDomainsWithoutDownloadingIt()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, InMemoryCredentialStore>());
        var accounts = provider.GetRequiredService<IAccountService>();
        var account = new Account
        {
            Id = "third-party-untrusted",
            Type = AccountType.ThirdParty,
            Name = "UntrustedTexture",
            Uuid = "00000000-0000-0000-0000-000000000030",
            AuthServerId = "server-1",
        };
        var added = await accounts.AddThirdPartyAsync(
            account,
            new AccountCredentials { MinecraftAccessToken = "token", AuthlibClientToken = "client" });
        Assert.True(added.IsSuccess);
        var skinJson = JsonSerializer.Serialize(new { textures = new { SKIN = new { url = "https://untrusted.example/skin.png" } } });
        var handler = new StubHandler(_ => JsonResponse(new
        {
            id = account.Uuid.Replace("-", string.Empty),
            name = account.Name,
            properties = new[] { new { name = "textures", value = Convert.ToBase64String(Encoding.UTF8.GetBytes(skinJson)) } },
        }));
        var servers = new FakeAuthServerService();
        servers.Servers.Add(new AuthServer
        {
            Id = "server-1",
            Url = "https://auth.example.test",
            Name = "Example",
            SkinDomains = ["textures.example.test"],
        });
        var service = new AccountAppearanceService(
            accounts,
            servers,
            NullLogger<AccountAppearanceService>.Instance,
            new HttpClient(handler));

        var appearance = await service.GetCurrentAsync(added.Value!);

        Assert.Equal(AccountAppearanceState.Failed, appearance.State);
        Assert.Equal("appearance.texture_url_rejected", appearance.ReasonCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ThirdPartySupportsHdSkinHttpUpgradeServerHostFallbackAndHttpsRedirect()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, InMemoryCredentialStore>());
        var accounts = provider.GetRequiredService<IAccountService>();
        var account = new Account
        {
            Id = "third-party-hd",
            Type = AccountType.ThirdParty,
            Name = "HdPlayer",
            Uuid = "00000000-0000-0000-0000-000000000040",
            AuthServerId = "server-hd",
        };
        var added = await accounts.AddThirdPartyAsync(
            account,
            new AccountCredentials { MinecraftAccessToken = "token", AuthlibClientToken = "client" });
        Assert.True(added.IsSuccess);

        // 返回 http:// 且域名是认证服务器自身主机（即使 skinDomains 未显式列出）
        var skinJson = JsonSerializer.Serialize(new
        {
            textures = new
            {
                SKIN = new { url = "http://auth.example.test/textures/hd-skin.png", metadata = new { model = "slim" } },
            },
        });
        var hdPng = CreatePng(128, 128);
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/profile/", StringComparison.Ordinal))
            {
                return JsonResponse(new
                {
                    id = account.Uuid.Replace("-", string.Empty),
                    name = account.Name,
                    properties = new[] { new { name = "textures", value = Convert.ToBase64String(Encoding.UTF8.GetBytes(skinJson)) } },
                });
            }

            if (request.RequestUri == new Uri("https://auth.example.test/textures/hd-skin.png"))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://cdn.example.net/hd-skin.png");
                return redirect;
            }

            if (request.RequestUri == new Uri("https://cdn.example.net/hd-skin.png"))
            {
                return BytesResponse(hdPng);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var servers = new FakeAuthServerService();
        servers.Servers.Add(new AuthServer
        {
            Id = "server-hd",
            Url = "https://auth.example.test/api/yggdrasil",
            Name = "HD Server",
            SkinDomains = [],
        });
        var service = new AccountAppearanceService(
            accounts,
            servers,
            NullLogger<AccountAppearanceService>.Instance,
            new HttpClient(handler));

        var appearance = await service.GetCurrentAsync(added.Value!);

        Assert.Equal(AccountAppearanceState.Available, appearance.State);
        Assert.Equal(AccountSkinModel.Slim, appearance.Model);
        Assert.Equal(hdPng, appearance.SkinPng);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(new Uri("https://auth.example.test/textures/hd-skin.png"), handler.Requests[1].Uri);
        Assert.Equal(new Uri("https://cdn.example.net/hd-skin.png"), handler.Requests[2].Uri);
    }

    [Theory]
    [InlineData("http://textures.example.test/skin.png", false)]
    [InlineData("https://textures.example.test/skin.png", true)]
    [InlineData("https://cdn.textures.example.test/skin.png", true)]
    [InlineData("https://textures.example.test.evil.invalid/skin.png", false)]
    [InlineData("https://user@textures.example.test/skin.png", false)]
    public void ThirdPartyTextureUrlRequiresHttpsAndDeclaredDomain(string rawUrl, bool expected)
    {
        var result = AccountAppearanceService.TryValidateThirdPartyTextureUrl(
            rawUrl,
            ["textures.example.test"],
            out _);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void AuthRegistrationProvidesTheCoreAppearanceReader()
    {
        using var environment = new TestEnvironment();
        using var provider = environment.CreateServices(services =>
            services.AddSingleton<ISecureCredentialStore, InMemoryCredentialStore>());

        Assert.IsType<AccountAppearanceService>(provider.GetRequiredService<IAccountAppearanceService>());
    }

    [Fact]
    public void AuthServerSkinDomainsSurviveCredentialFreeAccountRegistryPersistence()
    {
        var document = new AuthServersDocument
        {
            Servers =
            [
                new AuthServer
                {
                    Id = "server-1",
                    Url = "https://auth.example.test",
                    Name = "Example",
                    SkinDomains = ["textures.example.test", "cdn.example.test"],
                },
            ],
        };

        var json = JsonSerializer.Serialize(document, EclJson.Default);
        var restored = JsonSerializer.Deserialize<AuthServersDocument>(json, EclJson.Default);

        Assert.NotNull(restored);
        Assert.Equal(["textures.example.test", "cdn.example.test"], restored!.Servers.Single().SkinDomains);
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage BytesResponse(byte[] payload)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return response;
    }

    private static byte[] CreatePng(int width, int height)
    {
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var row = y * (stride + 1);
            for (var x = 0; x < width; x++)
            {
                var offset = row + 1 + x * 4;
                raw[offset] = 120;
                raw[offset + 1] = 80;
                raw[offset + 2] = 40;
                raw[offset + 3] = 255;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        WriteInt32(header, 0, width);
        WriteInt32(header, 4, height);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(output, "IHDR", header);
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteInt32(length, 0, data.Length);
        stream.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);
        var crc = new byte[4];
        WriteInt32(crc, 0, unchecked((int)ComputeCrc(crcInput)));
        stream.Write(crc);
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint ComputeCrc(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                request.RequestUri!,
                request.Headers.Authorization is { } authorization
                    ? $"{authorization.Scheme} {authorization.Parameter}"
                    : null));
            return Task.FromResult(responder(request));
        }
    }

    private sealed record CapturedRequest(Uri Uri, string? Authorization);

    private sealed class FakeAuthServerService : IAuthServerService
    {
        public List<AuthServer> Servers { get; } = [];

        public Task<IReadOnlyList<AuthServer>> GetServersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuthServer>>(Servers.ToArray());

        public Task<AuthServer?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Servers.FirstOrDefault(server => server.Id == id));

        public Task<Result<AuthServer>> ResolveAsync(string idOrUrl, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<AuthServer>> AddAsync(string url, string? registerUrl = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<AuthServerMetadata>> ValidateAsync(string url, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<AuthServerMetadata>.Fail("not_configured", "未配置服务器元数据。"));

        public Task<Result<AuthServer>> UpdateAsync(string id, string? url, string? registerUrl, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> RemoveAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
