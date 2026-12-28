import type {WorkspaceCandle} from './trading-workspace';
import {istSessionDate} from './chart-candles';
import {closedIndicatorCandles, type StructureMark} from './chart-trend-indicators';

type Bias = 'Bullish' | 'Bearish' | 'Sideways';
export interface DirectionBar {time: number; bias: Bias; strength: number;}
export interface PriceZone {
  title: 'Support' | 'Resistance'; price: number; radius: number; since: number;
  preview?: 'Forming' | 'Testing' | 'Crossing';
}
export const trendColors = {Bullish:'#08794b', Bearish:'#ba3547', Sideways:'#798985'};
export const zoneColor = (zone: PriceZone) => zone.title === 'Support' ? trendColors.Bullish : trendColors.Bearish;

const stamp = (bar: WorkspaceCandle) => Date.parse(bar.openTimeUtc) / 1000;
function contiguous(previous: WorkspaceCandle, bar: WorkspaceCandle): boolean {
  return stamp(previous) + previous.intervalSeconds === stamp(bar) &&
    istSessionDate(previous.openTimeUtc) === istSessionDate(bar.openTimeUtc);
}

// Three candles. Net displacement / total distance covered by their
// ranges (including opening gaps within the window). Not a win probability.
export function directionHistory(bars: WorkspaceCandle[]): DirectionBar[] {
  const history: DirectionBar[] = [];
  for (let i=2; i<bars.length; i++) {
    const first=bars[i-2], middle=bars[i-1], last=bars[i];
    if (!contiguous(first,middle) || !contiguous(middle,last)) continue;
    const span = (bar: WorkspaceCandle, from: number) => Math.max(bar.high,from)-Math.min(bar.low,from);
    const distance=first.high-first.low + span(middle,first.close) + span(last,middle.close);
    const move=last.close-first.open;
    const strength=distance ? Math.round(100*Math.abs(move)/distance) : 0;
    const bias=strength<20 ? 'Sideways' : move>0 ? 'Bullish' : 'Bearish';
    history.push({time:stamp(last), bias, strength});
  }
  return history;
}

function phaseOf(short?: Bias, medium?: Bias, long?: Bias): string {
  if (!medium) return 'Forming';
  if (long && long!=='Sideways' && medium!==long && medium!=='Sideways') return 'Mixed';
  if (medium==='Sideways') return long && long!=='Sideways' ? long+' · Pause' : 'Sideways';
  if (short && short!==medium && short!=='Sideways')
    return medium==='Bullish' ? 'Bullish · Pullback' : 'Bearish · Bounce';
  return short===medium && long===medium ? medium+' · Trend' : medium;
}

export function directionFrame(width:number, current:DirectionBar|null) {
  const bias=current?.bias;
  const arrow=!bias ? '—' : bias==='Bullish' ? '↑' : bias==='Bearish' ? '↓' : '→';
  return {width, current, arrow, color:bias ? trendColors[bias] : undefined};
}

export function summarizeDirection(frames:ReturnType<typeof directionFrame>[], minutes:number,
    prior:DirectionBar|undefined, asOf:number, live:boolean) {
  const phase=phaseOf(frames[0].current?.bias,frames[1].current?.bias,frames[2].current?.bias);
  const selected=frames.find(f=>f.width===minutes)?.current;
  const change=selected && prior && selected.time-prior.time===minutes*60 ? selected.strength-prior.strength : null;
  const shortOnly=frames[2].current?.bias==='Sideways' && frames[0].current?.bias===frames[1].current?.bias &&
    (phase==='Bullish' || phase==='Bearish');
  const summary=shortOnly ? phase+' · Short term' : phase;
  // Strength is unsigned. Never show an upward price arrow when a selloff accelerates.
  const side=selected?.bias==='Bearish' ? 'Down' : selected?.bias==='Bullish' ? 'Up' : 'Flat';
  const flipped=prior && selected && prior.bias!==selected.bias;
  const movement=change===null ? '' : flipped ? 'New bias' :
    change>3 ? 'Strengthening' : change< -3 ? 'Easing' : 'Steady';
  return {frames,phase,summary,side,strength:selected?.strength,movement,asOf,live};
}

export function chartDirection(source: WorkspaceCandle[], minutes: number, history: DirectionBar[]) {
  const last=source.at(-1);
  const end=last ? stamp(last)+(last.isClosed ? last.intervalSeconds : 0) : 0;
  const frames=[1,5,15].map(width=>{
    const seconds=width*60;
    const cutoff=Math.floor(end/seconds)*seconds;
    const point=width===minutes ? history.at(-1) : directionHistory(closedIndicatorCandles(
      source.slice(-4*width),width)).at(-1);
    // Don't fall back to an older bucket when the latest completed one has a gap.
    const current=last && point && point.time+seconds===cutoff &&
      istSessionDate(new Date(point.time*1000).toISOString())===istSessionDate(last.openTimeUtc) ? point : null;
    return directionFrame(width,current);
  });
  return summarizeDirection(frames,minutes,history.at(-2),end,false);
}

// Use the chart's own two-left/two-right swing confirmations. A band starts
// on the second confirmation (not back at the original pivot). A close
// through the far edge retires the band and its earlier tests.
export function confirmedZones(bars: WorkspaceCandle[], marks: StructureMark[]): PriceZone[] {
  if (bars.length<8) return [];
  let start=bars.length-1;
  while (start>0 && contiguous(bars[start-1],bars[start])) start--;
  const pivots=new Map<string,StructureMark[]>();
  for (const mark of marks) {
    if (mark.text.startsWith('Break')) continue;
    pivots.set(mark.openTimeUtc,[...(pivots.get(mark.openTimeUtc)??[]),mark]);
  }
  const zones: PriceZone[]=[];
  for (const above of [false,true]) {
    let tests:number[]=[];
    let zone:PriceZone|undefined;
    const broken=(close:number,price:number,radius:number)=>above ? close>price+radius : close<price-radius;
    for(let i=start+4;i<bars.length;i++){
      const bar=bars[i];
      if(zone && broken(bar.close,zone.price,zone.radius)) zone=undefined;
      tests=tests.filter(value=>!broken(bar.close,value,0));
      if(!pivots.get(bar.openTimeUtc)?.some(mark=>mark.above===above))continue;
      const price=above ? bars[i-2].high : bars[i-2].low;
      const ranges=bars.slice(Math.max(i-13,start),i+1);
      const radius=ranges.reduce((sum,c)=>sum+c.high-c.low,0)/ranges.length*.25;
      const previous=tests.find(value=>Math.abs(value-price)<=radius);
      if(previous!=null && radius>0) {
        zone={title:above?'Resistance':'Support',price:(previous+price)/2,radius,since:stamp(bar)};
      }
      tests.unshift(price);
    }
    if(zone)zones.push(zone);
  }
  return zones;
}
