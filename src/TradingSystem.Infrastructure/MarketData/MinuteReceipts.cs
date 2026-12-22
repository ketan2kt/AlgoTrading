namespace TradingSystem.Infrastructure.MarketData;

// Raw live messages received between snapshots, before freshness or OHLC checks.
// Never clear this evidence on resubscription or use it for a trading decision.
internal sealed class MinuteReceipts
{
    private readonly Lock sync = new();
    private readonly Counter cash = new(), future = new(), sensex = new();
    internal sealed record Counts(int Received, int Ahead, int OverTwoSeconds, int OverFourSeconds, int Resets);
    private sealed class Counter
    {
        internal int Received, Ahead, OverTwo, OverFour, Resets;
        internal Counts Take()
        {
            var row = new Counts(Received, Ahead, OverTwo, OverFour, Resets);
            Received = Ahead = OverTwo = OverFour = Resets = 0;
            return row;
        }
    }

    private Counter Find(string key) => key == NiftyDecisionFeed.CashKey ? cash :
        key == NiftyDecisionFeed.SensexKey ? sensex : future;

    internal void Arrived(string key, long lag)
    {
        lock (sync)
        {
            var count = Find(key);
            count.Received++;
            if (lag < 0) count.Ahead++;
            if (lag > 2000) count.OverTwo++;
            if (lag > 4000) count.OverFour++;
        }
    }

    internal void Reset(string key) { lock (sync) Find(key).Resets++; }

    internal sealed record Snapshot(Counts Nifty, Counts Future, Counts Sensex);
    internal Snapshot Take() { lock (sync) return new(cash.Take(), future.Take(), sensex.Take()); }
}
