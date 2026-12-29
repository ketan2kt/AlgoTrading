using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomatedPaperTradingService
{
    // The checkpoint and signal are written by the same scoped SaveChanges.
    // A signal alone (including legacy data) is never authority to retry.
    internal static class NiftyQuoteRecovery
    {
        private const string Pending = "NiftyPendingEntryQuote";

        // Retry only transient read failures, never a denied, throttled or
        // malformed request, a risk rejection, or a failed broker submission.
        internal static bool Transient(Exception error) => error is
            TimeoutException or OperationCanceledException or
            HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.RequestTimeout or
                System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or
                System.Net.HttpStatusCode.GatewayTimeout } or
            GrowwApiException { ErrorCode: "INCOMPLETE_BOOK" or "STALE_DATA", StatusCode: null or 200 } or
            GrowwApiException { StatusCode: 408 or 502 or 503 or 504 };

        internal static void Stage(TradingDbContext db, StrategySignal signal, Guid contract) =>
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", signal.InstrumentId,
                signal.MarketDataTimestampUtc, Pending, signal.Confidence,
                JsonSerializer.Serialize(new NiftyRecheck(signal, contract))));

        // Both normal completion and restart have to win this same insert
        // before proceeding. The audit PK is the original signal ID; concurrent
        // readers cannot both win, even when a process dies after the commit.
        internal static async Task<bool> SealAsync(TradingDbContext db, StrategySignal signal,
            bool recovering, CancellationToken token)
        {
            var claim = new MarketStrategyAudit(signal.SignalId, "nifty", signal.InstrumentId,
                signal.MarketDataTimestampUtc, recovering ? "NiftyQuoteRecheck" : "NiftyQuoteAcquired",
                signal.Confidence, JsonSerializer.Serialize(new { signalId = signal.SignalId }));
            db.MarketStrategyAudits.Add(claim);
            try
            {
                await db.SaveChangesAsync(token);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation } && ex.Entries.Any(e => e.Entity == claim))
            {
                db.Entry(claim).State = EntityState.Detached;
                return false;
            }
        }

        internal static async Task<NiftyRecheck?> TakeAsync(TradingDbContext db, Signal row,
            DateTimeOffset now, CancellationToken token)
        {
            var close = row.MarketDataTimestampUtc;
            if (now < close || now >= close.AddMinutes(1) || now >= row.ExpiresAtUtc) return null;
            var data = await db.MarketStrategyAudits.AsNoTracking().Where(a =>
                    a.Market == "nifty" && a.UnderlyingInstrumentId == row.InstrumentId &&
                    a.CandleTimeUtc == close && a.Outcome == Pending)
                .Select(a => a.ReasonsJson).ToListAsync(token);
            NiftyRecheck? saved = null;
            try
            {
                foreach (var json in data)
                {
                    var checkpoint = JsonSerializer.Deserialize<NiftyRecheck>(json);
                    if (checkpoint?.Signal?.SignalId != row.Id) continue;
                    if (saved != null) return null;
                    saved = checkpoint;
                }
            }
            catch (JsonException) { return null; }
            if (saved?.Signal is not { } original || saved.Contract is not { } contract ||
                contract == Guid.Empty || original.SignalId != row.Id || original.Direction != row.Direction ||
                original.InstrumentId != row.InstrumentId || original.MarketDataTimestampUtc != close ||
                !saved.Matches(original, contract, now)) return null;
            var reference = $"{row.Id:N}-ENTRY";
            if (await db.MarketStrategyAudits.AnyAsync(a => a.Id == row.Id, token) ||
                await db.RiskDecisions.AnyAsync(x => x.SignalId == row.Id, token) ||
                await db.PaperBrokerEvents.AnyAsync(x => x.ClientReference == reference, token)) return null;
            return await SealAsync(db, original, true, token) ? saved with { QuoteClaimed = true } : null;
        }
    }
}
