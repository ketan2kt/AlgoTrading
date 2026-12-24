import type {WorkspaceCandle} from './trading-workspace';
import {aggregateCandles,istSessionDate} from './chart-candles';
import {chartTrendIndicators,closedIndicatorCandles,type StructureMark} from './chart-trend-indicators';
import {confirmedZones,directionFrame,directionHistory,summarizeDirection,type DirectionBar,type PriceZone} from './chart-direction';

export interface FormingQuote {time:number; price:number;}
const minute=60_000;
const timeOf=(bar:WorkspaceCandle)=>Date.parse(bar.openTimeUtc);

// Keep intraminute extremes from the fast quote stream until the authoritative
// minute arrives. Never write to workspace candles or convert a tick into a close.
export class FormingMinute {
  private value?:WorkspaceCandle;
  private lastTime=0;

  update(source:WorkspaceCandle[],quote:FormingQuote): WorkspaceCandle|null {
    const {time,price}=quote;
    const start=Math.floor(time/minute)*minute;
    const last=source.at(-1);
    const localMinute=(start/minute+330)%1440;
    if(!last || last.intervalSeconds!==60 || !Number.isFinite(price+time) || price<=0 ||
       time<this.lastTime || localMinute<555 || localMinute>=930) return null;
    const openTimeUtc=new Date(start).toISOString();
    if(istSessionDate(last.openTimeUtc)!==istSessionDate(openTimeUtc))return null;
    const partial=!last.isClosed && timeOf(last)===start ? last : null;
    if(!partial && (!last.isClosed || timeOf(last)+minute!==start))return null;
    if(partial && (![partial.open,partial.high,partial.low,partial.close].every(Number.isFinite) ||
        partial.low<=0 || partial.low>Math.min(partial.open,partial.close) ||
        partial.high<Math.max(partial.open,partial.close)))return null;
    const prior=this.value?.openTimeUtc===openTimeUtc ? this.value : null;
    this.lastTime=time;
    this.value={openTimeUtc,intervalSeconds:60,isClosed:false,volume:partial?.volume??0,
      open:partial?.open??prior?.open??price,close:price,
      high:Math.max(price,partial?.high??price,prior?.high??price),
      low:Math.min(price,partial?.low??price,prior?.low??price)};
    return this.value;
  }
}

// Only the current bucket may be partial. Its preceding minutes must all be
// verified closes. A gap in one timeframe must not poison the other frames.
export function formingDirection(source:WorkspaceCandle[], current:WorkspaceCandle, minutes:number,
    history:DirectionBar[], timestamp:number) {
  const now=timeOf(current);
  const closed=closedIndicatorCandles(source.slice(-46),1).filter(bar=>timeOf(bar)<now);
  let candle: WorkspaceCandle|null=null;
  const frames=[1,5,15].map(width=>{
    const duration=width*minute;
    const bucket=Math.floor(now/duration)*duration;
    const previous=closed.filter(b=>timeOf(b)>=bucket);
    const complete=previous.length===(now-bucket)/minute &&
      previous.every((bar,i)=>timeOf(bar)===bucket+i*minute);
    if(!complete)return directionFrame(width,null);
    const partial=aggregateCandles([...previous,current],width)[0];
    if(width===minutes)candle=partial;
    const before=closed.filter(bar=>timeOf(bar)>=bucket-2*duration && timeOf(bar)<bucket);
    const point=before.length===2*width
      ? directionHistory([...aggregateCandles(before,width),partial]).at(-1) : null;
    return directionFrame(width,point??null);
  });
  return {read:summarizeDirection(frames,minutes,history.at(-1),timestamp/1000,true),
    candle:candle as WorkspaceCandle|null,tail:frames.find(f=>f.width===minutes)?.current??null};
}

// A provisional second test may disappear before close. A crossing is shown
// against the confirmed band, not treated as a permanent break.
export function formingZones(closed:WorkspaceCandle[],marks:StructureMark[],confirmed:PriceZone[],bar:WorkspaceCandle):PriceZone[] {
  const sample=[...closed.slice(-4),bar];
  const newMarks=chartTrendIndicators(sample).marks.filter(m=>m.openTimeUtc===bar.openTimeUtc);
  const candidates=newMarks.length
    ? confirmedZones([...closed,bar],[...marks,...newMarks]).filter(z=>z.since===timeOf(bar)/1000) : [];
  const result:PriceZone[]=candidates.map(zone=>({...zone,preview:'Forming'}));
  for(const zone of confirmed){
    if(result.some(z=>z.title===zone.title))continue;
    const offset=bar.close-zone.price;
    const through=zone.title==='Support' ? -offset : offset;
    result.push(through>zone.radius ? {...zone,preview:'Crossing'} :
      Math.abs(offset)<=zone.radius ? {...zone,preview:'Testing'} : zone);
  }
  return result;
}
