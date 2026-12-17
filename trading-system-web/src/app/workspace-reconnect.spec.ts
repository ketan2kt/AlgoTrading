import {TestBed} from '@angular/core/testing';
import {provideHttpClient} from '@angular/common/http';
import {HttpTestingController,provideHttpClientTesting} from '@angular/common/http/testing';
import {TradingWorkspaceService} from './trading-workspace.service';

const mock=vi.hoisted(()=>({hubs:[] as any[]}));
vi.mock('@microsoft/signalr',()=>({
  HubConnectionState:{Disconnected:'Disconnected',Connected:'Connected',Reconnecting:'Reconnecting'},
  HubConnectionBuilder:class {
    withUrl(){return this;}withAutomaticReconnect(){return this;}
    build(){
      const hub:any={state:'Disconnected',handlers:{},fail:false,
        on:vi.fn((name:string,fn:any)=>hub.handlers[name]=fn),
        onreconnecting:(fn:any)=>hub.reconnecting=fn,onreconnected:(fn:any)=>hub.reconnected=fn,onclose:(fn:any)=>hub.closed=fn,
        start:vi.fn(async()=>{if(hub.fail)throw Error('offline');hub.state='Connected';}),
        invoke:vi.fn(async()=>{}),stop:vi.fn(async()=>{hub.state='Disconnected';hub.closed();})};
      mock.hubs.push(hub);return hub;
    }
  }
}));

describe('workspace connection recovery',()=>{
  beforeEach(()=>{vi.useFakeTimers();mock.hubs.length=0;TestBed.configureTestingModule({providers:[provideHttpClient(),provideHttpClientTesting()]});});
  afterEach(()=>{TestBed.resetTestingModule();vi.useRealTimers();});
  it.each(['nifty','sensex'])('recovers %s polling independently of a stalled connection or the other index',async market=>{
    const service=TestBed.inject(TradingWorkspaceService), http=TestBed.inject(HttpTestingController);
    const other=market==='nifty'?'sensex':'nifty', received=vi.fn(), failed=vi.fn();
    const path='/api/trading-workspace/'+market+'/valuation';
    service.getValuation(market).subscribe({error:failed});
    const slow=http.expectOne(path);
    service.getValuation(other).subscribe(received);
    http.expectOne('/api/trading-workspace/'+other+'/valuation').flush({market:other});
    expect(received).toHaveBeenCalledWith({market:other});
    await vi.advanceTimersByTimeAsync(2500);
    expect(slow.cancelled).toBe(true);
    expect(failed).toHaveBeenCalledOnce();
    service.getValuation(market).subscribe(received);
    http.expectOne(path).flush({market});
    expect(received).toHaveBeenCalledWith({market});
    http.verify();
  });
  it('sends no HTTP or hub requests for a retired workspace, including stale retries', async()=>{
    const service=TestBed.inject(TradingWorkspaceService);
    const http=TestBed.inject(HttpTestingController);
    for (const market of ['bank-nifty', 'BANKNIFTY', 'nifty/../bank-nifty']) {
      service.getMarket(market).subscribe();
      service.getMarket(market, true).subscribe();
      service.getValuation(market).subscribe();
      service.getValuation(market).subscribe();
      await service.connect(market);
    }
    await vi.advanceTimersByTimeAsync(5000);
    expect(mock.hubs).toHaveLength(0);
    http.verify();
    for (const market of ['nifty','sensex']) {
      service.getMarket(market).subscribe();
      service.getValuation(market).subscribe();
      http.expectOne('/api/trading-workspace/'+market+'?candleCount=750').flush({});
      http.expectOne('/api/trading-workspace/'+market+'/valuation').flush({});
    }
    http.verify();
  });
  it('retries initial connection failure, rejoins both and stops retrying at logout',async()=>{
    const service=TestBed.inject(TradingWorkspaceService);
    const connecting=service.connect('nifty');const hub=mock.hubs[0];
    // Fail group joining on the initial established connection too.
    hub.invoke.mockRejectedValueOnce(Error('join failed'));
    await expect(connecting).rejects.toThrow('join failed');
    await vi.advanceTimersByTimeAsync(2000);
    expect(hub.invoke.mock.calls.slice(-2).map((c:any)=>c[1]).sort()).toEqual(['nifty','sensex']);
    hub.state='Disconnected';hub.fail=true;hub.closed();
    await vi.advanceTimersByTimeAsync(2000);
    expect(hub.start).toHaveBeenCalledTimes(2);
    hub.fail=false;await vi.advanceTimersByTimeAsync(2000);
    expect(hub.start).toHaveBeenCalledTimes(3);
    await service.disconnect();const attempts=hub.start.mock.calls.length;
    await vi.advanceTimersByTimeAsync(10000);expect(hub.start).toHaveBeenCalledTimes(attempts);
  });
  it('rejoins groups on reconnect without parallel starts and routes independent index/valuation events',async()=>{
    const service=TestBed.inject(TradingWorkspaceService);
    await Promise.all([service.connect('nifty'),service.connect('sensex')]);
    const hub=mock.hubs[0];expect(hub.start).toHaveBeenCalledTimes(1);expect(hub.invoke).toHaveBeenCalledTimes(2);
    hub.state='Reconnecting';hub.reconnecting();await service.connect('nifty');
    expect(hub.invoke).toHaveBeenCalledTimes(2);
    hub.state='Connected';await hub.reconnected();expect(hub.invoke).toHaveBeenCalledTimes(4);
    expect(hub.invoke.mock.calls.map((c:any)=>c[1])).toEqual(['nifty','sensex','nifty','sensex']);
    const snapshots:any[]=[];service.updates$().subscribe(s=>snapshots.push(s));
    const quotes:any[]=[],values:any[]=[];service.indexQuotes$().subscribe(q=>quotes.push(q));service.valuations$().subscribe(v=>values.push(v));
    hub.handlers.marketWorkspaceUpdated('bank-nifty',{exchange:'NSE'});
    hub.handlers.marketIndexQuoteUpdated({market:'bank-nifty',price:100});
    hub.handlers.marketValuationUpdated({market:'bank-nifty',positions:[]});
    expect(snapshots).toHaveLength(0);
    for(const market of ['nifty','sensex']){
      hub.handlers.marketIndexQuoteUpdated({market,price:100});hub.handlers.marketValuationUpdated({market,positions:[]});
    }
    expect(quotes.map(q=>q.market)).toEqual(['nifty','sensex']);
    expect(values).toHaveLength(2);await service.disconnect();
    await hub.reconnected();
    expect(mock.hubs).toHaveLength(1);
  });
});
