import {applyWorkspaceValuation,quoteFresh,quoteLabel,valuationPollDue,WorkspaceValuationSnapshot} from './workspace-valuation';
import {TradingWorkspaceSnapshot,WorkspaceTradeOverlay} from './trading-workspace';

describe('independent display valuations',()=>{
  const at='2026-12-04T06:00:00Z', ms=Date.parse(at);
  const trade=()=>({signalId:'t',entryTimeUtc:'2026-12-04T05:00:00Z',exitTimeUtc:null,
    quantity:150,fillPrice:100,currentOptionPrice:100,unrealisedPnl:0,lifecycleStatus:'Active'} as WorkspaceTradeOverlay);
  const view=(market='nifty')=>({marketCode:market,observedAtUtc:at,overlays:[trade()],candles:[],paperAutomation:{}} as unknown as TradingWorkspaceSnapshot);
  const pulse=(market='nifty'):WorkspaceValuationSnapshot=>({market,readAtUtc:at,observedAtUtc:at,positions:[{
    tradeId:'t',positionAtUtc:at,closedAtUtc:null,price:110,quantity:150,entryPrice:100,pnl:{gross:1500,costs:100,net:1400},
    quote:{status:'Fresh',provider:'Upstox',sourceAtUtc:at,receivedAtUtc:at,evaluatedAtUtc:at}}]});
  it.each(['nifty','sensex'])('prices %s without a full chart update and leaves the original untouched',market=>{
    const v=view(market), before=JSON.stringify(v), p=pulse(market), next=applyWorkspaceValuation(v,p);
    expect(next.overlays[0].openPnlEstimate?.net).toBe(1400);expect(next.overlays[0].currentOptionPrice).toBe(110);
    expect(next.observedAtUtc).toBe(at);expect(JSON.stringify(v)).toBe(before);
    expect(quoteFresh(next.overlays[0],ms+3000)).toBe(true);expect(quoteLabel(next.overlays[0],ms+3000)).toBe('U 3s');
  });
  it('expires even when all updates stop; no newly generated dashboard timestamp refreshes a quote',()=>{
    const t=applyWorkspaceValuation(view(),pulse()).overlays[0];
    expect(quoteFresh(t,ms+5000)).toBe(false);expect(quoteLabel(t,ms+15000)).toBe('Stale 15s');
    t.quoteMark={...t.quoteMark!,sourceAtUtc:'2026-12-04T05:59:20Z'};
    expect(quoteFresh(t,ms)).toBe(false);
  });
  it('never resurrects a final result or invents a final P&L while closing',()=>{
    const v=view();v.overlays[0]={...trade(),exitTimeUtc:at,realisedPnl:500};
    expect(applyWorkspaceValuation(v,pulse()).overlays[0].realisedPnl).toBe(500);
    const p=pulse();p.positions[0].closedAtUtc=at;
    const t=applyWorkspaceValuation(view(),p).overlays[0];
    expect(t.exitTimeUtc).toBe(at);expect(t.realisedPnl).toBeNull();expect(t.openPnlEstimate).toBeNull();
    expect(applyWorkspaceValuation({...view(),overlays:[t]},pulse()).overlays[0].exitTimeUtc).toBe(at);
  });
  it.each(['nifty','sensex'])('does not confuse a slower chart request clock with %s lifecycle changes',market=>{
    const v=view(market);v.observedAtUtc='2026-12-04T06:00:03Z';v.overlays[0].positionAtUtc=at;
    const p=pulse(market);p.readAtUtc='2026-12-04T06:00:01Z';p.observedAtUtc='2026-12-04T06:00:03.5Z';
    p.positions[0].quote={...p.positions[0].quote,sourceAtUtc:'2026-12-04T06:00:03Z',receivedAtUtc:'2026-12-04T06:00:03Z',evaluatedAtUtc:p.observedAtUtc};
    const t=applyWorkspaceValuation(v,p).overlays[0];
    expect(t.openPnlEstimate?.net).toBe(1400);expect(quoteFresh(t,ms+3700)).toBe(true);
    expect(quoteFresh(t,ms+8000)).toBe(false);
  });
  it('rejects ambiguous versionless positions and future or missing quote metadata',()=>{
    const v=view();v.observedAtUtc='2026-12-04T06:00:03Z';
    v.overlays[0].quantity=200;
    const t=applyWorkspaceValuation(v,pulse()).overlays[0];expect(t.openPnlEstimate).toBeNull();
    expect(quoteFresh(trade(),ms)).toBe(false);
    const p=pulse();p.positions[0].quote.sourceAtUtc='2026-12-04T06:00:01Z';
    expect(quoteFresh(applyWorkspaceValuation(view(),p).overlays[0],ms)).toBe(false);
  });
  it('does not change another market',()=>{
    const v=view('natural-gas');expect(applyWorkspaceValuation(v,pulse())).toBe(v);
  });
  it.each(['nifty','sensex'])('polls %s on an independent option or index gap without extending stale clocks',market=>{
    const p=pulse(market), later=new Date(ms+2100).toISOString();
    const index={market,price:100,provider:'Groww',sourceAtUtc:later,receivedAtUtc:later};
    p.observedAtUtc=later;
    expect(valuationPollDue(false,ms,p,ms+2100,index)).toBe(true);
    expect(valuationPollDue(true,ms,p,ms+2100,index)).toBe(false);
    const t=applyWorkspaceValuation(view(market),p).overlays[0];
    expect(quoteFresh(t,ms+4000)).toBe(true);
    expect(quoteFresh(t,ms+4001)).toBe(false);
    p.positions[0].quote={...p.positions[0].quote,sourceAtUtc:later,receivedAtUtc:later,evaluatedAtUtc:later};
    expect(valuationPollDue(false,ms,p,ms+2100,index)).toBe(false);
    expect(valuationPollDue(false,ms,p,ms+2100,null)).toBe(true);
    expect(valuationPollDue(false,ms,p,ms+2100,{...index,sourceAtUtc:at,receivedAtUtc:at})).toBe(true);
    expect(quoteFresh(applyWorkspaceValuation(view(market),p).overlays[0],ms+4001)).toBe(true);
  });
  it('keeps slow HTTP fallback within the freshness budget without overlapping requests',()=>{
    const attempts:number[]=[];let pendingUntil=-1, last:WorkspaceValuationSnapshot|undefined,attempt:number|undefined;
    for(let step=0;step<=16;step++){
      const now=ms+step*1000;
      if(pendingUntil>0 && now>=pendingUntil){
        const received=new Date(pendingUntil).toISOString();
        last={...pulse(),observedAtUtc:received};
        last.positions[0].quote={...last.positions[0].quote,sourceAtUtc:received,receivedAtUtc:received,evaluatedAtUtc:received};
        pendingUntil=-1;
      }
      if(valuationPollDue(pendingUntil>now,attempt,last,now)){attempt=now;attempts.push(step);pendingUntil=now+1150;}
    }
    expect(attempts).toEqual([0,3,6,9,12,15]);
    expect(valuationPollDue(true,undefined,undefined,ms)).toBe(false);
    expect(valuationPollDue(false,ms,undefined,ms+999)).toBe(false);
  });
  it('keeps newer partial/add-on lifecycle state despite an earlier chart request clock',()=>{
    const v=view();v.overlays[0].positionAtUtc='2026-12-04T06:00:02Z';v.overlays[0].quantity=180;
    const p=pulse();p.readAtUtc='2026-12-04T06:00:03Z';
    const t=applyWorkspaceValuation(v,p).overlays[0];
    expect(t.quantity).toBe(180);expect(t.openPnlEstimate).toBeNull();
  });
});
