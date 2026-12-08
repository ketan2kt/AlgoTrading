import { TradingWorkspaceSnapshot } from './trading-workspace';
import { sessionKey } from './chart-overlays';
import { indexQuoteFresh } from './workspace-valuation';

export function indexChange(view: TradingWorkspaceSnapshot, now?:number) {
  // Backup cache is applied after the workspace's database reads. Its quote
  // can legitimately be newer than the start-of-query snapshot timestamp.
  const observedAt = view.chartDisplay?.evaluatedAtUtc ?? view.observedAtUtc;
  const observed = Date.parse(observedAt);
  if (!Number.isFinite(observed)) return null;
  const today = sessionKey(observedAt);
  const candle = view.candles.filter(c => Number.isFinite(c.close) && c.close > 0 &&
    Date.parse(c.openTimeUtc) <= observed && sessionKey(c.openTimeUtc) === today)
    .sort((a, b) => Date.parse(a.openTimeUtc) - Date.parse(b.openTimeUtc)).at(-1);
  const previous = view.previousSessionClose;
  const previousClose = previous && previous.sessionDate < today && Number.isFinite(previous.price) && previous.price > 0
    ? previous.price : null;
  const backup = view.chartDisplay;
  const backupAt = backup?.timestampUtc ? Date.parse(backup.timestampUtc) : NaN;
  const validBackupPrice = Number.isFinite(backupAt) && backupAt <= observed &&
    sessionKey(backup!.timestampUtc!) === today && backup?.lastPrice != null && backup.lastPrice > 0;
  const live=view.indexQuote;
  const liveNow=now ?? observed;
  const validLive=live && Number.isFinite(Date.parse(live.sourceAtUtc)) &&
    Number.isFinite(Date.parse(live.receivedAtUtc)) && Date.parse(live.sourceAtUtc)<=Date.parse(live.receivedAtUtc) &&
    Date.parse(live.receivedAtUtc)<=liveNow+2000 && (!view.marketCode || live.market===view.marketCode) &&
    sessionKey(live.sourceAtUtc)===sessionKey(new Date(liveNow).toISOString()) && live.price>0;
  // A recovered full snapshot may already contain a newer provider observation.
  // Never let an older cached pulse pin the display behind it.
  const snapshotAt=validBackupPrice ? backupAt : view.lastMarketTimestampUtc ? Date.parse(view.lastMarketTimestampUtc) : NaN;
  const useLive=validLive && (!Number.isFinite(snapshotAt) || Date.parse(live.sourceAtUtc)>=snapshotAt);
  const price = useLive ? live.price : validBackupPrice ? backup!.lastPrice : candle?.close ?? null;
  const snapshotClocksFresh=now===undefined || observed<=liveNow+2000 && liveNow-observed<=4000 &&
    (!Number.isFinite(snapshotAt) || liveNow-snapshotAt<=30000);
  const points = price !== null && previousClose !== null ? price - previousClose : null;
  return { price, previousClose, previousDate: previous?.sessionDate, points,
    timestampUtc:useLive ? live.sourceAtUtc : validBackupPrice ? backup!.timestampUtc : view.lastMarketTimestampUtc,
    percent: points !== null && previousClose !== null ? points / previousClose * 100 : null,
    fresh: useLive ? indexQuoteFresh(live,liveNow) : snapshotClocksFresh && (backup ? (backup.quoteIsFresh ?? backup.isFresh) && validBackupPrice && observed - backupAt <= 30_000 :
      view.isLive && view.isFresh && price !== null && !candle?.isClosed) };
}
