// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core;
using Ecl.Deployment;
using Ecl.Minecraft.Performance;
using Xunit;

namespace Ecl.Tests.Additions;

public sealed class PlatformServicesTests
{
    [Fact]
    public async Task EventBusRoutesByTopicPrefixAndIsolatesFailingSubscribers()
    {
        var bus = new AdditionEventBus();
        var received = new List<AdditionEvent>();
        var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var throwing = bus.Subscribe(
            AdditionId.Parse("ecl.bad"),
            "instance",
            (_, _) => throw new InvalidOperationException("boom"));
        Assert.True(throwing.IsSuccess);
        using var throwingHandle = throwing.Value!;
        var subscriber = bus.Subscribe(
            AdditionId.Parse("ecl.demo"),
            "instance",
            (item, _) =>
            {
                lock (received)
                {
                    received.Add(item);
                }

                delivered.TrySetResult(true);
                return Task.CompletedTask;
            });
        Assert.True(subscriber.IsSuccess);
        using var subscriberHandle = subscriber.Value!;

        Assert.False((await bus.PublishAsync(null, "Bad.Topic")).IsSuccess);
        Assert.False((await bus.PublishAsync(null, "instance.started", new string('x', AdditionEventBus.MaxPayloadBytes + 1))).IsSuccess);
        Assert.False((await bus.PublishAsync(null, "instance.started", "{not-json")).IsSuccess);

        var published = await bus.PublishAsync(AdditionId.Parse("ecl.demo"), "instance.started", "{\"id\":1}");
        Assert.True(published.IsSuccess, published.Error?.ToString());
        Assert.Equal(2, published.Value);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var item = Assert.Single(received);
        Assert.Equal("instance.started", item.Topic);
        Assert.Equal("{\"id\":1}", item.PayloadJson);
        Assert.Equal("ecl.demo", item.Source!.Value.Value);

        var otherPrefix = await bus.PublishAsync(null, "other.topic");
        Assert.Equal(0, otherPrefix.Value);

        await bus.DisposeAsync();
        Assert.False((await bus.PublishAsync(null, "instance.started")).IsSuccess);
    }

    [Fact]
    public async Task DocumentServiceTracksRevisionsRecoveryAndDiskConflicts()
    {
        using var environment = new TestEnvironment();
        var path = Path.Combine(environment.Root, "docs", "note.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "hello");
        var service = new AdditionDocumentService(environment.Paths);

        var opened = await service.OpenAsync(path);
        Assert.True(opened.IsSuccess, opened.Error?.ToString());
        var session = opened.Value!;
        Assert.False(session.IsDirty);
        Assert.Equal(0, session.Revision);

        var updated = await service.UpdateAsync(session.SessionId, "hello2"u8.ToArray());
        Assert.True(updated.IsSuccess, updated.Error?.ToString());
        Assert.True(updated.Value!.IsDirty);
        Assert.True(updated.Value.HasRecovery);
        Assert.Equal(1, updated.Value.Revision);

        var recoverable = await service.ListRecoverableAsync();
        Assert.True(recoverable.IsSuccess);
        Assert.Contains(recoverable.Value!, item => item.SessionId == session.SessionId);

        var staleRevision = await service.SaveAsync(session.SessionId, 0);
        Assert.Equal("documents.revision_conflict", staleRevision.Error?.Code);

        var saved = await service.SaveAsync(session.SessionId, 1);
        Assert.True(saved.IsSuccess, saved.Error?.ToString());
        Assert.False(saved.Value!.IsDirty);
        Assert.False(saved.Value.HasRecovery);
        Assert.Equal(2, saved.Value.Revision);
        Assert.Equal("hello2", await File.ReadAllTextAsync(path));
        Assert.Empty((await service.ListRecoverableAsync()).Value!);

        // 外部程序修改磁盘文件后保存必须检测冲突，不覆盖外部内容。
        var edited = await service.UpdateAsync(session.SessionId, "local"u8.ToArray());
        Assert.Equal(3, edited.Value!.Revision);
        await File.WriteAllTextAsync(path, "external");
        var conflict = await service.SaveAsync(session.SessionId, 3);
        Assert.Equal("documents.disk_conflict", conflict.Error?.Code);
        Assert.Equal("external", await File.ReadAllTextAsync(path));

        var reverted = await service.RevertAsync(session.SessionId);
        Assert.True(reverted.IsSuccess);
        Assert.False(reverted.Value!.IsDirty);
        Assert.Equal("external", await File.ReadAllTextAsync(path));

        // 有未保存修改时普通关闭被拒绝；明确放弃后可恢复草稿。
        await service.UpdateAsync(session.SessionId, "draft"u8.ToArray());
        var blocked = await service.CloseAsync(session.SessionId, discardChanges: false);
        Assert.Equal("documents.unsaved", blocked.Error?.Code);
        var closed = await service.CloseAsync(session.SessionId, discardChanges: true);
        Assert.True(closed.IsSuccess);
        Assert.Null((await service.ReadAsync(session.SessionId)).Value);

        var recovered = await service.RecoverAsync(session.SessionId);
        Assert.True(recovered.IsSuccess, recovered.Error?.ToString());
        Assert.True(recovered.Value!.IsDirty);
    }

    [Fact]
    public void NativeUiValidatorAcceptsSupportedTreeAndRejectsUnsafeOrMalformedDocuments()
    {
        const string valid =
            """
            {"type":"page","title":"Demo","children":[
              {"type":"section","title":"Info","children":[
                {"type":"text","id":"t1","text":"hello"},
                {"type":"list","id":"l1","items":["a","b"]},
                {"type":"input","id":"name","label":"Name","value":"Alice"},
                {"type":"button","id":"b1","label":"Run","command":"do-thing"}
              ]}
            ]}
            """;
        var parsed = NativeUiValidator.Validate(valid);
        Assert.True(parsed.IsSuccess, parsed.Error?.ToString());
        Assert.Equal("Demo", parsed.Value!.Title);
        var section = Assert.Single(parsed.Value.Children);
        Assert.Equal(4, section.Children!.Count);
        Assert.Equal("Alice", NativeUiValidator.CollectInputs(parsed.Value)["name"]);

        Assert.Equal("additions.native_ui_empty", NativeUiValidator.Validate("").Error?.Code);
        Assert.Equal(
            "additions.native_ui_root_invalid",
            NativeUiValidator.Validate("""{"type":"text","text":"x"}""").Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate("""{"type":"page","title":"X","children":[{"type":"script","text":"x"}]}""").Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(
                """{"type":"page","title":"X","children":[{"type":"button","label":"B","command":"ok","onclick":"evil"}]}""").Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(
                """{"type":"page","title":"X","children":[{"type":"input","id":"a","label":"A"},{"type":"input","id":"a","label":"B"}]}""").Error?.Code);
        Assert.Equal(
            "additions.native_ui_invalid",
            NativeUiValidator.Validate(
                """{"type":"page","title":"X","children":[{"type":"button","label":"B","command":"Bad Command"}]}""").Error?.Code);
    }

    [Fact]
    public void RuntimePolicyEvaluatesDedicatedSharedAndServiceRequirements()
    {
        var id = AdditionId.Parse("ecl.demo");
        var v1 = ReleaseVersion.Parse("1.0.0");

        var dedicated = AdditionRuntimePolicyEvaluator.Evaluate(
            new AdditionRuntimeRequirements(id, v1, v1),
            v1);
        Assert.True(dedicated.IsSuccess);
        Assert.Equal(AdditionRuntimeMode.Dedicated, dedicated.Value!.Mode);
        Assert.False(dedicated.Value.SharedAcrossWorkspaces);

        var shared = AdditionRuntimePolicyEvaluator.Evaluate(
            new AdditionRuntimeRequirements(id, v1, v1, PreferredMode: AdditionRuntimeMode.Shared, MaxConcurrentWorkspaces: 3),
            v1);
        Assert.True(shared.IsSuccess);
        Assert.True(shared.Value!.SharedAcrossWorkspaces);
        Assert.Equal("shared:ecl.demo", shared.Value.RuntimeKey);

        var service = AdditionRuntimePolicyEvaluator.Evaluate(
            new AdditionRuntimeRequirements(
                id,
                v1,
                v1,
                PreferredMode: AdditionRuntimeMode.Service,
                ProvidesBackgroundService: true),
            v1);
        Assert.True(service.IsSuccess);
        Assert.Equal(AdditionRuntimeMode.Service, service.Value!.Mode);
        Assert.True(service.Value.RequiresCapabilityReview);

        var serviceWithUi = AdditionRuntimePolicyEvaluator.Evaluate(
            new AdditionRuntimeRequirements(
                id,
                v1,
                v1,
                PreferredMode: AdditionRuntimeMode.Service,
                ProvidesBackgroundService: true,
                RequiresUi: true),
            v1);
        Assert.Equal("additions.runtime_service_invalid", serviceWithUi.Error?.Code);

        var mixedDedicated = AdditionRuntimePolicyEvaluator.Evaluate(
            new AdditionRuntimeRequirements(id, v1, v1, ProvidesBackgroundService: true, RequiresUi: true),
            v1);
        Assert.Equal("additions.runtime_mode_review_required", mixedDedicated.Error?.Code);

        var incompatible = AdditionRuntimePolicyEvaluator.Evaluate(
            new AdditionRuntimeRequirements(id, v1, v1),
            ReleaseVersion.Parse("2.0.0"));
        Assert.Equal("additions.incompatible_core_api", incompatible.Error?.Code);
    }

    [Fact]
    public void WindowsJobObjectTerminatesAttachedChildWhenHandleCloses()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "ping.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        startInfo.ArgumentList.Add("-n");
        startInfo.ArgumentList.Add("30");
        startInfo.ArgumentList.Add("127.0.0.1");
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        var job = WindowsJobObjectProcessSandbox.TryAttach(process!);
        Assert.NotNull(job);
        job!.Dispose();

        // 句柄关闭（KILL_ON_JOB_CLOSE）或 Job 终止后进程必须在短时间内退出。
        Assert.True(process.WaitForExit(5000), "Job Object 关闭后子进程仍未退出。");
        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task JfrSessionRetentionKeepsNewestAndActiveSessionsOnly()
    {
        using var environment = new TestEnvironment();
        var sessionsRoot = Path.Combine(environment.Root, "profiler", "sessions");
        Directory.CreateDirectory(sessionsRoot);
        var created = new List<string>();
        for (var index = 0; index < 12; index++)
        {
            var directory = Path.Combine(sessionsRoot, $"session-{index:D2}");
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "recording.jfr"), "data");
            Directory.SetLastWriteTimeUtc(directory, new DateTime(2026, 12, 28, 0, index, 0, DateTimeKind.Utc));
            created.Add(directory);
        }

        var active = created[^1]; // 最新的活动会话无论排序如何都必须保留。
        var removed = JfrSessionRetention.Prune(sessionsRoot, [active], keep: 5);

        var remaining = Directory.GetDirectories(sessionsRoot);
        Assert.Equal(5, remaining.Length);
        Assert.Contains(active, remaining);
        Assert.Equal(12 - 5, removed);
        // 仍应保留最新的几个非活动会话（最旧的被清理）。
        Assert.False(Directory.Exists(created[0]));
        Assert.True(Directory.Exists(created[^2]));
    }
}
