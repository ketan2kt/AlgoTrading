import {exposure,radar,StrategyDesk} from './strategy-panel';
import {TradingWorkspaceSnapshot,WorkspaceTradeOverlay} from './trading-workspace';
import type {WorkspaceValuationSnapshot} from './workspace-valuation';

const close='2026-12-29T04:00:00Z', now=Date.parse(close);
const snapshot=(marketCode:string)=>({
  marketCode, observedAtUtc:close,
  strategyRadar:{closeUtc:close,scanned:['inside-range-release','vwap-trend-pullback','session-open-reclaim'],
    matches:[{id:'inside-range-release',side:'PE',readyUntilUtc:null},
             {id:'inside-range-release',side:'PE',readyUntilUtc:null},
             {id:'session-open-reclaim',side:'CE',readyUntilUtc:'2026-12-29T04:00:15Z'}]},
  overlays:[{signalId:marketCode,setupId:'exploration-vwap-trend-pullback',entryTimeUtc:close,
    executionInstrument:'25000CE',strategyPremiumStop:90} as WorkspaceTradeOverlay]
} as TradingWorkspaceSnapshot);
const pulse=(tradeId:string)=>({observedAtUtc:close,positions:[{tradeId,quantity:100,remainingUnits:40,
  quote:{status:'Fresh',receivedAtUtc:close,sourceAtUtc:close,evaluatedAtUtc:close},
  price:120, entryPrice:100,positionAtUtc:close}]} as WorkspaceValuationSnapshot);
describe('strategy readings',()=>{
  it.each(['nifty','sensex'])('counts %s votes once and only on fresh scans',market=>{
    const v=snapshot(market);
    v.strategyRadar!.sessionRead={gap:'Flat',openingState:'Down move held',warning:'Midpoint lost',
      open:100,at0930:99,midday:'Midday up'};
    const scan=radar(v,now);
    expect(scan.rows.some(r=>r.id==='opening-recovery-ce')).toBe(true);
    expect(scan.reading?.midday).toBe('Midday up');
    expect(radar(v,now+60000).reading).toBeUndefined();
    expect(scan.rows.slice(0,3).map(r=>r.state)).toEqual(['Entered','Ready','Watching']);
    expect(scan).toMatchObject({ce:1,pe:1,neutral:1});
    expect(radar(v,now+16000).rows.some(r=>r.state==='Ready')).toBe(false);
    expect(radar(v,now+60000).votes).toHaveLength(0);
  });
  it('counts remaining units once; hides incomplete or stale exposure and avoids partial totals',()=>{
    const views=new Map(['nifty','sensex'].map(m=>[m,snapshot(m)] as const));
    const pulses=new Map([['nifty',pulse('nifty')]]);
    const desk:StrategyDesk={views,pulses};
    expect(exposure(desk,now)).toBeNull();
    pulses.set('sensex',pulse('sensex'));
    expect(exposure(desk,now)).toMatchObject({capital:8000,open:1600,atStop:-800,change:-2400});
    expect(exposure(desk,now+5000)).toBeNull();
    pulses.get('sensex')!.positions[0].quote.status='Stale';
    expect(exposure(desk,now)).toMatchObject({capital:8000,open:null,atStop:-800,change:null});
    pulses.get('nifty')!.positions[0].remainingUnits=null;
    expect(exposure(desk,now)).toBeNull();
  });
});
