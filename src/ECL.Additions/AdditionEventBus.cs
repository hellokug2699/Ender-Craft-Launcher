// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Ecl.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecl.Additions;

/// <summary>经宿主 Event Bus 传递的受控事件；Payload 必须是 JSON 值且不超过 32 KiB（ADR 0055 §10）。</summary>
public sealed record AdditionEvent(
    string Topic,
    string? PayloadJson,
    AdditionId? Source,
    DateTimeOffset PublishedAt);

public interface IAdditionEventBus
{
    int SubscriberCount { get; }

    /// <summary>订阅给定主题前缀（如 <c>instance</c> 匹配 <c>instance.started</c>）。释放返回值即取消订阅。</summary>
    Result<IDisposable> Subscribe(
        AdditionId subscriber,
        string topicPrefix,
        Func<AdditionEvent, CancellationToken, Task> handler,
        int capacity = 64);

    /// <summary>向所有匹配订阅者投递事件；只做有界入队，不等待慢/崩溃订阅者，返回成功入队数量。</summary>
    Task<Result<int>> PublishAsync(
        AdditionId? source,
        string topic,
        string? payloadJson = null,
        CancellationToken cancellationToken = default);

    /// <summary>显式关闭总线：取消订阅并等待接收循环结束（不等待无响应 handler 永久阻塞）。</summary>
    Task DisposeAsync();
}

/// <summary>
/// 宿主级 Addition Event Bus 的基础实现：发布者与订阅者隔离（每订阅者独立有界队列，DropOldest 背压），
/// 订阅者异常不传播给发布者；事件只传递主题、来源扩展与有界 JSON，不承载大文件/二进制。
/// 后续可在此之上增加跨 Addition IPC 订阅、节流合并策略与 Service Runtime 路由。
/// </summary>
public sealed class AdditionEventBus : IAdditionEventBus
{
    public const int MaxTopicLength = 128;
    public const int MaxPayloadBytes = 32 * 1024;
    public const int MaxSubscribers = 256;

    private readonly ILogger<AdditionEventBus> _logger;
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private bool _disposed;

    public AdditionEventBus(ILogger<AdditionEventBus>? logger = null)
    {
        _logger = logger ?? NullLogger<AdditionEventBus>.Instance;
    }

    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _subscriptions.Count;
            }
        }
    }

    public Result<IDisposable> Subscribe(
        AdditionId subscriber,
        string topicPrefix,
        Func<AdditionEvent, CancellationToken, Task> handler,
        int capacity = 64)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!IsValidTopic(topicPrefix))
        {
            return Result<IDisposable>.Fail("additions.event_topic_invalid", $"事件主题前缀无效：{topicPrefix}");
        }

        if (capacity is < 1 or > 1024)
        {
            return Result<IDisposable>.Fail("additions.event_capacity_invalid", "事件订阅队列容量需为 1–1024。");
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return Result<IDisposable>.Fail("additions.event_bus_disposed", "事件总线已关闭。");
            }

            if (_subscriptions.Count >= MaxSubscribers)
            {
                return Result<IDisposable>.Fail("additions.event_bus_full", "事件总线订阅者数量已达上限。");
            }

            var subscription = new Subscription(topicPrefix, handler, capacity, Remove);
            _subscriptions.Add(subscription);
            subscription.Start();
            return Result<IDisposable>.Ok(subscription);
        }
    }

    public Task<Result<int>> PublishAsync(
        AdditionId? source,
        string topic,
        string? payloadJson = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsValidTopic(topic))
        {
            return Task.FromResult(Result<int>.Fail("additions.event_topic_invalid", $"事件主题无效：{topic}"));
        }

        if (payloadJson is not null)
        {
            if (Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
            {
                return Task.FromResult(Result<int>.Fail("additions.event_payload_too_large", "事件负载超过 32 KiB 上限。"));
            }

            try
            {
                using var _ = JsonDocument.Parse(payloadJson);
            }
            catch (JsonException exception)
            {
                return Task.FromResult(Result<int>.Fail(
                    "additions.event_payload_invalid",
                    $"事件负载必须是有效 JSON：{exception.Message}"));
            }
        }

        var item = new AdditionEvent(topic, payloadJson, source, DateTimeOffset.UtcNow);
        Subscription[] targets;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromResult(Result<int>.Fail("additions.event_bus_disposed", "事件总线已关闭。"));
            }

            targets = _subscriptions.Where(subscription => subscription.Matches(topic)).ToArray();
        }

        var delivered = 0;
        foreach (var subscription in targets)
        {
            if (subscription.Enqueue(item))
            {
                delivered++;
            }
        }

        return Task.FromResult(Result<int>.Ok(delivered));
    }

    public async Task DisposeAsync()
    {
        Subscription[] snapshot;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            snapshot = [.. _subscriptions];
            _subscriptions.Clear();
        }

        foreach (var subscription in snapshot)
        {
            await subscription.StopAsync().ConfigureAwait(false);
        }
    }

    public static bool IsValidTopic(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic) || topic.Length > MaxTopicLength)
        {
            return false;
        }

        foreach (var segment in topic.Split('.'))
        {
            if (segment.Length is < 1 or > 48 || segment[0] is < 'a' or > 'z')
            {
                return false;
            }

            foreach (var character in segment)
            {
                if (character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
                {
                    continue;
                }

                return false;
            }
        }

        return true;
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            _subscriptions.Remove(subscription);
        }
    }

    private sealed class Subscription(
        string topicPrefix,
        Func<AdditionEvent, CancellationToken, Task> handler,
        int capacity,
        Action<Subscription> remove) : IDisposable
    {
        private readonly Channel<AdditionEvent> _channel = Channel.CreateBounded<AdditionEvent>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
        private readonly CancellationTokenSource _cts = new();
        private int _removed;

        public void Start() => _ = Task.Run(RunAsync);

        public bool Matches(string topic) =>
            string.Equals(topic, topicPrefix, StringComparison.Ordinal) ||
            topic.StartsWith(topicPrefix + ".", StringComparison.Ordinal);

        public bool Enqueue(AdditionEvent item) => _channel.Writer.TryWrite(item);

        private async Task RunAsync()
        {
            try
            {
                await foreach (var item in _channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await handler(item, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        // 订阅者异常/崩溃不得阻塞发布者或其他订阅者。
                        _ = exception;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                remove(this);
            }
        }

        public async Task StopAsync()
        {
            _channel.Writer.TryComplete();
            _cts.Cancel();
            try
            {
                await _channel.Reader.Completion.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _removed, 1) != 0)
            {
                return;
            }

            remove(this);
            _channel.Writer.TryComplete();
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
