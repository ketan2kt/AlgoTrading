import { describe, expect, it } from 'vitest';
import { indexChange } from './index-change';
import { TradingWorkspaceSnapshot } from './trading-workspace';

function view(price = 10474, previous = 10000): TradingWorkspaceSnapshot {
  return { observedAtUtc:'2026-11-05T04:01:02Z', isLive:true, isFresh:true,
    previousSessionClose:{price:previous,sessionDate:'2026-11-04'}, candles:[{
      openTimeUtc:'2026-11-05T04:01:00Z',intervalSeconds:60,open:price,high:price,low:price,close:price,volume:0,isClosed:false
    }] } as TradingWorkspaceSnapshot;
}

describe('index day change', () => {
  it.each(['nifty','sensex','bank-nifty'])('updates %s immediately without rewriting candles or trading health', marketCode=>{
    const snapshot={...view(),marketCode,indexQuote:{market:marketCode,price:10550,provider:'Groww',
      sourceAtUtc:'2026-11-05T04:01:03Z',receivedAtUtc:'2026-11-05T04:01:03.100Z'}};
    const before=JSON.stringify(snapshot.candles),now=Date.parse('2026-11-05T04:01:03.200Z');
    expect(indexChange(snapshot,now)?.price).toBe(10550);
    expect(indexChange(snapshot,now)?.fresh).toBe(true);
    expect(indexChange(snapshot,now+5000)?.fresh).toBe(false);
    expect(JSON.stringify(snapshot.candles)).toBe(before);
    expect(snapshot.observedAtUtc).toBe(view().observedAtUtc);
  });
  it.each(['nifty','sensex','bank-nifty'])('uses %s display evaluation time without changing trading freshness', marketCode => {
    const snapshot: TradingWorkspaceSnapshot = {...view(), marketCode, isLive:false, isFresh:false,
      chartDisplay:{source:'Upstox',isFresh:false,quoteIsFresh:true,candlesAreFresh:false,
        evaluatedAtUtc:'2026-11-05T04:01:12Z',timestampUtc:'2026-11-05T04:01:10Z',lastPrice:10500}};
    expect(indexChange(snapshot)?.price).toBe(10500);
    expect(indexChange(snapshot)?.fresh).toBe(true); // Fresh quote, delayed candles reported separately.
    expect(snapshot.isFresh).toBe(false);
    expect(snapshot.observedAtUtc).toBe('2026-11-05T04:01:02Z');
    snapshot.chartDisplay!.timestampUtc='2026-11-05T04:00:41Z';
    expect(indexChange(snapshot)?.fresh).toBe(false);
    snapshot.chartDisplay!.timestampUtc='2026-11-05T04:01:13Z';
    expect(indexChange(snapshot)?.fresh).toBe(false);
  });
  it('shows backup prices without claiming that the trading feed recovered', () => {
    const snapshot = {...view(), isLive:false, isFresh:false,
      chartDisplay:{source:'Upstox',isFresh:true,timestampUtc:'2026-11-05T04:01:01Z',lastPrice:10500}};
    expect(indexChange(snapshot)?.price).toBe(10500);
    expect(indexChange(snapshot)?.fresh).toBe(true);
    expect(snapshot.isFresh).toBe(false);
    snapshot.chartDisplay.timestampUtc='2026-11-05T04:00:00Z';
    expect(indexChange(snapshot)?.fresh).toBe(false);
  });
  it('does not let an older cached pulse override a recovered newer chart quote',()=>{
    const snapshot={...view(),marketCode:'nifty',lastMarketTimestampUtc:'2026-11-05T04:01:02Z',indexQuote:{market:'nifty',price:9000,provider:'Upstox',
      sourceAtUtc:'2026-11-05T04:01:00Z',receivedAtUtc:'2026-11-05T04:01:00Z'}};
    expect(indexChange(snapshot,Date.parse(snapshot.observedAtUtc))?.price).toBe(10474);
    expect(indexChange(snapshot,Date.parse(snapshot.observedAtUtc)+5000)?.fresh).toBe(false);
    snapshot.indexQuote.sourceAtUtc='2026-11-05T04:01:03Z';snapshot.indexQuote.receivedAtUtc='2026-11-05T04:01:03Z';
    snapshot.indexQuote.market='sensex';
    expect(indexChange(snapshot,Date.parse(snapshot.observedAtUtc))?.price).toBe(10474);
  });
  it.each(['nifty','sensex','bank-nifty'])('updates %s from its own snapshot', market => {
    const snapshot = {...view(),marketCode:market};
    expect(indexChange(snapshot)?.points).toBe(474);
    expect(indexChange(snapshot)?.percent).toBeCloseTo(4.74);
    snapshot.candles[0].close = 9900;
    expect(indexChange(snapshot)?.points).toBe(-100);
    expect(indexChange(snapshot)?.percent).toBe(-1);
  });
  it('handles flat, missing and stale prices honestly', () => {
    expect(indexChange(view(10000))?.points).toBe(0);
    expect(indexChange({...view(),previousSessionClose:null})?.percent).toBeNull();
    expect(indexChange(view(100,0))?.percent).toBeNull();
    expect(indexChange({...view(),isFresh:false})?.fresh).toBe(false);
    expect(indexChange({...view(),candles:[]})?.price).toBeNull();
  });
  it('does not treat a previous session or future candle as the current price', () => {
    const snapshot=view();
    snapshot.candles[0].openTimeUtc='2026-11-04T09:59:00Z';
    expect(indexChange(snapshot)?.price).toBeNull();
    snapshot.candles[0].openTimeUtc='2026-11-05T04:02:00Z';
    expect(indexChange(snapshot)?.price).toBeNull();
  });
});
