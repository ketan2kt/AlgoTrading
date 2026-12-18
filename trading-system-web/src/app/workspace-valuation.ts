import {TradingWorkspaceSnapshot, WorkspaceTradeOverlay} from './trading-workspace';

export interface WorkspaceQuoteMark {
  status:string; provider:string|null; sourceAtUtc:string|null; receivedAtUtc:string|null; evaluatedAtUtc:string;
}
export interface WorkspacePositionValuation {
  tradeId:string; positionAtUtc:string; closedAtUtc:string|null; price:number|null;
  pnl:{gross:number;costs:number;net:number}|null; quote:WorkspaceQuoteMark; quantity:number; entryPrice:number;
}
export interface WorkspaceValuationSnapshot {
  market:string; readAtUtc:string; observedAtUtc:string; positions:WorkspacePositionValuation[];
  indexQuote?:WorkspaceIndexQuote|null;
}
export interface WorkspaceFuturesPressure {
  minutes:number; openUtc:string; asOfUtc:string; provider:string; contract:string;
  buyPercent:number|null; confidence:'Low'|'Medium'|'High'; coveragePercent:number; samples:number;
  optionsConfirmed?:boolean;
}
export interface WorkspaceBookPressure {
  minutes:number; asOfUtc:string; provider:string; contract:string; bidPercent:number;
  changedSeconds:number; minimumCoverage:number;
}
export interface WorkspaceIndexQuote {
  market:string;price:number;provider:string;sourceAtUtc:string;receivedAtUtc:string;
  futuresPressure?:WorkspaceFuturesPressure[]|null;
  bookPressure?:WorkspaceBookPressure[]|null;
}
export function indexQuoteFresh(q:WorkspaceIndexQuote,now=Date.now()):boolean {
  const source=Date.parse(q.sourceAtUtc),receipt=Date.parse(q.receivedAtUtc);
  return q.price>0 && Number.isFinite(q.price+source+receipt) && source<=receipt && receipt<=now+2000 &&
    now-source<=30000 && now-receipt<=4000;
}
export function valuationPollDue(pending:boolean,attempt:number|undefined,last:WorkspaceValuationSnapshot|undefined,now:number,
  index?:WorkspaceIndexQuote|null):boolean {
  if (pending || (attempt !== undefined && now-attempt < 1000)) return false;
  const pulseAge = last ? now-Date.parse(last.observedAtUtc) : NaN;
  // A working position stream is not evidence the index stream is current, or vice versa.
  // A new envelope must not conceal a gap in a held option's receipts.
  if (!Number.isFinite(pulseAge) || pulseAge < -2000 || pulseAge >= 1000) return true;
  if (index===null || (index && (!indexQuoteFresh(index,now) || now-Date.parse(index.receivedAtUtc) >= 1500))) return true;
  return !!last?.positions.some(p => !p.closedAtUtc && (p.quote?.status !== 'Fresh' ||
    !p.quote.receivedAtUtc || !Number.isFinite(Date.parse(p.quote.receivedAtUtc)) ||
    now-Date.parse(p.quote.receivedAtUtc) >= 2000));
}
export function quoteFresh(t:WorkspaceTradeOverlay, now=Date.now()):boolean {
  if(t.exitTimeUtc)return true;
  const q=t.quoteMark;
  if(!q || q.status!=='Fresh' || !q.sourceAtUtc || !q.receivedAtUtc)return false;
  const source=Date.parse(q.sourceAtUtc), receipt=Date.parse(q.receivedAtUtc), evaluated=Date.parse(q.evaluatedAtUtc);
  return Number.isFinite(source+receipt+evaluated) && source<=receipt && receipt<=evaluated &&
    evaluated<=now+2000 && now-source<=30000 && now-receipt<=4000 && now-evaluated<=4000;
}
export function quoteLabel(t:WorkspaceTradeOverlay, now=Date.now()):string {
  if(t.exitTimeUtc)return '';
  const q=t.quoteMark;
  const age=q?.sourceAtUtc ? Math.max(0,Math.floor((now-Date.parse(q.sourceAtUtc))/1000)) : null;
  const source=q?.provider?.toLowerCase().includes('upstox')?'U':q?.provider?.toLowerCase().includes('groww')?'G':'Q';
  return quoteFresh(t,now) ? `${source} ${age}s` : age==null?'No quote':`Stale ${age}s`;
}
export function applyWorkspaceValuation(view:TradingWorkspaceSnapshot, value:WorkspaceValuationSnapshot|undefined):TradingWorkspaceSnapshot {
  if(!['nifty','sensex'].includes(view.marketCode ?? ''))return view;
  const rows=new Map(value?.positions.map(p=>[p.tradeId,p]) ?? []);
  return {...view,overlays:view.overlays.map(t=>{
    if(t.exitTimeUtc || !t.entryTimeUtc)return t;
    const row=rows.get(t.signalId);
    if(row?.closedAtUtc)return {...t,exitTimeUtc:row.closedAtUtc,lifecycleStatus:'Closed · syncing',
      currentOptionPrice:null,exitPrice:null,realisedPnl:null,unrealisedPnl:null,openPnlEstimate:null,exitBreakdown:null};
    // Chart reads and valuation reads are independent. Compare authoritative
    // lifecycle versions, not the unrelated time a chart query started.
    if(row && value && (t.positionAtUtc ? Date.parse(row.positionAtUtc)>=Date.parse(t.positionAtUtc) :
      row.quantity===t.quantity && row.entryPrice===t.fillPrice && Date.parse(value.readAtUtc)>=Date.parse(view.observedAtUtc)))
      return {...t,currentOptionPrice:row.price,openPnlEstimate:row.pnl,unrealisedPnl:row.pnl?.net ?? null,
        quantity:row.quantity,fillPrice:row.entryPrice,quoteMark:row.quote,positionAtUtc:row.positionAtUtc};
    return {...t,currentOptionPrice:null,openPnlEstimate:null,unrealisedPnl:null,
      quoteMark:{status:'Unavailable',provider:null,sourceAtUtc:null,receivedAtUtc:null,evaluatedAtUtc:view.observedAtUtc}};
  })};
}
