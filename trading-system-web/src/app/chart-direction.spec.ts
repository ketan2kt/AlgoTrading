import {chartDirection,confirmedZones,directionHistory} from './chart-direction';
import {chartTrendIndicators,closedIndicatorCandles} from './chart-trend-indicators';
import type {WorkspaceCandle} from './trading-workspace';

const start=Date.parse('2026-12-23T03:45:00Z');
const bars=(count:number,step=1):WorkspaceCandle[]=>Array.from({length:count},(_,i)=>{
  const open=1000+i*step,close=open+step;
  return {openTimeUtc:new Date(start+i*60000).toISOString(),intervalSeconds:60,open,close,
    high:Math.max(open,close),low:Math.min(open,close),volume:0,isClosed:true};
});
const view=(source:WorkspaceCandle[],minutes=5)=>
  chartDirection(source,minutes,directionHistory(closedIndicatorCandles(source,minutes)));

describe('display-only chart direction',()=>{
  it.each([1,5,15])('uses the same closed 1m, 5m and 15m frames on a %im chart',minutes=>{
    const source=bars(60);
    const read=view(source,minutes);
    expect(read.frames.map(f=>f.arrow)).toEqual(['↑','↑','↑']);
    expect(read.strength).toBe(100);
    expect(read.movement).toBe('→ Stable');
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
    expect(view(b).movement).toBe('↘ Easing');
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
