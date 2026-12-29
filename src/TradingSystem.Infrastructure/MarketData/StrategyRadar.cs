using System.Collections.Concurrent;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Latest closed-minute observations only. Trading never reads this projection.
internal sealed class StrategyRadar
{
    private readonly ConcurrentDictionary<string, WorkspaceRadar> latest = new();

    public void Record(string market, DateTimeOffset close, string[] scanned,
        IEnumerable<StrategySignal> matches, IEnumerable<(string Id, Direction Side, DateTimeOffset Until)> ready)
    {
        var candidates = ready.ToArray();
        var values = matches.Select(s => new WorkspaceRadarMatch(s.StrategyId,
            s.Direction == Direction.Buy ? "CE" : "PE",
            candidates.Where(x => x.Side == s.Direction &&
                StrategyEvaluationContext.SetupId(x.Id) == StrategyEvaluationContext.SetupId(s.StrategyId))
                .Select(x => (DateTimeOffset?)x.Until).Max())).Distinct().ToArray();
        var frame = new WorkspaceRadar(close, scanned, values);
        latest.AddOrUpdate(market, frame, (_, last) => last.CloseUtc > close ? last : frame);
    }

    public WorkspaceRadar? Read(string market, DateTimeOffset now) =>
        latest.TryGetValue(market, out var frame) && now >= frame.CloseUtc &&
            now < frame.CloseUtc.AddMinutes(1) ? frame : null;
}
