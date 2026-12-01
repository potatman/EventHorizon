using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EventHorizon.Abstractions.Interfaces.Internal;
using EventHorizon.Abstractions.Models;
using EventHorizon.EventStreaming.Interfaces.Streaming;
using EventHorizon.EventStreaming.Pulsar.Extensions;
using EventHorizon.EventStreaming.Pulsar.Utils;
using EventHorizon.EventStreaming.Subscriptions;
using EventHorizon.EventStreaming.Subscriptions.Backoff;
using EventHorizon.EventStreaming.Tracing;
using EventHorizon.EventStreaming.Util;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Client.Api;
using Pulsar.Client.Common;
using Pulsar.Client.Otel;
using NotSupportedException = System.NotSupportedException;
using SubscriptionType = Pulsar.Client.Common.SubscriptionType;

namespace EventHorizon.EventStreaming.Pulsar;

public class PulsarTopicConsumer<T> : ITopicConsumer<T> where T : ITopicMessage, new()
{
    private readonly PulsarClientResolver _clientResolver;
    private readonly SubscriptionConfig<T> _config;
    private readonly ITopicAdmin<T> _admin;
    private readonly OtelConsumerInterceptor.OTelConsumerInterceptor<T> _intercept;
    private readonly ILogger _logger;
    private IConsumer<T> _consumer;
    private Dictionary<string, Message<T>> _unackedMessages = new();

    public PulsarTopicConsumer(
        PulsarClientResolver clientResolver,
        SubscriptionConfig<T> config,
        ITopicAdmin<T> admin,
        ILogger<PulsarTopicConsumer<T>> logger = null)
    {
        _clientResolver = clientResolver;
        _config = config;
        _admin = admin;
        _logger = logger ?? NullLogger<PulsarTopicConsumer<T>>.Instance;
        _intercept = new OtelConsumerInterceptor.OTelConsumerInterceptor<T>(
            TraceConstants.ActivitySourceName, PulsarClient.Logger);
    }

    internal IConsumer<T> Consumer => _consumer;

    public async Task InitAsync()
    {
        _consumer = await GetConsumerAsync();
    }

    public async Task<MessageContext<T>[]> NextBatchAsync(CancellationToken ct)
    {
        try
        {
            _consumer ??= await GetConsumerAsync();
            var messages = await GetNextCustomAsync(ct);
            if (!messages.Any())
                return null;

            _unackedMessages = messages.ToDictionary(x => Guid.NewGuid().ToString());

            var contexts =  _unackedMessages
                .Select((x) =>
                {
                    // Note: x.MessageId.TopicName is null, when single tropic
                    var topic = _config.Topics.Length == 1 ? _config.Topics.First() : x.Value.MessageId.TopicName;

                    return new MessageContext<T>
                    {
                        Data = x.Value.GetValue(),
                        TopicData = PulsarMessageMapper.MapTopicData(x.Key, x.Value, topic)
                    };
                })
                .ToArray();

            return contexts;
        }
        catch (AlreadyClosedException ex)
        {
            // A closed consumer never reopens: without a new one the subscription would poll a
            // dead consumer forever, holding no slot on the broker and logging nothing.
            _logger.LogWarning(ex, "Consumer for {Subscription} was closed, resubscribing on the next batch",
                _config.SubscriptionName);
            await ResetConsumerAsync();
            return null;
        }
    }

    private async Task ResetConsumerAsync()
    {
        var consumer = _consumer;
        _consumer = null;
        _unackedMessages.Clear();
        if (consumer == null) return;

        try
        {
            await consumer.DisposeAsync();
        }
        catch (Exception)
        {
            // Best effort; the consumer is already closed.
        }
    }

    private async Task<Message<T>[]> GetNextCustomAsync(CancellationToken ct)
    {
        var list = new List<Message<T>>();

        try
        {
            while (list.Count < _config.BatchSize && !ct.IsCancellationRequested)
            {
                var cts = new CancellationTokenSource(25);
                var message = await _consumer.ReceiveAsync(cts.Token);
                list.Add(message);
            }
        }
        catch (TaskCanceledException)
        {
            // ignore
        }

        return list.ToArray();
    }

    private async Task<Message<T>[]> GetNextBatchAsync(CancellationToken ct)
    {
        var list = new List<Message<T>>();

        while (list.Count < _config.BatchSize && !ct.IsCancellationRequested)
        {
            var message = await _consumer.BatchReceiveAsync(ct);
            if (!message.Any())
                return list.ToArray();
            list.AddRange(message);
        }

        return list.ToArray();
    }

    public async Task FinalizeBatchAsync(MessageContext<T>[] acks, MessageContext<T>[] nacks)
    {
        await AckAsync(acks);
        await NackAsync(nacks);
    }

    private async Task AckAsync(params MessageContext<T>[] messages)
    {
        var messageIds = TakeUnacked(messages);
        if (messageIds.Count == 0) return;

        await AcknowledgeAllAsync(messageIds);
    }

    private async Task NackAsync(params MessageContext<T>[] messages)
    {
        var messageIds = TakeUnacked(messages);
        if (messageIds.Count == 0) return;

        if (_config.RedeliverFailedMessages)
            await Task.WhenAll(messageIds.Select(id => _consumer.NegativeAcknowledge(id)));
        else
            await AcknowledgeAllAsync(messageIds);
    }

    /// <summary>
    /// Issues every ack before awaiting any. The client's <c>AcknowledgeAsync(IEnumerable&lt;MessageId&gt;)</c>
    /// overload awaits each ack in turn on a multi-topic consumer, which serializes a full batch.
    /// </summary>
    private Task AcknowledgeAllAsync(List<MessageId> messageIds) =>
        Task.WhenAll(messageIds.Select(id => _consumer.AcknowledgeAsync(id)));

    /// <summary>
    /// Removes the messages from the unacked set on the calling thread, before anything is sent:
    /// the set is a plain <see cref="Dictionary{TKey,TValue}"/> and must not be touched from
    /// concurrent continuations. Messages it no longer holds are skipped: already finalized (a
    /// failed batch is nacked whole after part of it was acked), listed twice, or delivered by a
    /// consumer that has since been replaced.
    /// </summary>
    private List<MessageId> TakeUnacked(MessageContext<T>[] messages)
    {
        var messageIds = new List<MessageId>(messages?.Length ?? 0);
        if (messages == null) return messageIds;

        foreach (var message in messages)
            if (_unackedMessages.Remove(message.TopicData.Id, out var unacked))
                messageIds.Add(unacked.MessageId);

        return messageIds;
    }

    private async Task<IConsumer<T>> GetConsumerAsync()
    {
        // Ensure Topic Exists
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var topic in _config.Topics)
            await _admin.RequireTopicAsync(topic, cts.Token);

        var client = await _clientResolver.GetPulsarClientAsync();
        var builder = client.NewConsumer(Schema.JSON<T>())
            .ConsumerName(NameUtil.AssemblyNameWithGuid)
            .SubscriptionType(_config.SubscriptionType.ToPulsarSubscriptionType())
            .SubscriptionName(_config.SubscriptionName)
            .Intercept(_intercept);

        if (_config.Topics != null)
            builder = _config.Topics.Length == 1
                ? builder.Topic(_config.Topics.First())
                : builder.Topics(_config.Topics);

        if (_config.IsBeginning != null)
            builder = builder.SubscriptionInitialPosition(
                _config.IsBeginning == true
                    ? SubscriptionInitialPosition.Earliest
                    : SubscriptionInitialPosition.Latest);

        if (_config.BatchSize != null)
        {
            builder = builder.ReceiverQueueSize(_config.BatchSize.Value);
        }

        if (_config.BackoffStrategy != null)
        {
            if (_config.BackoffStrategy is IConstantBackoffStrategy strategy)
            {
                builder = builder.NegativeAckRedeliveryDelay(strategy.Delay);
            }
            else
            {
                throw new NotSupportedException(
                    "Only constant backoff strategies supported for the default consumer.");
            }
        }

        // Only seek when the subscription is about to be created: seeking an existing
        // subscription would rewind its cursor and re-deliver already-processed messages
        // on every restart. Racing instances may both see it as new; they seek to the
        // same timestamp, so the outcome is unchanged.
        var seekToStartDateTime = _config.StartDateTime != null
            && !await ((PulsarTopicAdmin<T>)_admin).SubscriptionExistsAsync(
                _config.Topics, _config.SubscriptionName, cts.Token);

        var consumer = await builder.SubscribeAsync();

        if (seekToStartDateTime)
            await consumer.SeekAsync(PulsarMessageMapper.PublishTimestampFromDate(_config.StartDateTime.Value));

        // Return
        return consumer;
    }

    public async ValueTask DisposeAsync()
    {
        if(_consumer != null) await _consumer.DisposeAsync();
        _consumer = null;
    }
}
