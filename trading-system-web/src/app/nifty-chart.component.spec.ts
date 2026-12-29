import {TestBed} from '@angular/core/testing';
import {vi} from 'vitest';
import {NiftyChartComponent} from './nifty-chart.component';
import {TradingWorkspaceSnapshot} from './trading-workspace';
import {terminalIndicatorKey} from './chart-indicator-preferences';
import {chartPalette} from './chart-palette';
import {ChartTradeMarkers} from './chart-trade-markers';
import {marketOptions} from './market-read.component';
import {strategyOptions} from './strategy-panel';
import {provideHttpClient} from '@angular/common/http';
import {HttpTestingController,provideHttpClientTesting} from '@angular/common/http/testing';

const mocks=vi.hoisted(()=>({series:[] as any[],chartOptions:vi.fn(),markers:vi.fn(),removed:vi.fn(),destroy:vi.fn(),paneHeight:vi.fn()}));
// Keep the factory synchronous: Angular's split test bundles can hoist an
// async helper into a shared chunk before that chunk has been initialized.
vi.mock('lightweight-charts',()=>({
  ColorType:{Solid:'solid'},LineStyle:{Dashed:2,Dotted:1},LineType:{WithSteps:1},
  CandlestickSeries:{},HistogramSeries:{},LineSeries:{},
  createChart:(_element:unknown,options:unknown)=>(mocks.chartOptions(options),{
    addSeries:(_type:unknown,options:any,pane=0)=>{
      const series={options,pane,setData:vi.fn(),update:vi.fn(),pop:vi.fn(),applyOptions:vi.fn(),
        attachPrimitive:vi.fn(),detachPrimitive:vi.fn(),
        priceScale:()=>({applyOptions:vi.fn()}),priceToCoordinate:(p:number)=>p%200,createPriceLine:vi.fn(()=>({applyOptions:vi.fn()})),removePriceLine:vi.fn()};
      mocks.series.push(series);return series;
    },
    priceScale:()=>({applyOptions:vi.fn(),width:()=>154}),panes:()=>[{getHeight:()=>500}, {setHeight:mocks.paneHeight}],
    subscribeClick:vi.fn(),subscribeCrosshairMove:vi.fn(),
    timeScale:()=>({setVisibleLogicalRange:vi.fn(),subscribeVisibleLogicalRangeChange:vi.fn()}),removeSeries:mocks.removed,remove:mocks.destroy
  }),
  createSeriesMarkers:(_series:unknown,markers:unknown)=>{mocks.markers(markers);return {setMarkers:mocks.markers};}
}));

describe('shared index chart indicators',()=>{
  beforeEach(()=>{
    mocks.series.length=0;vi.clearAllMocks();localStorage.clear();
    vi.spyOn(ChartTradeMarkers.prototype,'setData');
    TestBed.configureTestingModule({imports:[NiftyChartComponent],providers:[provideHttpClient(),provideHttpClientTesting()]});
  });
  afterEach(()=>{TestBed.resetTestingModule();localStorage.clear();vi.restoreAllMocks();vi.unstubAllGlobals();});
  const snapshot=(market:string,offset=0)=>({
    marketCode:market,instrument:market.toUpperCase(),exchange:market==='sensex'?'BSE':'NSE',
    overlays:[],futuresVolume:[],historicalChartEntries:[
      {tradeId:'closed-trade',entryTimeUtc:'2026-11-19T03:50:01Z',entryPrice:120,contract:'25000CE',side:'CE',exitTimeUtc:'2026-11-19T03:53:00Z',exitPrice:140}],
    candles:Array.from({length:60},(_,i)=>({openTimeUtc:new Date(Date.parse('2026-11-19T03:45:00Z')+i*60000).toISOString(),
      intervalSeconds:60,open:100+offset+i,close:100+offset+i,high:101+offset+i,low:99+offset+i,volume:0,isClosed:true}))
  } as unknown as TradingWorkspaceSnapshot);
  it.each(['nifty','sensex'])('shows a single collapsible %s rail and saves all five options independently',market=>{
    const f=TestBed.createComponent(NiftyChartComponent);
    f.componentRef.setInput('terminal',true);
    f.componentRef.setInput('snapshot',snapshot(market));
    f.componentRef.setInput('desk',{views:new Map(),pulses:new Map()});
    f.detectChanges();
    const el:HTMLElement=f.nativeElement;
    const click=(label:string)=>{
      Array.from(el.querySelectorAll('button')).find(b=>b.textContent.trim()===label)!.click();
      f.detectChanges();
    };
    const sections=()=>el.querySelectorAll('app-strategy-panel section').length;
    expect(sections()).toBe(5);
    const http=TestBed.inject(HttpTestingController);
    const req=http.expectOne('/api/trading-workspace/'+market+'/strategy-board');
    click('Levels');
    expect(req.cancelled).toBe(true);
    expect(el.querySelector('app-market-read')).not.toBeNull();
    click('Strategies');
    const desk=http.expectOne('/api/trading-workspace/'+market+'/strategy-board');
    f.componentRef.setInput('snapshot',snapshot(market==='nifty'?'sensex':'nifty'));
    f.detectChanges();
    expect(desk.cancelled).toBe(true);
    http.expectOne('/api/trading-workspace/'+(market==='nifty'?'sensex':'nifty')+'/strategy-board')
      .flush({sessions:30,asOfUtc:new Date().toISOString(),rows:[{id:'new',trades:3,wins:2,net:14001,drawdown:1000}]});
    f.detectChanges();
    expect(el.textContent).toContain('14,001');
    for(const [i,o] of strategyOptions.entries()){
      click(o.label);
      expect(sections()).toBe(4-i);
      expect(JSON.parse(localStorage.getItem(terminalIndicatorKey)!)[o.key]).toBe(false);
    }
    f.componentRef.setInput('panelOpen',false);
    f.detectChanges();
    expect(el.querySelector('.indicator-legend')).toBeNull();
    expect(el.querySelector('.plot-area')).not.toBeNull();
    http.verify();
  });
  it.each(['nifty','sensex'])('shows %s paper delay separately from available broker estimates',market=>{
    const f=TestBed.createComponent(NiftyChartComponent);
    const view=snapshot(market);
    const date='2026-12-29T04:00:00Z';
    view.overlays=[{entryTimeUtc:date,signalId:'filled',executionInstrument:'25000PE',
      strategy:'test',fillPrice:100} as TradingWorkspaceSnapshot['overlays'][number]];
    f.componentRef.setInput('terminal',true);
    f.componentRef.setInput('snapshot',view);
    f.componentRef.setInput('desk',{views:new Map(),pulses:new Map()});
    f.detectChanges();
    const http=TestBed.inject(HttpTestingController);
    const row={sourceId:'filled',decisionAtUtc:date,paperMs:2001,paperPrice:100,quantity:50};
    http.expectOne('/api/trading-workspace/'+market+'/strategy-board').flush({sessions:1,asOfUtc:date,rows:[]});
    http.expectOne('/api/trading-workspace/'+market+'/entry-quality').flush([
      {...row,broker:'Groww',ask:101,estimatedSlippage:50,available:50},
      {...row,broker:'Upstox',bookStatus:'No fresh book',estimatedSlippage:null}]);
    f.detectChanges();
    const el:HTMLElement=f.nativeElement.querySelector('app-strategy-panel');
    Array.from(el.querySelectorAll('button')).find(b=>b.textContent.includes('Entry quality'))!.click();
    f.detectChanges();
    expect(el.textContent).toContain('Late · 2.001 s');
    expect(el.textContent).toContain('+₹50');
    expect(el.textContent).toContain('Estimate unavailable · No fresh book');
    expect(el.querySelectorAll('section')).toHaveLength(1);
    http.verify();
  });
  it.each(['nifty','sensex'])('persists the seven independent %s panel settings and resets cleanly',market=>{
    const fixture=TestBed.createComponent(NiftyChartComponent);
    fixture.componentRef.setInput('terminal',true);
    fixture.componentRef.setInput('snapshot',snapshot(market));
    fixture.detectChanges();
    const el:HTMLElement=fixture.nativeElement;
    const click=(label:string)=>{
      Array.from(el.querySelectorAll('button')).find(b=>b.textContent.trim()===label)!.click();
      fixture.detectChanges();
    };
    expect(el.querySelectorAll('app-market-read .item')).toHaveLength(5);
    expect(marketOptions).toHaveLength(7);
    for(const option of marketOptions){
      click(option.label);
      expect(JSON.parse(localStorage.getItem(terminalIndicatorKey)!)[option.key]).toBe(false);
    }
    expect(el.querySelector('app-market-read')).toBeNull();
    expect(el.querySelector('.frames')).not.toBeNull();
    click('Clean defaults');
    expect(el.querySelector('app-market-read .tracker')).not.toBeNull();
    expect(el.querySelectorAll('app-market-read .item')).toHaveLength(5);
  });
  it.each(['nifty','sensex'])('toggles each direction feature independently on %s and clears prior readings',market=>{
    const fixture=TestBed.createComponent(NiftyChartComponent);
    const view=snapshot(market);
    fixture.componentRef.setInput('terminal',true);
    fixture.componentRef.setInput('snapshot',view);
    fixture.detectChanges();
    const el:HTMLElement=fixture.nativeElement;
    const toggle=(name:string)=>{
      const button=Array.from(el.querySelectorAll('button')).find(b=>b.textContent.trim()===name)!;
      button.click();fixture.detectChanges();
      expect(button.getAttribute('aria-pressed')).toBe('false');
    };
    expect(el.querySelector('.frames')?.textContent).toContain('15m');
    toggle('1m / 5m / 15m');
    expect(el.querySelector('.frames')).toBeNull();
    expect(el.querySelector('.phase')?.textContent).toContain('Bullish');
    toggle('Market phase');
    expect(el.querySelector('.phase')).toBeNull();
    expect(el.querySelector('.strength')?.textContent).toContain('/100');
    toggle('Trend strength');
    expect(el.querySelector('.direction-row')).toBeNull();
    expect(el.querySelector('.trend-key')).not.toBeNull();
    toggle('Trend history');
    expect(el.querySelector('.trend-key')).toBeNull();
    toggle('Support / resistance');
    expect(JSON.parse(localStorage.getItem(terminalIndicatorKey)!)).toMatchObject({
      direction:false,phase:false,strength:false,zones:false,trendStrip:false,ema:true,adx:true});
    fixture.componentRef.setInput('snapshot',null);fixture.detectChanges();
    expect(el.querySelectorAll('.indicator-legend-row')).toHaveLength(0);
    fixture.destroy();
  });
  it.each(['nifty','sensex'])('projects %s pulses, rolls back stale readings and accepts the actual close',market=>{
    const fixture=TestBed.createComponent(NiftyChartComponent);
    const view=snapshot(market), t=Date.parse('2026-11-19T04:45:02Z');
    const el=fixture.nativeElement as HTMLElement;
    fixture.componentRef.setInput('terminal',true);
    fixture.componentRef.setInput('timeframeMinutes',1);
    fixture.componentRef.setInput('displayNow',t);
    fixture.componentRef.setInput('snapshot',view);
    fixture.detectChanges();
    const series=mocks.series[0], count=series.setData.mock.calls.length;
    const pulse=(price:number,time:number,provider='Groww')=>{
      fixture.componentRef.setInput('displayNow',time);
      fixture.componentRef.setInput('snapshot',{...view,indexQuote:{market,price,provider,
        sourceAtUtc:new Date(time).toISOString(),receivedAtUtc:new Date(time).toISOString()}});
      fixture.detectChanges();
    };
    const state=()=>el.querySelector('.reading-state')?.textContent;
    const arrows=()=>el.querySelector('.frames')?.textContent;
    pulse(200,t);
    expect(state()).toBe('Live');
    expect(arrows()?.match(/↑/g)).toHaveLength(3);
    pulse(60,t+100,'Upstox');
    expect(arrows()?.match(/↓/g)).toHaveLength(3);
    expect(series.update).toHaveBeenLastCalledWith(expect.objectContaining({open:200,high:200,low:60,close:60}));
    expect(series.setData).toHaveBeenCalledTimes(count);
    fixture.componentRef.setInput('displayNow',t+5000);fixture.detectChanges();
    expect(state()).toBe('Closed');
    expect(series.pop).toHaveBeenCalledWith(1);
    pulse(205,t+5050);
    expect(state()).toBe('Live');
    expect(series.update).toHaveBeenLastCalledWith(expect.objectContaining({high:205,low:60}));
    const final={...view,candles:[...view.candles,{...view.candles.at(-1)!,openTimeUtc:'2026-11-19T04:45:00Z',
      open:160,high:180,low:150,close:170}]};
    fixture.componentRef.setInput('snapshot',final);fixture.detectChanges();
    expect(state()).toBe('Closed');
    expect(series.setData.mock.lastCall![0].at(-1).close).toBe(170);
    expect(view.candles).toHaveLength(60);
    fixture.destroy();
  });
  it.each(['nifty','sensex'])('updates %s live price without rebuilding candles; expires and reconnects honestly',market=>{
    const fixture=TestBed.createComponent(NiftyChartComponent),now=Date.parse('2026-11-19T05:00:00Z');
    const view=snapshot(market);fixture.componentRef.setInput('snapshot',view);
    fixture.componentRef.setInput('displayNow',now);fixture.detectChanges();
    const series=mocks.series[0],reads=series.setData.mock.calls.length;
    const value={...view,indexQuote:{market,price:150,provider:'Groww',sourceAtUtc:new Date(now).toISOString(),receivedAtUtc:new Date(now).toISOString()}};
    fixture.componentRef.setInput('snapshot',value);fixture.detectChanges();
    expect(series.setData).toHaveBeenCalledTimes(reads);
    expect(series.createPriceLine).toHaveBeenLastCalledWith(expect.objectContaining({price:150,title:'LIVE'}));
    const live=series.createPriceLine.mock.results.at(-1).value;
    fixture.componentRef.setInput('displayNow',now+5000);fixture.detectChanges();
    expect(series.removePriceLine).toHaveBeenCalledWith(live);
    expect(series.applyOptions).toHaveBeenLastCalledWith({lastValueVisible:false,priceLineVisible:false});
    fixture.componentRef.setInput('snapshot',{...value,indexQuote:{...value.indexQuote,price:160,
      sourceAtUtc:new Date(now+5000).toISOString(),receivedAtUtc:new Date(now+5000).toISOString()}});fixture.detectChanges();
    expect(series.setData).toHaveBeenCalledTimes(reads);
    expect(series.createPriceLine).toHaveBeenLastCalledWith(expect.objectContaining({price:160,title:'LIVE'}));
    const latestLine=series.createPriceLine.mock.results.at(-1).value;
    const newer={...value,isLive:true,isFresh:true,observedAtUtc:new Date(now+5000).toISOString(),lastMarketTimestampUtc:new Date(now+5000).toISOString(),
      candles:view.candles.map((c,i)=>i===view.candles.length-1 ? {...c,isClosed:false} : c)};
    fixture.componentRef.setInput('snapshot',newer);fixture.detectChanges();
    expect(latestLine.applyOptions).toHaveBeenLastCalledWith(expect.objectContaining({price:159,title:'LIVE'}));
    expect(series.applyOptions).toHaveBeenLastCalledWith({lastValueVisible:false,priceLineVisible:false});
    fixture.componentRef.setInput('displayNow',now+10000);fixture.detectChanges();
    expect(series.applyOptions).toHaveBeenLastCalledWith({lastValueVisible:false,priceLineVisible:false});
    expect(view.candles.at(-1)?.close).toBe(159);fixture.destroy();
  });
  it.each(['nifty','sensex'])('renders display-only overlays and the separate DMI pane for %s',market=>{
    const fixture=TestBed.createComponent(NiftyChartComponent);
    fixture.componentRef.setInput('snapshot',snapshot(market));fixture.componentRef.setInput('timeframeMinutes',1);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('ADX 100.0');
    expect(mocks.series.find(s=>s.options.title==='ADX 14').pane).toBe(1);
    expect(mocks.series.find(s=>s.options.title==='CH up (22,3)').setData).toHaveBeenCalled();
    expect(mocks.paneHeight).toHaveBeenCalledWith(90);
    expect(ChartTradeMarkers.prototype.setData).toHaveBeenLastCalledWith([
      expect.objectContaining({kind:'entry',side:'CE',eventPrice:120}),
      expect.objectContaining({kind:'exit',side:'CE',eventPrice:140}),
    ],expect.any(Array));
    const button=[...fixture.nativeElement.querySelectorAll('button')].find((b:any)=>b.textContent==='ADX/DMI') as HTMLButtonElement;
    button.click();fixture.detectChanges();expect(mocks.removed).toHaveBeenCalledTimes(3);
    expect(button.getAttribute('aria-pressed')).toBe('false');
    button.click();fixture.detectChanges();expect(button.getAttribute('aria-pressed')).toBe('true');
    fixture.destroy();expect(mocks.destroy).toHaveBeenCalled();
    expect(mocks.series[0].detachPrimitive).toHaveBeenCalledWith(mocks.series[0].attachPrimitive.mock.calls[0][0]);
  });
  it('clears prior-market values on switching and shows warmup on a larger timeframe',()=>{
    const fixture=TestBed.createComponent(NiftyChartComponent);
    fixture.componentRef.setInput('snapshot',snapshot('nifty'));fixture.componentRef.setInput('timeframeMinutes',1);
    fixture.detectChanges();
    fixture.componentRef.setInput('snapshot',snapshot('sensex',80000));fixture.detectChanges();
    const chandelier=mocks.series.find(s=>s.options.title==='CH up (22,3)');
    const data=chandelier.setData.mock.lastCall![0];
    expect(data.filter((p:any)=>p.value!=null).every((p:any)=>p.value>80000)).toBe(true);
    fixture.componentRef.setInput('timeframeMinutes',5);fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('ADX warming up');
    expect(mocks.series.find(s=>s.options.title==='ADX 14').setData.mock.lastCall![0].every((p:any)=>p.value==null)).toBe(true);
  });
  it.each(['nifty','sensex'])('retains indicators and historical CE/PE entries in the compact %s terminal',market=>{
    vi.stubGlobal('ResizeObserver',class {observe(){} disconnect(){}});
    const fixture=TestBed.createComponent(NiftyChartComponent);
    fixture.componentRef.setInput('terminal',true);
    fixture.componentRef.setInput('snapshot',snapshot(market));
    fixture.componentRef.setInput('timeframeMinutes',1);fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.terminal-chart')).not.toBeNull();
    expect(mocks.chartOptions).toHaveBeenLastCalledWith(expect.objectContaining({
      layout: {background: {type:'solid',color:chartPalette.background},textColor:chartPalette.text},
      grid: {vertLines:{color:chartPalette.grid},horzLines:{color:chartPalette.grid}},
    }));
    expect(mocks.series[0].options.upColor).toBe(chartPalette.up);
    expect(mocks.series[0].options.downColor).toBe(chartPalette.down);
    expect(mocks.series.find(s=>s.options.color==='#54a86d').options.lastValueVisible).toBe(false);
    expect(mocks.series.find(s=>s.options.color==='#54a86d').options.title).toBe('');
    expect(mocks.series.find(s=>s.options.title==='ADX 14').pane).toBe(1);
    expect(ChartTradeMarkers.prototype.setData).toHaveBeenLastCalledWith(expect.arrayContaining([
      expect.objectContaining({kind:'entry',side:'CE'}),expect.objectContaining({kind:'exit',side:'CE'}),
    ]),expect.any(Array));
    fixture.componentRef.setInput('controlsOpen',true);fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.terminal-chart.tools-open')).not.toBeNull();
    expect(fixture.nativeElement.textContent).toContain('Chandelier');
    expect(mocks.series[0].options.lastValueVisible).toBe(true);
    expect(fixture.nativeElement.querySelector('.indicator-legend')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('.axis-captions')).toBeNull();
    const button=(name:string)=>[...fixture.nativeElement.querySelectorAll('button')].find((b:any)=>b.textContent.trim()===name) as HTMLButtonElement;
    expect(button('Chandelier').getAttribute('aria-pressed')).toBe('false');
    expect(button('Structure history').getAttribute('aria-pressed')).toBe('false');
    button('Chandelier').click();fixture.detectChanges();
    expect(button('Chandelier').getAttribute('aria-pressed')).toBe('true');
    expect(JSON.parse(localStorage.getItem(terminalIndicatorKey)!).chandelier).toBe(true);
    button('Structure history').click();fixture.detectChanges();
    expect(button('Structure history').getAttribute('aria-pressed')).toBe('true');
    button('Clean defaults').click();fixture.detectChanges();
    expect(button('Chandelier').getAttribute('aria-pressed')).toBe('false');
    expect(button('Structure history').getAttribute('aria-pressed')).toBe('false');
    expect(ChartTradeMarkers.prototype.setData).toHaveBeenLastCalledWith(expect.arrayContaining([
      expect.objectContaining({kind:'entry',side:'CE'}),expect.objectContaining({kind:'exit',side:'CE'}),
    ]),expect.any(Array));
    fixture.destroy();expect(mocks.destroy).toHaveBeenCalled();
  });
});
