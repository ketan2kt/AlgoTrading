using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class NiftyDecisionFeed
{
    private DateTimeOffset committedIndex, committedContract;
    private Guid committedFutureId;

    // Hints only: both the source and the actual immutable row are checked
    // again in the decision's single DB snapshot. Never transfer prices across
    // routes or combine data from different contracts or closing minutes.
    internal void NoteCommit(DateTimeOffset end, Guid? contract = null)
    {
        lock (sync)
        {
            if (end != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow())) return;
            if (contract is { } id) (committedContract, committedFutureId) = (end, id);
            else committedIndex = end;
            CheckReady();
        }
    }

    private bool CanReadComplement(DateTimeOffset end, DateTimeOffset now) =>
        futureKey != null && (routing == null || routing.Source == provider) &&
        (committedIndex == end && Closed(futureBar, futureWindow, now) != null ||
         committedContract == end && committedFutureId == futureId && Closed(cashBar, indexWindow, now) != null);

    private Bar? CommittedBar(List<Candle> rows, Guid instrument, DateTimeOffset end, Bar? native, bool volume)
    {
        if (rows.Count == 0 || routing != null && routing.Source != provider) return null;
        var last = rows[^1];
        if (last.OpenTimeUtc != end.AddMinutes(-1) || last.InstrumentId != instrument ||
            last.Source != provider || !last.IsValid || last.IntervalSeconds != 60 ||
            volume && last.Volume <= 0 || native?.Start == last.OpenTimeUtc &&
            (native.Conflict || !native.Matches(last, volume))) return null;
        return new(last.OpenTimeUtc, end, last.Open, last.High, last.Low, last.Close, last.Volume, Confirmed: true);
    }
}
