// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ecl.Deployment;
using Xunit;

namespace Ecl.Tests.Deployment;

public sealed class LifecycleTests
{
    [Fact]
    public async Task InstallManifestRoundTripsAndRejectsTraversal()
    {
        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "install");
        CreateInstalledTree(root);
        var manifest = InstallManifestStore.Create(root, "1.0.0");
        Assert.Contains(manifest.Files, file => file.Path == "versions/1.0.0/ECL.exe");
        var written = await InstallManifestStore.WriteAsync(root, manifest);
        Assert.True(written.IsSuccess);

        var read = InstallManifestStore.Read(root);
        Assert.True(read.IsSuccess);
        Assert.True(read.Value!.IsValid);

        var path = InstallManifestStore.GetPath(root);
        var json = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, json.Replace("\"current.json\"", "\"../outside.json\"", StringComparison.Ordinal));
        var corrupted = InstallManifestStore.Read(root);
        Assert.False(corrupted.Value!.IsValid);
    }

    [Fact]
    public async Task UninstallerDeletesOnlyManifestProgramFilesAndKeepsUninstallerAndUserData()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "install");
        CreateInstalledTree(root);
        var userData = Path.Combine(directory.Path, "user-data");
        Directory.CreateDirectory(userData);
        await File.WriteAllTextAsync(Path.Combine(userData, "world.dat"), "keep");
        var manifest = InstallManifestStore.Create(root, "1.0.0");
        Assert.True((await InstallManifestStore.WriteAsync(root, manifest)).IsSuccess);
        var registration = new UninstallRegistration(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EnderCraftLauncher.Tests." + Guid.NewGuid().ToString("N"));
        Assert.True(registration.Register(root, "1.0.0").IsSuccess);
        Assert.True(registration.IsRegistered());

        var result = UninstallService.Run(root, registration);

        Assert.True(result.Success, string.Join("；", result.Errors));
        Assert.False(File.Exists(Path.Combine(root, "current.json")));
        Assert.False(File.Exists(Path.Combine(root, "versions", "1.0.0", "ECL.exe")));
        Assert.True(File.Exists(Path.Combine(root, "ECL.Uninstaller.exe")));
        Assert.True(File.Exists(Path.Combine(userData, "world.dat")));
        Assert.False(registration.IsRegistered());
    }

    [Fact]
    public async Task InstallerIntegrityDetectsMatchMismatchAndMissingRecord()
    {
        using var directory = new TempDirectory();
        var exe = Path.Combine(directory.Path, "ECL.Installer.exe");
        await File.WriteAllBytesAsync(exe, [1, 2, 3, 4, 5]);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(exe))).ToLowerInvariant();
        await File.WriteAllTextAsync(
            Path.Combine(directory.Path, InstallerIntegrity.ChecksumFileName),
            JsonSerializer.Serialize(new { file = "ECL.Installer.exe", version = "1.0.0", sha256 = hash }));

        var confirmed = await InstallerIntegrity.InspectAsync(directory.Path, exe);
        Assert.Equal(InstallerIntegrityState.Confirmed, confirmed.State);
        Assert.Equal(hash, confirmed.OfficialSha256);

        await File.WriteAllBytesAsync(exe, [9, 9, 9]);
        var mismatch = await InstallerIntegrity.InspectAsync(directory.Path, exe);
        Assert.Equal(InstallerIntegrityState.Mismatch, mismatch.State);

        File.Delete(Path.Combine(directory.Path, InstallerIntegrity.ChecksumFileName));
        var unavailable = await InstallerIntegrity.InspectAsync(directory.Path, exe);
        Assert.Equal(InstallerIntegrityState.Unavailable, unavailable.State);
    }

    [Fact]
    public void CodeSigningTrustUsesPinnedSha256AndDoesNotSilentlyTrust()
    {
        using var directory = new TempDirectory();
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=ECL Test Code Signing",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var certificatePath = Path.Combine(directory.Path, "test.cer");
        File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Cert));
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
        File.WriteAllText(
            Path.Combine(directory.Path, CodeSigningTrustService.TrustFileName),
            JsonSerializer.Serialize(new
            {
                certificate = "test.cer",
                subject = certificate.Subject,
                sha256Fingerprint = fingerprint,
            }));

        var inspected = new CodeSigningTrustService(directory.Path).Inspect();
        Assert.True(inspected.IsSuccess);
        Assert.Equal(fingerprint, inspected.Value!.Sha256Fingerprint);
        Assert.False(inspected.Value.IsTrusted);

        File.WriteAllText(
            Path.Combine(directory.Path, CodeSigningTrustService.TrustFileName),
            JsonSerializer.Serialize(new
            {
                certificate = "test.cer",
                subject = certificate.Subject,
                sha256Fingerprint = new string('0', 64),
            }));
        Assert.False(new CodeSigningTrustService(directory.Path).Inspect().IsSuccess);
    }

    [Fact]
    public async Task UninstallerWipesAllEclArtifactsConfigAndAdditionsWhilePreservingMinecraftUserData()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "install");
        CreateInstalledTree(root);

        // 模拟运行与后续升级留下的清单、日志、恢复缓存、staging 与新版本目录。
        Directory.CreateDirectory(Path.Combine(root, "versions", "1.0.1"));
        await File.WriteAllTextAsync(Path.Combine(root, "versions", "1.0.1", "ECL.exe"), "new-app");
        Directory.CreateDirectory(Path.Combine(root, "recovery", "versions", "1.0.0"));
        await File.WriteAllTextAsync(Path.Combine(root, "recovery", "versions", "1.0.0", "recovery-entry.json"), "{}");
        Directory.CreateDirectory(Path.Combine(root, "staging", "partial"));
        await File.WriteAllTextAsync(Path.Combine(root, "staging", "partial", "temp.bin"), "tmp");
        await File.WriteAllTextAsync(Path.Combine(root, "bootstrapper.log"), "boot");
        await File.WriteAllTextAsync(Path.Combine(root, InstallerService.LogFileName), "install");

        var shortcutPath = Path.Combine(directory.Path, "Ender Craft Launcher.lnk");
        var createdShortcut = ShortcutService.CreateShortcut(shortcutPath, Path.Combine(root, "versions", "1.0.0", "ECL.exe"));
        Assert.True(createdShortcut.IsSuccess, createdShortcut.Error?.ToString());

        var appData = Path.Combine(directory.Path, "appdata");
        Directory.CreateDirectory(Path.Combine(appData, "config"));
        Directory.CreateDirectory(Path.Combine(appData, "additions", "ecl.music-player"));
        Directory.CreateDirectory(Path.Combine(appData, "cache"));
        Directory.CreateDirectory(Path.Combine(appData, "logs"));
        Directory.CreateDirectory(Path.Combine(appData, "accounts"));
        Directory.CreateDirectory(Path.Combine(appData, "Runtimes"));
        Directory.CreateDirectory(Path.Combine(appData, "instances", "demo"));
        Directory.CreateDirectory(Path.Combine(appData, "saves", "world1"));
        Directory.CreateDirectory(Path.Combine(appData, "mods"));
        await File.WriteAllTextAsync(Path.Combine(appData, "config", "global.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(appData, "additions", "ecl.music-player", "addition.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(appData, "cache", "img.bin"), "cache");
        await File.WriteAllTextAsync(Path.Combine(appData, "logs", "app.log"), "log");
        await File.WriteAllTextAsync(Path.Combine(appData, "accounts", "accounts.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(appData, "instances", "demo", "instance.json"), "keep-instance");
        await File.WriteAllTextAsync(Path.Combine(appData, "saves", "world1", "level.dat"), "keep-world");
        await File.WriteAllTextAsync(Path.Combine(appData, "mods", "demo.jar"), "keep-mod");

        var manifest = InstallManifestStore.Create(root, "1.0.0", [shortcutPath]);
        Assert.True((await InstallManifestStore.WriteAsync(root, manifest)).IsSuccess);
        var registration = new UninstallRegistration(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EnderCraftLauncher.Tests." + Guid.NewGuid().ToString("N"));
        Assert.True(registration.Register(root, "1.0.0").IsSuccess);

        var logs = new List<string>();
        var result = UninstallService.Run(
            root,
            registration,
            new UninstallOptions
            {
                AppDataRoot = appData,
                RemoveEclAppData = true,
                RemoveShortcuts = true,
                RemoveAutoStart = false,
            },
            new SynchronousProgress<string>(logs.Add));

        Assert.True(result.Success, string.Join("；", result.Errors));
        Assert.False(File.Exists(Path.Combine(root, InstallManifest.FileName)));
        Assert.False(File.Exists(Path.Combine(root, "current.json")));
        Assert.False(File.Exists(Path.Combine(root, "bootstrapper.log")));
        Assert.False(File.Exists(Path.Combine(root, InstallerService.LogFileName)));
        Assert.False(Directory.Exists(Path.Combine(root, "versions")));
        Assert.False(Directory.Exists(Path.Combine(root, "recovery")));
        Assert.False(Directory.Exists(Path.Combine(root, "staging")));
        Assert.True(File.Exists(Path.Combine(root, InstallManifest.UninstallerFileName)));
        Assert.False(File.Exists(shortcutPath));

        // ECL 自身配置、扩展、缓存与空 Runtimes 已彻底移除，用户游戏数据完整保留。
        Assert.False(Directory.Exists(Path.Combine(appData, "config")));
        Assert.False(Directory.Exists(Path.Combine(appData, "additions")));
        Assert.False(Directory.Exists(Path.Combine(appData, "cache")));
        Assert.False(Directory.Exists(Path.Combine(appData, "logs")));
        Assert.False(Directory.Exists(Path.Combine(appData, "accounts")));
        Assert.False(Directory.Exists(Path.Combine(appData, "Runtimes")));
        Assert.True(File.Exists(Path.Combine(appData, "instances", "demo", "instance.json")));
        Assert.True(File.Exists(Path.Combine(appData, "saves", "world1", "level.dat")));
        Assert.True(File.Exists(Path.Combine(appData, "mods", "demo.jar")));
        Assert.True(result.PreservedUserGameDataInAppData);
        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task UninstallerRemovesEmptyAppDataRootWhenNoUserGameDataLivesInside()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "install");
        CreateInstalledTree(root);

        var appData = Path.Combine(directory.Path, "appdata-only-ecl");
        Directory.CreateDirectory(Path.Combine(appData, "config"));
        Directory.CreateDirectory(Path.Combine(appData, "additions"));
        await File.WriteAllTextAsync(Path.Combine(appData, "config", "global.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(appData, "additions", "installed.json"), "{}");

        var manifest = InstallManifestStore.Create(root, "1.0.0");
        Assert.True((await InstallManifestStore.WriteAsync(root, manifest)).IsSuccess);
        var registration = new UninstallRegistration(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EnderCraftLauncher.Tests." + Guid.NewGuid().ToString("N"));
        Assert.True(registration.Register(root, "1.0.0").IsSuccess);

        var result = UninstallService.Run(
            root,
            registration,
            new UninstallOptions
            {
                AppDataRoot = appData,
                RemoveEclAppData = true,
                RemoveShortcuts = false,
                RemoveAutoStart = false,
            });

        Assert.True(result.Success, string.Join("；", result.Errors));
        Assert.False(Directory.Exists(appData));
        Assert.False(result.PreservedUserGameDataInAppData);
    }

    [Fact]
    public async Task UninstallerRemovesInstallRootAdditionsAndDataDirectories()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "install-self-contained");
        CreateInstalledTree(root);

        // 模拟正式安装版目录结构：<InstallRoot>\additions 与 <InstallRoot>\data
        Directory.CreateDirectory(Path.Combine(root, "additions", "packages", "ecl.music-player", "0.1.0"));
        Directory.CreateDirectory(Path.Combine(root, "additions", "data", "ecl.music-player"));
        Directory.CreateDirectory(Path.Combine(root, "data", "config"));
        Directory.CreateDirectory(Path.Combine(root, "data", "cache"));
        await File.WriteAllTextAsync(Path.Combine(root, "additions", "installed.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "additions", "packages", "ecl.music-player", "0.1.0", "addition.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "additions", "data", "ecl.music-player", "playlists.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "data", "config", "global.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(root, "data", "cache", "meta.bin"), "cache");

        var manifest = InstallManifestStore.Create(root, "1.0.0");
        Assert.True((await InstallManifestStore.WriteAsync(root, manifest)).IsSuccess);
        var registration = new UninstallRegistration(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EnderCraftLauncher.Tests." + Guid.NewGuid().ToString("N"));
        Assert.True(registration.Register(root, "1.0.0").IsSuccess);

        var result = UninstallService.Run(
            root,
            registration,
            new UninstallOptions
            {
                RemoveEclAppData = true,
                RemoveShortcuts = false,
                RemoveAutoStart = false,
            });

        Assert.True(result.Success, string.Join("；", result.Errors));
        Assert.False(Directory.Exists(Path.Combine(root, "additions")));
        Assert.False(Directory.Exists(Path.Combine(root, "data")));
        Assert.True(result.RemovedAppDataEntries > 0);
    }

    [Fact]
    public async Task InstallerServiceDeploysInProcessWithLiveLogsAndDirectTargetExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TempDirectory();
        var mediaDir = Path.Combine(directory.Path, "media");
        var installRoot = Path.Combine(directory.Path, "install");
        Directory.CreateDirectory(mediaDir);

        // 构造真实 RSA-PSS 签名的最小发布介质。
        var payloadDir = Path.Combine(directory.Path, "payload");
        Directory.CreateDirectory(payloadDir);
        var eclBytes = Encoding.UTF8.GetBytes("fake-ecl-binary");
        await File.WriteAllBytesAsync(Path.Combine(payloadDir, "ECL.exe"), eclBytes);
        var eclHash = Convert.ToHexString(SHA256.HashData(eclBytes)).ToLowerInvariant();

        var packagePath = Path.Combine(mediaDir, InstallMedia.DefaultPackageName);
        ZipFile.CreateFromDirectory(payloadDir, packagePath);
        var packageBytes = await File.ReadAllBytesAsync(packagePath);
        var packageHash = Convert.ToHexString(SHA256.HashData(packageBytes)).ToLowerInvariant();

        using var rsa = RSA.Create(2048);
        var publicPem = rsa.ExportSubjectPublicKeyInfoPem();
        var trustJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            keys = new[]
            {
                new { keyId = "test-key", algorithm = "RSA-PSS-SHA256", publicKey = publicPem },
            },
        });
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "update-trust.json"), trustJson);

        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            product = "ECL",
            channel = "nightly",
            version = "1.2.3",
            platform = "windows",
            architecture = "x64",
            minimumUpdaterVersion = "0.1.0",
            package = new { file = InstallMedia.DefaultPackageName, size = packageBytes.Length, sha256 = packageHash },
            files = new[] { new { path = "ECL.exe", size = eclBytes.Length, sha256 = eclHash } },
            removedFiles = Array.Empty<string>(),
            releaseNotes = "test",
            publishedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        await File.WriteAllBytesAsync(Path.Combine(mediaDir, "update-manifest.json"), manifestBytes);

        var sig = rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        var sigEnvelope = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            keyId = "test-key",
            algorithm = "RSA-PSS-SHA256",
            signature = Convert.ToBase64String(sig),
        });
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "update-manifest.sig"), sigEnvelope);
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "ECL.Bootstrapper.exe"), "stub-boot");
        await File.WriteAllTextAsync(Path.Combine(mediaDir, InstallManifest.UninstallerFileName), "stub-uninstall");

        var media = InstallMedia.Inspect(mediaDir);
        Assert.True(media.IsSuccess, media.Error?.ToString());

        var logs = new List<string>();
        var stages = new List<string>();
        var regKey = new UninstallRegistration(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EnderCraftLauncher.Tests." + Guid.NewGuid().ToString("N"));
        var installer = new InstallerService(registration: regKey);
        try
        {
            var result = await installer.InstallAsync(
                new InstallOptions(installRoot, media.Value!),
                new SynchronousProgress<InstallProgress>(p => stages.Add(p.Stage)),
                CancellationToken.None,
                new SynchronousProgress<string>(logs.Add));

            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.Equal("1.2.3", result.Value!.InstalledVersion);
            Assert.Equal(
                Path.Combine(installRoot, "versions", "1.2.3", "ECL.exe"),
                result.Value.TargetExecutable,
                ignoreCase: true);
            Assert.True(File.Exists(result.Value.TargetExecutable));
            Assert.True(File.Exists(Path.Combine(installRoot, InstallerService.LogFileName)));
            Assert.True(regKey.IsRegistered());
            Assert.Contains("verifying", stages);
            Assert.Contains("completed", stages);
            Assert.True(logs.Count >= 5);
            Assert.Contains(logs, line => line.Contains("签名验证通过", StringComparison.Ordinal));
        }
        finally
        {
            regKey.Unregister();
        }
    }

    [Fact]
    public async Task CleanupOldVersionsRetainsCurrentAndPreviousAndRemovesOlderVersionsAndRecovery()
    {
        using var directory = new TempDirectory();
        var root = Path.Combine(directory.Path, "install");
        var layout = new UpdateLayout(root);
        layout.EnsureCreated();

        foreach (var ver in new[] { "0.9.1", "0.9.2", "0.9.3", "0.9.4" })
        {
            var versionDir = Path.Combine(layout.VersionsDirectory, ver);
            Directory.CreateDirectory(versionDir);
            await File.WriteAllTextAsync(Path.Combine(versionDir, "ECL.exe"), ver);

            var recoveryDir = Path.Combine(root, "recovery", "versions", ver);
            Directory.CreateDirectory(recoveryDir);
            await File.WriteAllTextAsync(Path.Combine(recoveryDir, "recovery-entry.json"), "{}");
        }

        var current = new CurrentVersion
        {
            Version = "0.9.4",
            PreviousVersion = "0.9.3",
            Executable = "ECL.exe",
            ParsedVersion = ReleaseVersion.Parse("0.9.4"),
        };
        Assert.True((await layout.WriteCurrentAsync(current)).IsSuccess);

        var cleaned = new UpdateInstaller(layout).CleanupOldVersions(maxRetainedVersions: 2);

        Assert.Equal(2, cleaned.RemovedVersionDirectories);
        Assert.Equal(2, cleaned.RemovedRecoveryDirectories);
        Assert.True(Directory.Exists(Path.Combine(layout.VersionsDirectory, "0.9.4")));
        Assert.True(Directory.Exists(Path.Combine(layout.VersionsDirectory, "0.9.3")));
        Assert.False(Directory.Exists(Path.Combine(layout.VersionsDirectory, "0.9.2")));
        Assert.False(Directory.Exists(Path.Combine(layout.VersionsDirectory, "0.9.1")));
        Assert.True(Directory.Exists(Path.Combine(root, "recovery", "versions", "0.9.4")));
        Assert.True(Directory.Exists(Path.Combine(root, "recovery", "versions", "0.9.3")));
        Assert.False(Directory.Exists(Path.Combine(root, "recovery", "versions", "0.9.2")));
        Assert.False(Directory.Exists(Path.Combine(root, "recovery", "versions", "0.9.1")));
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private static void CreateInstalledTree(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "versions", "1.0.0"));
        File.WriteAllText(Path.Combine(root, "current.json"), """{"version":"1.0.0","executable":"ECL.exe"}""");
        File.WriteAllText(Path.Combine(root, "update-trust.json"), "{}");
        File.WriteAllText(Path.Combine(root, "ECL.Bootstrapper.exe"), "bootstrapper");
        File.WriteAllText(Path.Combine(root, "ECL.Uninstaller.exe"), "uninstaller");
        File.WriteAllText(Path.Combine(root, "versions", "1.0.0", "ECL.exe"), "app");
        File.WriteAllText(Path.Combine(root, "versions", "1.0.0", "ECL.dll"), "dll");
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ecl-lifecycle-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
