import {MarketReads,PremiumWindow} from './market-read';
import type {TradingWorkspaceSnapshot,WorkspaceTradeOverlay} from './trading-workspace';
import type {WorkspaceValuationSnapshot} from './workspace-valuation';

const t=Date.parse('2026-12-24T05:00:01Z');
const iso=(n=t)=>new Date(n).toISOString();
const markets=['nifty','sensex'] as const;
type Market=typeof markets[number];
function view(market:Market,side=1,price=100+46*side,now=t){
  return {marketCode:market,observedAtUtc:iso(now),indexQuote:{market,price,provider:'Upstox',
    sourceAtUtc:iso(now),receivedAtUtc:iso(now)},overlays:[],engineRead:{candleTimeUtc:iso(now-61000),
    outcome:'NoSignal',reason:'No valid setup'},candles:Array.from({length:45},(_,i)=>{
    const v=100+i*side;
    return {openTimeUtc:iso(t-1000-(45-i)*60000),open:v,close:v,low:v-0.5,high:v+0.5,
      volume:0,isClosed:true,intervalSeconds:60};
  })} as unknown as TradingWorkspaceSnapshot;
}
function pulse(market:Market,seconds:number,side=1,strike=26000):WorkspaceValuationSnapshot{
  const time=iso(t+seconds*1000);
  return {market,readAtUtc:time,observedAtUtc:time,positions:[],premiumPair:{strike,expiry:'2026-12-29',
    spot:26000+side*seconds,call:150+seconds*side,put:140-seconds*side,oldestSourceUtc:time,newestSourceUtc:time}};
}

describe('read-only market context',()=>{
  it.each(markets)('%s follows both option sides, rejects lag, expires and restarts comparisons',market=>{
    for(const side of [1,-1]){
      const window=new PremiumWindow();
      for(let s=0;s<=15;s++)window.observe(pulse(market,s,side));
      expect(window.read(t+15000).text).toBe(side===1?'CE confirms':'PE confirms');
      const bad=pulse(market,16,side);
      if(side>0)bad.premiumPair!.call=100;else bad.premiumPair!.put=90;
      window.observe(bad);
      expect(window.read(t+16000).text).toContain('lagging');
      expect(window.read(t+20001).text).toBe('—');
      window.observe(pulse(market,21,side));
      expect(window.read(t+21000).text).toBe('Sampling');
      for(let s=22;s<=36;s++)window.observe(pulse(market,s,side));
      window.observe(pulse(market,37,side,26100));
      expect(window.read(t+37000).text).toBe('Sampling');
      const async=pulse(market,38,side,26100);
      async.premiumPair!.oldestSourceUtc=iso(t+35000);
      window.observe(async);
      expect(window.read(t+41500).text).toBe('—');
    }
  });

  it.each(markets)('%s updates with peer ticks and discards stale, mismatched and incomplete inputs',market=>{
    const store=new MarketReads(),peer=market==='nifty'?'sensex':'nifty';
    const views=new Map<Market,TradingWorkspaceSnapshot>([[market,view(market)],[peer,view(peer)]]);
    const read=(now=t)=>{store.update(views,new Map(),now);return store.get(market)!;};
    const r=read();
    expect(r.maturity.text).toBe('Mature');
    expect(r.pullback.text).toBe('In trend');
    expect(r.breakout.text).toBe('Holding ↑');
    expect(r.agreement.text).toBe('Both ↑');
    expect(r.opportunity.detail).toContain('No valid setup');
    // Only the live tick changes. A real intrabar reversal keeps the same
    // history and the earlier high; it doesn't rewrite the last 45 closes.
    views.set(peer,view(peer,1,112,t+100));
    expect(read(t+100).agreement.text).toBe('Diverging');
    views.set(market,view(market,1,80,t+3000));
    const flip=read(t+3000);
    expect(flip.agreement.text).toBe('—');
    expect(flip.breakout.text).toBe('Failed ↑');
    expect(flip.pullback.text).toBe('Reversal risk');
    expect(read(t+8000).live).toBe(false);
    const recovered=view(market,1,150,t+8100);
    views.set(market,recovered);
    expect(read(t+8100).live).toBe(true);
    views.set(market,{...recovered,candles:recovered.candles.slice(0,-1)});
    expect(read(t+8100).maturity.text).toBe('—');
    views.set(market,view(peer));
    expect(read(t+8100)).toBeUndefined();
  });

  it.each(markets)('%s distinguishes active CE/PE health from a pending or expired watch',market=>{
    for(const side of [1,-1]){
      const store=new MarketReads(),v=view(market,side),p=pulse(market,0,side);
      p.entryWatch={side:side>0?'CE':'PE',strike:83000,startUtc:iso(t-59000),stage:'Rebound'};
      const read=(now=t)=>{
        store.update(new Map([[market,v]]),new Map([[market,p]]),now);
        return store.get(market)!;
      };
      expect(read().opportunity.text.includes('Watching')).toBe(market==='sensex');
      expect(read(t+1100).opportunity.text).not.toContain('Watching');
      const trade={signalId:'t',entryTimeUtc:iso(t-20000),fillPrice:100,currentOptionPrice:113,
        executionInstrumentType:side>0?'CallOption':'PutOption',executionStopLoss:90,strategy:'Fixture',
        lifecycleStatus:'Active',quoteMark:{status:'Fresh',sourceAtUtc:iso(),receivedAtUtc:iso(),evaluatedAtUtc:iso()}} as WorkspaceTradeOverlay;
      v.overlays=[trade];
      expect(read().health.get('t')?.text).toBe('Intact');
      expect(read().opportunity.text).toContain('open');
      trade.currentOptionPrice=90;
      expect(read().health.get('t')?.text).toBe('At SL');
      expect(read(t+5000).health.get('t')?.text).toBe('—');
      trade.exitTimeUtc=iso();
      expect(read().health.size).toBe(0);
    }
  });
});
