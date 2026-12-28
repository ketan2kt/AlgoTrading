using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;
using TradeStamp = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.TradeStamp;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class NiftyDecisionFeed
{
    private TradeStamp? lastFutureTrade;
    private DateTimeOffset proofEnd;
    private string? proofStatus;
    internal sealed record FutureProof(Premium Row, TradeStamp? Unrolled);

    // Independently obtain the exchange minute when the trade stream has a
    // hole and the historical series has not yet rolled. No volume synthesis.
    internal async Task RecoverFutureAsync(DateTimeOffset end,
        Func<Instrument,string,DateTimeOffset,CancellationToken,Task<FutureProof?>> read,
        CancellationToken token)
    {
        Instrument contract;
        long version;
        string key;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (provider != "Upstox" || end <= proofEnd || token.IsCancellationRequested ||
                now < end || now >= end.AddSeconds(1) || end != NiftyClosedMinuteRefresh.CloseAt(now) ||
                !IndexEntrySession.Regular(end.AddMinutes(-1)) ||
                future is not { IsActive: true, Type: InstrumentType.Future, Exchange: "NSE" } ||
                futureKey == null || futureId != future.Id || storedClose == end && storedProvider == provider ||
                Closed(futureBar, futureWindow, now) != null ||
                futureBar?.Start == end.AddMinutes(-1) && futureBar.Conflict) return;
            contract = future;
            key = futureKey;
            version = generation;
            proofEnd = end;
            proofStatus = "Reading";
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var budget = end.AddSeconds(1) - clock.GetUtcNow();
            if (budget <= TimeSpan.Zero) return;
            timeout.CancelAfter(budget);
            var proof = await read(contract, key, end, timeout.Token).WaitAsync(timeout.Token);
            lock (sync)
            {
                if (proofEnd != end) return;
                var now = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    generation != version || futureId != contract.Id || futureKey != key)
                { proofStatus = "ExpiredOrChanged"; return; }
                if (Closed(futureBar, futureWindow, now) != null)
                { proofStatus = "StreamFirst"; return; }
                if (proof is not { Row: { Valid: true, Volume: > 0 and <= long.MaxValue } bar } ||
                    !decimal.IsInteger(bar.Volume)) { proofStatus = "Missing"; return; }
                if (proof.Unrolled is { } stamp &&
                    (stamp.Price != bar.Close || stamp.Total < bar.Volume ||
                    stamp.Epoch < end.AddMinutes(-1).ToUnixTimeMilliseconds() || stamp.Epoch >= end.ToUnixTimeMilliseconds() ||
                    lastFutureTrade is { } last && (last.Total > stamp.Total ||
                        last.Epoch >= stamp.Epoch && !stamp.Corroborates(last))))
                { proofStatus = "TradeMismatch"; return; }
                var native = new Bar(end.AddMinutes(-1), now, bar.Open, bar.High, bar.Low, bar.Close,
                    (long)bar.Volume, Confirmed: true);
                if (futureBar?.Start == native.Start && (futureBar with { Published = now, Confirmed = true }) != native)
                {
                    if (!futureBar.Conflict) generation++;
                    futureBar = futureBar with { Conflict = true };
                    proofStatus = "Conflict";
                    return;
                }
                futureBar = native;
                proofStatus = proof.Unrolled == null ? "Final" : "Verified";
                CheckReady();
            }
        }
        catch (Exception error)
        {
            lock (sync) if (proofEnd == end) proofStatus = error.GetType().Name;
        }
    }
}
