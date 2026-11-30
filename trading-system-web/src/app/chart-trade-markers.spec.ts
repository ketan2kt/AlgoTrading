import {vi} from 'vitest';
import {ChartTradeMarkers} from './chart-trade-markers';
import {chartTradeFills} from './chart-entry-fills';
import type {WorkspaceCandle} from './trading-workspace';
import type {SeriesAttachedParameter,Time} from 'lightweight-charts';

describe('bold pulsing chart trade markers',()=>{
  const bar:WorkspaceCandle={openTimeUtc:'2026-11-19T04:00:00Z',intervalSeconds:300,open:100,high:110,low:90,close:101,volume:1,isClosed:true};
  const fills=chartTradeFills([], [bar], (['CE','PE'] as const).map(side=>({tradeId:side,contract:`25000${side}`,side,
    entryTimeUtc:'2026-11-19T04:00:01Z',entryPrice:120,exitTimeUtc:'2026-11-19T04:02:00Z',exitPrice:140})));
  let primitive:ChartTradeMarkers;
  let update:ReturnType<typeof vi.fn>;
  let motion:{matches:boolean;addEventListener:ReturnType<typeof vi.fn>;removeEventListener:ReturnType<typeof vi.fn>};
  let hidden:boolean;
  beforeEach(()=>{
    vi.useFakeTimers();hidden=false;
    vi.spyOn(document,'hidden','get').mockImplementation(()=>hidden);
    motion={matches:false,addEventListener:vi.fn(),removeEventListener:vi.fn()};
    vi.stubGlobal('matchMedia',vi.fn(()=>motion));
    update=vi.fn();primitive=new ChartTradeMarkers();
    primitive.attached({requestUpdate:update,chart:{timeScale:()=>({timeToCoordinate:()=>100})},
      series:{priceToCoordinate:(price:number)=>300-price}} as unknown as SeriesAttachedParameter<Time>);
    primitive.setData(fills,[bar]);
  });
  afterEach(()=>{primitive.detached();vi.useRealTimers();vi.restoreAllMocks();vi.unstubAllGlobals();});
  function draw(){
    const ctx={save:vi.fn(),restore:vi.fn(),beginPath:vi.fn(),rect:vi.fn(),clip:vi.fn(),moveTo:vi.fn(),lineTo:vi.fn(),stroke:vi.fn(),fill:vi.fn(),closePath:vi.fn(),roundRect:vi.fn(),
      fillText:vi.fn(),measureText:(text:string)=>({width:text.length*7}),font:'',globalAlpha:1};
    primitive.paneViews()[0].renderer()!.draw({useMediaCoordinateSpace:(action:Function)=>action({context:ctx,mediaSize:{width:500,height:400}})} as any);
    return ctx;
  }
  it('draws bold CE/PE and final exits with separate, non-overlapping labels',()=>{
    const ctx=draw();
    expect(ctx.font).toContain('800 12px');
    expect(ctx.fillText.mock.calls.map(c=>c[0])).toEqual(['CE','PE','CE EXIT','PE EXIT']);
    expect(new Set(ctx.fillText.mock.calls.map(c=>c[2])).size).toBe(4);
    expect(primitive.paneViews()[0].zOrder!()).toBe('top');
  });
  it('pulses without disappearing and uses only one timer across data refreshes',()=>{
    expect(draw().globalAlpha).toBe(1);
    for(let i=0;i<5;i++)primitive.setData(fills,[bar]);
    expect(vi.getTimerCount()).toBe(1);
    update.mockClear();vi.advanceTimersByTime(800);
    expect(update).toHaveBeenCalledTimes(1);expect(draw().globalAlpha).toBe(.45);
    vi.advanceTimersByTime(800);expect(draw().globalAlpha).toBe(1);
  });
  it('pauses in hidden tabs, resumes on visibility, and disposes on chart removal',()=>{
    hidden=true;document.dispatchEvent(new Event('visibilitychange'));
    expect(vi.getTimerCount()).toBe(0);
    hidden=false;document.dispatchEvent(new Event('visibilitychange'));
    expect(vi.getTimerCount()).toBe(1);
    primitive.detached();update.mockClear();vi.advanceTimersByTime(5000);
    expect(update).not.toHaveBeenCalled();expect(motion.removeEventListener).toHaveBeenCalled();
  });
  it('honours reduced motion and removes timers when there are no trades',()=>{
    motion.matches=true;motion.addEventListener.mock.calls[0][1]();
    expect(vi.getTimerCount()).toBe(0);expect(draw().globalAlpha).toBe(1);
    motion.matches=false;motion.addEventListener.mock.calls[0][1]();
    expect(vi.getTimerCount()).toBe(1);
    primitive.setData([],[]);expect(vi.getTimerCount()).toBe(0);expect(draw().fillText).not.toHaveBeenCalled();
  });
});
