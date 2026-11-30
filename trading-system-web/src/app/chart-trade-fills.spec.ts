import {chartTradeFills} from './chart-entry-fills';
import {WorkspaceCandle,WorkspaceChartEntry,WorkspaceTradeOverlay} from './trading-workspace';

const start=Date.parse('2026-11-19T04:00:00Z');
const bar=(minute:number,intervalSeconds=60):WorkspaceCandle=>({openTimeUtc:new Date(start+minute*60000).toISOString(),intervalSeconds,open:100,high:102,low:98,close:101,volume:1,isClosed:true});
const receipt:WorkspaceChartEntry={tradeId:'t',contract:'25000CE',side:'CE',entryTimeUtc:new Date(start+1000).toISOString(),entryPrice:120,exitTimeUtc:new Date(start+120000).toISOString(),exitPrice:140};

describe('persisted chart entry and final exit events',()=>{
  it.each([1,5,15])('maps entry and exit independently to %s-minute candles',minutes=>{
    const result=chartTradeFills([],Array.from({length:4},(_,i)=>bar(i*minutes,minutes*60)),[receipt]);
    expect(result.map(f=>[f.kind,f.eventPrice,f.time])).toEqual([
      ['entry',120,start/1000],['exit',140,(start+Math.floor(2/minutes)*minutes*60000)/1000],
    ]);
  });
  it('keeps an exit in view when its entry is outside the visible history',()=>{
    expect(chartTradeFills([],[bar(2)],[receipt]).map(f=>f.kind)).toEqual(['exit']);
  });
  it('does not shift events in missing candles into neighbouring candles',()=>{
    expect(chartTradeFills([],[bar(0),bar(3)],[receipt]).map(f=>f.kind)).toEqual(['entry']);
  });
  it('deduplicates history and current overlays and ignores an active partial exit',()=>{
    const trade={signalId:'t',executionInstrument:'25000PE',fillPrice:121,entryTimeUtc:receipt.entryTimeUtc,
      exitTimeUtc:receipt.exitTimeUtc,exitPrice:130,lifecycleStatus:'Active'} as WorkspaceTradeOverlay;
    const bars=[bar(0),bar(1),bar(2)];
    expect(chartTradeFills([trade],bars,[receipt]).map(f=>[f.kind,f.side,f.eventPrice])).toEqual([['entry','PE',121]]);
    expect(chartTradeFills([{...trade,lifecycleStatus:'Closed'}],bars,[receipt]).map(f=>[f.kind,f.side,f.eventPrice]))
      .toEqual([['entry','PE',121],['exit','PE',130]]);
  });
  it.each([
    {exitTimeUtc:null},{exitTimeUtc:'bad'},{exitTimeUtc:new Date(start-1).toISOString()},
    {exitPrice:null},{exitPrice:0},{exitPrice:NaN},
  ])('rejects incomplete or invalid final exits: %j',change=>{
    expect(chartTradeFills([],[bar(0),bar(2)],[{...receipt,...change}]).map(f=>f.kind)).toEqual(['entry']);
  });
  it('ignores unfilled entries and preserves old entry-only receipts',()=>{
    expect(chartTradeFills([],[bar(0)],[{...receipt,entryPrice:0}])).toEqual([]);
    const {exitTimeUtc,exitPrice,...old}=receipt;
    expect(chartTradeFills([],[bar(0),bar(2)],[old]).map(f=>f.kind)).toEqual(['entry']);
  });
});
