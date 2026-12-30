import {compactContractName} from './contract-name';
import type {TradingWorkspaceSnapshot, WorkspaceTradeOverlay} from './trading-workspace';
import {quoteFresh, type WorkspaceValuationSnapshot} from './workspace-valuation';

export const strategyOptions=[
  {key:'strategyRadar',label:'Strategy radar',tip:'Last closed 1m chart scan and open entries.'},
  {key:'strategyAgreement',label:'Strategy agreement',tip:'One vote per matched chart pattern. Not a trading rule.'},
  {key:'entryQuality',label:'Entry quality',tip:'Decision to paper fill and observed broker offers.'},
  {key:'strategyBoard',label:'Strategy leaderboard',tip:'Closed paper trades after costs across up to 30 recorded sessions.'},
  {key:'combinedExposure',label:'Combined exposure',tip:'Remaining open paper positions across both index desks.'}
] as const;
export type Section=typeof strategyOptions[number]['key'];
export interface StrategyDesk {
  views:Pick<ReadonlyMap<'nifty'|'sensex',TradingWorkspaceSnapshot>,'get'>;
  pulses:ReadonlyMap<string,WorkspaceValuationSnapshot>;
}
export interface RadarFrame {
  closeUtc:string; scanned:string[];
  sessionRead?:{gap:string;openingState:string;warning:string;midday?:string|null;
    open:number;at0930:number;at0945?:number|null;at1000?:number|null;midpoint?:number|null}|null;
  matches:{id:string;side:string;readyUntilUtc:string|null}[];
}
export interface Board {
  sessions:number; asOfUtc:string;
  rows:{id:string; trades:number; wins:number; net:number; drawdown:number}[];
}

const labels:Record<string,string>={
  'opening-range-breakout':'Opening break','opening-range-retest':'Opening retest',
  'vwap-trend-pullback':'VWAP pullback','ema-pullback-continuation':'EMA pullback',
  'intraday-range-breakout-retest':'Range retest','vwap-rejection-reversal':'VWAP rejection',
  'momentum-expansion':'Momentum','inside-range-release':'Inside bar',
  'range-edge-sweep-reversal':'Range sweep','session-open-reclaim':'Open reclaim',
  'trend-zone-retest':'Trend retest','failed-breakout-reversal':'Failed breakout',
  'opening-recovery-ce':'Opening recovery CE','nifty-completed-breakout-retest':'Breakout retest'
};
const setup=(t:WorkspaceTradeOverlay)=>(t.setupId||t.strategy||'Unknown').split('|')[0]
  .replace(/^selective-hedge-/,'').replace(/^exploration-/,'');
export const nameOf=(id:string)=>labels[id]||id.replaceAll('-',' ');
export const tradeName=(t:WorkspaceTradeOverlay)=>nameOf(setup(t));
export const contract=(t:WorkspaceTradeOverlay)=>compactContractName(t).replace(/^(\d+)(CE|PE)$/,(_,s,side)=>Number(s).toLocaleString('en-IN')+' '+side);
const current=(stamp:string,now:number,ms:number)=>now>=Date.parse(stamp)-2000 && now-Date.parse(stamp)<ms;

export function radar(view:TradingWorkspaceSnapshot,now:number){
  const scan=view.strategyRadar;
  const frame=scan && current(scan.closeUtc,now,60000) ? scan : null;
  const ids=new Set([...Object.keys(labels).filter(id=>view.marketCode==='nifty'||!id.startsWith('nifty-')),
    ...(frame?.scanned??[])]);
  const active=view.overlays.filter(t=>t.entryTimeUtc && !t.exitTimeUtc);
  const rows=[...ids].map(id=>{
    const matches=frame?.matches.filter(m=>m.id===id)??[];
    const sides=new Set(matches.map(m=>m.side));
    const vote=sides.size===1 ? matches[0].side : '';
    const ready=matches.some(x=>x.readyUntilUtc && Date.parse(x.readyUntilUtc)>now);
    const open=active.find(t=>setup(t)===id);
    const held=open?contract(open).match(/(CE|PE)$/)?.[1]:'';
    const state=open?'Entered':ready?'Ready':matches.length?'Watching':frame?.scanned.includes(id)?'Scanning':'Awaiting data';
    return {id,side:held||vote,state,vote};
  });
  const rank=['Entered','Ready','Watching','Scanning','Awaiting data'];
  rows.sort((a,b)=>rank.indexOf(a.state)-rank.indexOf(b.state));
  const ce=rows.filter(x=>x.vote==='CE').length,pe=rows.filter(x=>x.vote==='PE').length;
  const votes=rows.filter(r=>frame?.scanned.includes(r.id)).map(r=>r.vote).sort((a,b)=>(a||'Z').localeCompare(b||'Z'));
  return {rows,ce,pe,votes,neutral:votes.length-ce-pe,close:frame?.closeUtc,reading:frame?.sessionRead};
}

export function exposure(desk:StrategyDesk,now:number){
  const lines:{id:string;market:string;contract:string;units:number;entry:number;stop:number|null|undefined;
    capital:number;atStop:number|null;open:number|null}[]=[];
  for(const market of ['nifty','sensex'] as const){
    const view=desk.views.get(market), pulse=desk.pulses.get(market);
    if(!view || !pulse || !current(pulse.observedAtUtc,now,4000))return null;
    const trades=new Map(view.overlays.filter(t=>t.entryTimeUtc&&!t.exitTimeUtc).map(t=>[t.signalId,t]));
    const positions=new Map(pulse.positions.filter(p=>!p.closedAtUtc).map(p=>[p.tradeId,p]));
    if(positions.size!==trades.size)return null;
    for(const [id,p] of positions){
      const trade=trades.get(id);
      if(!trade || p.remainingUnits==null || p.remainingUnits<=0 || !(p.entryPrice>0) ||
        (trade.positionAtUtc && Date.parse(p.positionAtUtc)<Date.parse(trade.positionAtUtc)))return null;
      const units=p.remainingUnits, entry=p.entryPrice;
      const stop=p.premiumStop??(current(view.observedAtUtc,now,10000)?trade.strategyPremiumStop:null);
      const mark=quoteFresh({...trade,quoteMark:p.quote},now)?p.price:null;
      lines.push({id,market,contract:contract(trade),units,entry,stop,capital:entry*units,
        atStop:stop!=null&&stop>0?(stop-entry)*units:null,
        open:mark!=null&&mark>0?(mark-entry)*units:null});
    }
  }
  const total=(key:'atStop'|'open')=>lines.some(l=>l[key]==null)?null:lines.reduce((n,l)=>n+l[key]!,0);
  const atStop=total('atStop'),open=total('open');
  return {lines,capital:lines.reduce((n,l)=>n+l.capital,0),atStop,open,
    change:atStop==null||open==null?null:atStop-open};
}
