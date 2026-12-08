import {TestBed} from '@angular/core/testing';
import {provideHttpClient} from '@angular/common/http';
import {provideHttpClientTesting} from '@angular/common/http/testing';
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
  it('retries initial connection failure, rejoins all three and stops retrying at logout',async()=>{
    const service=TestBed.inject(TradingWorkspaceService);
    const connecting=service.connect('nifty');const hub=mock.hubs[0];
    // Fail group joining on the initial established connection too.
    hub.invoke.mockRejectedValueOnce(Error('join failed'));
    await expect(connecting).rejects.toThrow('join failed');
    await vi.advanceTimersByTimeAsync(2000);
    expect(hub.invoke.mock.calls.slice(-3).map((c:any)=>c[1]).sort()).toEqual(['bank-nifty','nifty','sensex']);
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
    await Promise.all([service.connect('nifty'),service.connect('sensex'),service.connect('bank-nifty')]);
    const hub=mock.hubs[0];expect(hub.start).toHaveBeenCalledTimes(1);expect(hub.invoke).toHaveBeenCalledTimes(3);
    hub.state='Reconnecting';hub.reconnecting();await service.connect('nifty');
    expect(hub.invoke).toHaveBeenCalledTimes(3);
    hub.state='Connected';await hub.reconnected();expect(hub.invoke).toHaveBeenCalledTimes(6);
    const quotes:any[]=[],values:any[]=[];service.indexQuotes$().subscribe(q=>quotes.push(q));service.valuations$().subscribe(v=>values.push(v));
    for(const market of ['nifty','sensex','bank-nifty']){
      hub.handlers.marketIndexQuoteUpdated({market,price:100});hub.handlers.marketValuationUpdated({market,positions:[]});
    }
    expect(quotes.map(q=>q.market)).toEqual(['nifty','sensex','bank-nifty']);
    expect(values).toHaveLength(3);await service.disconnect();
  });
});
