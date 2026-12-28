import {chartDirection,confirmedZones,directionFrame,directionHistory,summarizeDirection} from './chart-direction';
import {chartTrendIndicators,closedIndicatorCandles} from './chart-trend-indicators';
import type {WorkspaceCandle} from './trading-workspace';
import {FormingMinute,formingDirection,formingZones} from './chart-forming';

const start=Date.parse('2026-12-23T03:45:00Z');
const bars=(count:number,step=1):WorkspaceCandle[]=>Array.from({length:count},(_,i)=>{
  const open=1000+i*step,close=open+step;
  return {openTimeUtc:new Date(start+i*60000).toISOString(),intervalSeconds:60,open,close,
    high:Math.max(open,close),low:Math.min(open,close),volume:0,isClosed:true};
});
const view=(source:WorkspaceCandle[],minutes=5)=>
  chartDirection(source,minutes,directionHistory(closedIndicatorCandles(source,minutes)));

describe('display-only chart direction',()=>{
  it.each([true,false])('distinguishes price direction from strength (live=%s)',live=>{
    const down={time:600,bias:'Bearish' as const,strength:29};
    const frames=[directionFrame(1,down),directionFrame(5,down),directionFrame(15,{...down,bias:'Sideways'})];
    const previous={...down,time:300,strength:22};
    expect(summarizeDirection(frames,5,previous,900,live)).toMatchObject({
      summary:'Bearish · Short term',side:'Down',strength:29,movement:'Strengthening',live
    });
    expect(summarizeDirection(frames,5,{...previous,bias:'Bullish'},900,live).movement).toBe('New bias');
    expect(summarizeDirection(frames,5,{...previous,time:0},900,live).movement).toBe('');
    expect(summarizeDirection([frames[0],directionFrame(5,null),frames[2]],5,previous,900,live))
      .toMatchObject({summary:'Forming',strength:undefined,movement:''});
  });
  it.each([1,5,15])('updates the partial %im bar, not the closed candles',minutes=>{
    const b=bars(63);
    const originals=structuredClone(b);
    const history=directionHistory(closedIndicatorCandles(b,minutes));
    const minute=new FormingMinute();
    const time=start+63*60000+1000;
    const read=(price:number,at:number)=>formingDirection(b,minute.update(b,{price,time:at})!,minutes,history,at);
    const up=read(1070,time);
    expect(up.read.frames.map(frame=>frame.arrow)).toEqual(['↑','↑','↑']);
    const down=read(920,time+400);
    expect(down.read.frames.map(frame=>frame.arrow)).toEqual(['↓','↓','↓']);
    expect(down.read.phase).toBe('Bearish · Trend');
    expect(down.tail?.bias).toBe('Bearish');
    expect(down.candle).toMatchObject({high:1070,low:920,close:920,isClosed:false});
    expect(down.read.strength).not.toBe(up.read.strength);
    expect(b).toEqual(originals);
    expect(history).toEqual(directionHistory(closedIndicatorCandles(originals,minutes)));
  });
  it('merges a broker candle with observed quotes and isolates new minutes and gaps',()=>{
    const b=bars(61),last=b[60],time=start+60*60000+2000;
    last.isClosed=false;
    const minute=new FormingMinute();
    expect(minute.update(b,{time,price:1088})).toMatchObject({open:1060,high:1088,low:1060});
    expect(minute.update(b,{time:time-1,price:800})).toBeNull();
    expect(minute.update(b,{time:time+1,price:1055})).toMatchObject({open:1060,high:1088,low:1055});
    expect(minute.update(b,{time:time+60000,price:1099})).toBeNull();
    last.isClosed=true;
    expect(minute.update(b,{time:time+1,price:1055})).toBeNull();
    expect(minute.update(b,{time:time+60000,price:1080})).toMatchObject({open:1080,high:1080,low:1080});
    expect(minute.update(b,{time:time+86400000,price:1080})).toBeNull();
    expect(new FormingMinute().update(bars(375),{time:start+375*60000,price:1010})).toBeNull();
  });
  it('only computes complete paths up to the current minute for each timeframe',()=>{
    const b=bars(68).filter((_,i)=>i!==61);
    const time=start+68*60000;
    const current=new FormingMinute().update(b,{time,price:1069})!;
    const read=formingDirection(b,current,15,[],time);
    expect(read.read.frames.map(f=>f.arrow)).toEqual(['↑','—','—']);
    expect(read.candle).toBeNull();
    expect(read.tail).toBeNull();
    expect(read.read.strength).toBeUndefined();
  });
  it('previews a second test and distinguishes touching from crossing without retiring the zone',()=>{
    const b=bars(11,0);
    for(const i of [2,7])b[i].high+=10;
    const prior=b.slice(0,9);
    const marks=chartTrendIndicators(prior).marks;
    const live={...b[9],isClosed:false};
    expect(formingZones(prior,marks,[],live)).toMatchObject([{title:'Resistance',preview:'Forming'}]);
    expect(formingZones(prior,marks,[],{...live,high:1011})).toEqual([]);
    const closed=b.slice(0,10);
    const confirmed=chartTrendIndicators(closed).marks;
    const zones=confirmedZones(closed,confirmed);
    const preview=(close:number)=>formingZones(closed,confirmed,zones,{...b[10],high:1020,close,isClosed:false});
    expect(preview(1010)[0].preview).toBe('Testing');
    expect(preview(1020)[0].preview).toBe('Crossing');
    expect(preview(1000)[0].preview).toBeUndefined();
    expect(zones[0].preview).toBeUndefined();
  });
  it.each([1,5,15])('uses the same closed 1m, 5m and 15m frames on a %im chart',minutes=>{
    const source=bars(60);
    const read=view(source,minutes);
    expect(read.frames.map(f=>f.arrow)).toEqual(['↑','↑','↑']);
    expect(read.strength).toBe(100);
    expect(read.movement).toBe('Steady');
    expect(read.phase).toBe('Bullish · Trend');
    expect(view(bars(60,-1),minutes).phase).toBe('Bearish · Trend');
    expect(view(bars(60,0),minutes)).toMatchObject({phase:'Sideways',strength:0});
  });
  it.each([1,-1])('separates short counter-moves from broader direction (%i)',sign=>{
    const b=bars(60,sign);
    for(let i=57;i<60;i++){
      const open=b[i-1].close,close=open-sign;
      b[i]={...b[i],open,close,high:Math.max(open,close),low:Math.min(open,close)};
    }
    expect(view(b).phase).toBe(sign>0?'Bullish · Pullback':'Bearish · Bounce');
    expect(view(b).movement).toBe('Easing');
  });
  it('does not fill incomplete buckets or carry readings over a gap/session',()=>{
    const source=bars(61);
    source[60].isClosed=false;
    expect(view(source)).toEqual(view(source.slice(0,60)));
    expect(view(source.filter((_,i)=>i!==59)).frames.every(f=>f.current===null)).toBe(true);
    const next={...source[60],openTimeUtc:new Date(start+86400000).toISOString()};
    expect(view([...source,next]).frames.every(f=>!f.current)).toBe(true);
    expect(view([])).toMatchObject({phase:'Forming',strength:undefined});
  });
  it('shows a band only from its second confirmed test until a break or gap',()=>{
    const b=bars(11,0);
    for(const i of [2,7]) {b[i].high+=10;b[i].low-=10;}
    const zones=(candles:WorkspaceCandle[])=>confirmedZones(candles,chartTrendIndicators(candles).marks);
    expect(zones(b.slice(0,9))).toEqual([]);
    const since=start/1000+9*60;
    expect(zones(b.slice(0,10))).toMatchObject([
      {title:'Support',price:990,since},{title:'Resistance',price:1010,since}]);
    expect(zones(b.filter((_,i)=>i!==5))).toEqual([]);
    b[10].high=b[10].close=1020;
    expect(zones(b).map(z=>z.title)).toEqual(['Support']);
    b[10].low=b[10].close=980;
    expect(zones(b).map(z=>z.title)).toEqual(['Resistance']);
  });
});
