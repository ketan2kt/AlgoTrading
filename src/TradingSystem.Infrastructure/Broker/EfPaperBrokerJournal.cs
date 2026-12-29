using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Broker;

internal sealed class EfPaperBrokerJournal(IServiceScopeFactory scopeFactory)
    : IPaperBrokerJournal
{
    public async Task<IReadOnlyList<PaperBrokerJournalEntry>> ReadAllAsync(
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        return await EntryLedger.ReadAsync(context, """
            SELECT "Id", "Sequence", "EventType", "ClientReference", "PayloadJson", "OccurredAtUtc"
            FROM trading.paper_broker_events ORDER BY "Sequence"
            """, r => new PaperBrokerJournalEntry(r.GetGuid(0), r.GetInt64(1), r.GetString(2),
                r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5)), cancellationToken);
    }

    public async Task AppendAsync(
        PaperBrokerJournalEntry entry,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var row = new PaperBrokerEvent(
            entry.Id,
            entry.Sequence,
            entry.EventType,
            entry.ClientReference,
            entry.PayloadJson,
            entry.OccurredAtUtc);
        await EntryLedger.AppendAsync(context, $"""
            INSERT INTO trading.paper_broker_events
              ("Id","Sequence","EventType","ClientReference","PayloadJson","OccurredAtUtc")
            VALUES ({row.Id},{row.Sequence},{row.EventType},{row.ClientReference},{row.PayloadJson}::jsonb,{row.OccurredAtUtc})
            """, cancellationToken);
    }
}
