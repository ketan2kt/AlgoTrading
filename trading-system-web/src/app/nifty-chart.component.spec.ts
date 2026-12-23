import {TestBed} from '@angular/core/testing';
import {vi} from 'vitest';
import {NiftyChartComponent} from './nifty-chart.component';
import {TradingWorkspaceSnapshot} from './trading-workspace';
import {terminalIndicatorKey} from './chart-indicator-preferences';
import {chartPalette} from './chart-palette';
import {ChartTradeMarkers} from './chart-trade-markers';

const mocks=vi.hoisted(()=>({series:[] as any[],chartOptions:vi.fn(),markers:vi.fn(),removed:vi.fn(),destroy:vi.fn(),paneHeight:vi.fn()}));
// Keep the factory synchronous: Angular's split test bundles can hoist an
// async helper into a shared chunk before that chunk has been initialized.
vi.mock('lightweight-charts',()=>({
  ColorType:{Solid:'solid'},LineStyle:{Dashed:2,Dotted:1},LineType:{WithSteps:1},
  CandlestickSeries:{},HistogramSeries:{},LineSeries:{},
  createChart:(_element:unknown,options:unknown)=>(mocks.chartOptions(options),{
    addSeries:(_type:unknown,options:any,pane=0)=>{
      const series={options,pane,setData:vi.fn(),applyOptions:vi.fn(),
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
    TestBed.configureTestingModule({imports:[NiftyChartComponent]});
  });
  afterEach(()=>{TestBed.resetTestingModule();localStorage.clear();vi.restoreAllMocks();vi.unstubAllGlobals();});
  const snapshot=(market:string,offset=0)=>({
    marketCode:market,instrument:market.toUpperCase(),exchange:market==='sensex'?'BSE':'NSE',
    overlays:[],futuresVolume:[],historicalChartEntries:[
      {tradeId:'closed-trade',entryTimeUtc:'2026-11-19T03:50:01Z',entryPrice:120,contract:'25000CE',side:'CE',exitTimeUtc:'2026-11-19T03:53:00Z',exitPrice:140}],
    candles:Array.from({length:60},(_,i)=>({openTimeUtc:new Date(Date.parse('2026-11-19T03:45:00Z')+i*60000).toISOString(),
      intervalSeconds:60,open:100+offset+i,close:100+offset+i,high:101+offset+i,low:99+offset+i,volume:0,isClosed:true}))
  } as unknown as TradingWorkspaceSnapshot);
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
