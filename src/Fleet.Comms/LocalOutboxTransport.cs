using System.Text;
using Fleet.Conversations;
using Fleet.Shared;

namespace Fleet.Comms;

public sealed class LocalOutboxTransport(IFleetBus bus, string exchange, ILogger logger) : IOutboxDrainTransport
{
    public string Exchange => exchange;

    public async Task DeclareExchangesAsync(CancellationToken ct)
    {
        await bus.DeclareExchangeAsync(ConversationBroker.CommandExchange, ExchangeKind.Direct, true, ct);
        await bus.DeclareExchangeAsync(ConversationBroker.EventExchange, ExchangeKind.Direct, true, ct);
    }

    public async Task<IReadOnlySet<ulong>> PublishAsync(IReadOnlyList<OutboxMessage> batch, CancellationToken ct)
    {
        var confirmed = new HashSet<ulong>();
        foreach (var message in batch)
        {
            try
            {
                // Commands must survive the agent's first startup. Events need no offline queue.
                var command = Exchange == ConversationBroker.CommandExchange;
                if (command)
                    await bus.SetBindingAsync(new(Exchange, ExchangeKind.Direct,
                        ConversationBroker.CommandQueue(message.RoutingKey), message.RoutingKey,
                        Arguments: ConversationBroker.CommandQueueArguments()), true, ct);
                await bus.PublishAsync(Exchange, message.RoutingKey, Encoding.UTF8.GetBytes(message.PayloadJson ?? "{}"),
                    new Dictionary<string, string> { ["MessageId"] = message.DedupeId }, ct: ct, mandatory: command);
                confirmed.Add(message.Id);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Local outbox publish failed: {Error}", ex.GetType().Name);
                break;
            }
        }
        return confirmed;
    }
}
