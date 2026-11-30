import { WorkspaceCandle, WorkspaceChartEntry, WorkspaceTradeOverlay } from './trading-workspace';

interface ChartEntryFill extends WorkspaceChartEntry {
  at: number;
  time: number;
  evidence?: string[] | null;
}

export interface ChartTradeFill extends ChartEntryFill {
  kind: 'entry' | 'exit';
  eventTimeUtc: string;
  eventPrice: number;
}

export function chartEntryFills(
  trades: readonly WorkspaceTradeOverlay[],
  bars: readonly WorkspaceCandle[],
  history: readonly WorkspaceChartEntry[] = [],
): ChartEntryFill[] {
  return chartTradeFills(trades, bars, history).filter(fill => fill.kind === 'entry').map(fill => ({
    tradeId: fill.tradeId, contract: fill.contract, side: fill.side, entryTimeUtc: fill.entryTimeUtc,
    entryPrice: fill.entryPrice, at: fill.at, time: fill.time, evidence: fill.evidence,
  }));
}

export function chartTradeFills(
  trades: readonly WorkspaceTradeOverlay[],
  bars: readonly WorkspaceCandle[],
  history: readonly WorkspaceChartEntry[] = [],
): ChartTradeFill[] {
  if (!bars.length) return [];
  const entries = new Map<string, WorkspaceChartEntry & Pick<ChartEntryFill, 'evidence'>>(
    history.map(entry => [entry.tradeId, entry]),
  );
  for (const trade of trades) {
    const contract = trade.executionInstrument?.trim();
    const suffix = contract?.toUpperCase().slice(-2);
    const side = suffix === 'CE' || suffix === 'PE' ? suffix
      : trade.executionInstrumentType === 'CallOption' ? 'CE'
      : trade.executionInstrumentType === 'PutOption' ? 'PE' : null;
    if (trade.fillPrice == null || trade.fillPrice <= 0 || !trade.entryTimeUtc ||
        !Number.isFinite(Date.parse(trade.entryTimeUtc)) || !contract || !side) continue;
    entries.set(trade.signalId, {
      tradeId: trade.signalId, entryTimeUtc: trade.entryTimeUtc, entryPrice: trade.fillPrice,
      contract, side, evidence: trade.entryEvidence,
      exitTimeUtc: trade.lifecycleStatus === 'Active' ? null : trade.exitTimeUtc,
      exitPrice: trade.lifecycleStatus === 'Active' ? null : trade.exitPrice,
    });
  }

  const ordered = [...entries.values()].flatMap(entry => {
    const at = Date.parse(entry.entryTimeUtc);
    if (!Number.isFinite(at) || !Number.isFinite(entry.entryPrice) || entry.entryPrice <= 0 ||
        !['CE','PE'].includes(entry.side)) return [];
    const base = {tradeId:entry.tradeId, contract:entry.contract, side:entry.side,
      entryTimeUtc:entry.entryTimeUtc, entryPrice:entry.entryPrice, evidence:entry.evidence};
    const events: Omit<ChartTradeFill,'time'>[] = [{...base, at, kind:'entry',
      eventTimeUtc:entry.entryTimeUtc, eventPrice:entry.entryPrice}];
    const exitAt = Date.parse(entry.exitTimeUtc ?? '');
    if (Number.isFinite(exitAt) && exitAt >= at && entry.exitPrice != null &&
        Number.isFinite(entry.exitPrice) && entry.exitPrice > 0)
      events.push({...base, at:exitAt, kind:'exit', eventTimeUtc:entry.exitTimeUtc!, eventPrice:entry.exitPrice});
    return events;
  })
    .sort((a, b) => a.at - b.at || a.tradeId.localeCompare(b.tradeId));
  if (!ordered.length) return [];
  const starts = bars.map(bar => Date.parse(bar.openTimeUtc));
  const fills: ChartTradeFill[] = [];
  let barIndex = 0;
  for (const entry of ordered) {
    while (barIndex + 1 < bars.length && starts[barIndex + 1] <= entry.at) barIndex++;
    const start = starts[barIndex];
    if (start <= entry.at && entry.at < start + bars[barIndex].intervalSeconds * 1000) {
      fills.push({ ...entry, time: start / 1000 });
    }
  }
  return fills;
}
