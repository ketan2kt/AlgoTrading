import {istSessionDate} from './chart-candles';
import {directionHistory} from './chart-direction';
import {FormingMinute, formingDirection} from './chart-forming';
import {closedIndicatorCandles} from './chart-trend-indicators';
import {indexChange} from './index-change';
import {deskMarkets, isDeskMarket} from './desk-portfolio';
import type {TradingWorkspaceSnapshot, WorkspaceTradeOverlay} from './trading-workspace';
import {indexQuoteFresh, quoteFresh, type WorkspacePremiumPair, type WorkspaceValuationSnapshot} from './workspace-valuation';

type Tone='up'|'down'|'caution'|'neutral';
const reading=(text:string, detail:string, tone:Tone='neutral')=>({text,detail,tone});
const missing=(detail:string)=>reading('—',detail);
const ist=new Intl.DateTimeFormat('en-IN',{timeZone:'Asia/Kolkata',hour:'2-digit',minute:'2-digit',hourCycle:'h23'});
const signed=(value:number)=>(value>0?'+':'')+value.toFixed(2);
const recent=(at:number,now:number,ms=4000)=>at<=now+2000 && now-at<=ms;

// No policy inputs. Keep a short, synchronized window per index, including
// while the other tab is visible. A remap or silence starts a new window.
export class PremiumWindow {
  private samples:WorkspacePremiumPair[]=[];
  observe(value:WorkspaceValuationSnapshot){
    const pair=value.premiumPair;
    if(!pair)return;
    const at=Date.parse(pair.newestSourceUtc),oldest=Date.parse(pair.oldestSourceUtc);
    if(![pair.call,pair.put,pair.spot,pair.strike].every(v=>Number.isFinite(v)&&v>0) ||
        !Number.isFinite(at+oldest) || oldest>at || at-oldest>2000 || at>Date.parse(value.observedAtUtc) ||
        pair.expiry<=istSessionDate(pair.newestSourceUtc))return;
    const last=this.samples.at(-1);
    if(last){
      const gap=at-Date.parse(last.newestSourceUtc);
      if(gap<0)return;
      if(pair.strike!==last.strike||pair.expiry!==last.expiry||gap>4000)this.samples=[];
      else if(!gap)this.samples.pop();
    }
    this.samples.push(pair);
    while(this.samples.length>32||at-Date.parse(this.samples[0].newestSourceUtc)>19000)this.samples.shift();
  }
  read(now:number){
    const pair=this.samples.at(-1);
    if(!pair||!recent(Date.parse(pair.oldestSourceUtc),now))
      return missing('Waiting for fresh index, CE and PE prices at one strike and expiry.');
    const first=this.samples[0], seconds=Math.round((Date.parse(pair.newestSourceUtc)-Date.parse(first.newestSourceUtc))/1000);
    const contract=pair.strike+' · '+pair.expiry;
    if(seconds<15)return reading('Sampling',contract+' · collecting 15 seconds of matching prices.');
    const spot=pair.spot-first.spot, ce=pair.call-first.call, pe=pair.put-first.put;
    const detail=contract+' · '+seconds+'s · Index '+signed(spot)+' · CE '+signed(ce)+' · PE '+signed(pe);
    if(!spot)return reading('Index flat',detail);
    const side=spot>0?'CE':'PE', expected=spot>0?ce:pe, opposite=spot>0?pe:ce;
    if(expected<=0)return reading(side+' lagging',detail,'caution');
    if(opposite>=0)return reading('Mixed',detail,'caution');
    return reading(side+' confirms',detail,spot>0?'up':'down');
  }
}

type Context=NonNullable<ReturnType<typeof context>>;
function context(view:TradingWorkspaceSnapshot, now:number, forming:FormingMinute) {
  if(!view.candles?.length)return null;
  const quote=view.indexQuote;
  const stamp=view.chartDisplay?.timestampUtc??view.lastMarketTimestampUtc;
  const source=view.candles.slice(-55);
  const direct=quote && quote.market===view.marketCode && indexQuoteFresh(quote,now) &&
    !(stamp&&Date.parse(stamp)>Date.parse(quote.sourceAtUtc));
  const fallback=direct?null:indexChange({...view,candles:source},now);
  const price=direct?quote.price:fallback?.fresh?fallback.price:null;
  const time=Date.parse((direct?quote.sourceAtUtc:fallback?.timestampUtc)??'');
  if(!price || !recent(time,now) || Math.floor(time/60000)!==Math.floor(now/60000))return null;
  const minute=forming.update(source,{time,price});
  if(!minute)return null;
  const closed=closedIndicatorCandles(source,5);
  const history=directionHistory(closed);
  const {read,candle,tail}=formingDirection(source,minute,5,history,time);
  if(!candle||!tail)return null;
  const contiguous=closed.filter((b,i)=>Date.parse(b.openTimeUtc)===tail.time*1000-(closed.length-i)*300000 &&
    istSessionDate(b.openTimeUtc)===istSessionDate(candle.openTimeUtc));
  const bars=contiguous.slice(-3);
  const short=read.frames[0].current?.bias, long=read.frames[2].current?.bias;
  let streak=1;
  for(let j=history.length-1;j>=0;j--){
    if(history[j].time!==tail.time-streak*300 || history[j].bias!==tail.bias)break;
    streak++;
  }
  return {price,time,short,long,tail,streak,prior:history.at(-1),candle,bars};
}

function trend(c:Context){
  const {tail,prior,streak}=c;
  if(tail.bias==='Sideways')return reading('Sideways','No sustained five-minute direction.');
  const fading=prior?.time===tail.time-300 && prior.bias===tail.bias && prior.strength>tail.strength+3;
  const detail=tail.bias+' · '+(streak>6?'6+':streak)+' consecutive 5m readings, including the forming candle.';
  return reading(streak>=3&&fading?'Fading':streak>=4?'Mature':streak===1?'Starting':'Developing',
    detail,streak>=3&&fading?'caution':tail.bias==='Bullish'?'up':'down');
}

function pullback(c:Context){
  const {long,tail,short,bars,price,candle}=c;
  const prior=c.prior?.time===tail.time-300?c.prior.bias:null;
  const base=prior&&prior!=='Sideways'?prior:long;
  if(!base||base==='Sideways'||!short)return missing('Waiting for a directional trend and 1m context.');
  const up=base==='Bullish';
  const level=up?Math.min(...bars.map(b=>b.low)):Math.max(...bars.map(b=>b.high));
  const detail=base+' context · '+(up?'support ':'resistance ')+level.toFixed(2)+' from recent 5m candles.';
  if((up?price<level:price>level) || tail.bias!=='Sideways'&&tail.bias!==base)
    return reading('Reversal risk',detail,'caution');
  if(short!==base&&short!=='Sideways')return reading(up?'Pullback':'Bounce',detail,'caution');
  if(up?candle.low<=level:candle.high>=level)
    return reading(up?'Support held':'Bounce faded',detail,up?'up':'down');
  return reading(short==='Sideways'?'Pausing':'In trend',detail);
}

function breakout({bars,candle,price}:Context){
  if(bars.length<3)return missing('Need three complete 5m candles.');
  const [a,b,last]=bars;
  const high=Math.max(a.high,b.high),low=Math.min(a.low,b.low);
  const detail='Prior 10m range '+low.toFixed(2)+'–'+high.toFixed(2)+' · last closed 5m and current price.';
  if(last.close>high)return price>high?reading('Holding ↑',detail,'up'):reading('Failed ↑',detail,'caution');
  if(last.close<low)return price<low?reading('Holding ↓',detail,'down'):reading('Failed ↓',detail,'caution');
  const ceiling=Math.max(high,last.high),floor=Math.min(low,last.low);
  const live='Forming candle vs previous 15m range '+floor.toFixed(2)+'–'+ceiling.toFixed(2)+'.';
  if(price>ceiling||price<floor)return reading(price>ceiling?'Testing ↑':'Testing ↓',live,'caution');
  if(candle.high>ceiling||candle.low<floor)return reading('Back inside',live,'caution');
  return reading('In range',live);
}

function agreement(c:Context, peer:Context|null,market:string){
  if(!peer||Math.abs(peer.time-c.time)>2000||peer.tail.time!==c.tail.time)
    return missing('Waiting for both indexes within two seconds of each other.');
  const detail='5m · '+(market==='nifty'?'Sensex':'Nifty')+' '+peer.tail.bias;
  if(peer.tail.bias==='Sideways'||c.tail.bias==='Sideways')return reading('Mixed',detail);
  return peer.tail.bias!==c.tail.bias?reading('Diverging',detail,'caution'):
    c.tail.bias==='Bullish'?reading('Both ↑',detail,'up'):reading('Both ↓',detail,'down');
}

function optionSide(t:WorkspaceTradeOverlay){
  if(t.executionInstrumentType==='PutOption'||t.executionInstrument?.endsWith('PE'))return 'PE';
  if(t.executionInstrumentType==='CallOption'||t.executionInstrument?.endsWith('CE'))return 'CE';
  return null;
}

// Display interpretation only. Neither a broker stop acknowledgement nor
// a re-evaluation of the strategy; the same long-premium test applies to puts.
function health(t:WorkspaceTradeOverlay,c:Context|null,now:number){
  const side=optionSide(t),price=t.currentOptionPrice,stop=t.strategyPremiumStop??t.executionStopLoss;
  if(!side||!c||t.exitTimeUtc||!quoteFresh(t,now)||!t.fillPrice||!price||
     Math.abs(c.time-Date.parse(t.quoteMark!.sourceAtUtc!))>4000)
    return missing('Waiting for matching fresh index and option quotes.');
  const expected=side==='PE'?'Bearish':'Bullish', bias=c.tail.bias;
  const detail=side+' · 5m '+bias+' · premium '+signed(price-t.fillPrice)+' vs fill. Display only.';
  if(stop!=null&&price<=stop)return reading('At SL',detail,'down');
  if(bias===expected&&price>=t.fillPrice)return reading('Intact',detail,'up');
  if(bias!=='Sideways'&&bias!==expected&&price<t.fillPrice)return reading('Weak',detail,'down');
  return reading('Mixed',detail,'caution');
}

function opportunity(view:TradingWorkspaceSnapshot, pulse:WorkspaceValuationSnapshot|undefined,
    active:WorkspaceTradeOverlay[],now:number){
  const clock=Date.parse(view.observedAtUtc);
  const freshPulse=pulse?.market===view.marketCode&&recent(Date.parse(pulse?.observedAtUtc??''),now);
  if(active.length){
    const t=active[0], side=optionSide(t),at=Date.parse(t.entryTimeUtc??'');
    const position=active.length>1?active.length+' open':(side??'Trade')+' open';
    const detail=(Number.isFinite(at)?ist.format(at)+' · ':'')+t.strategy;
    return reading(position,detail);
  }
  if(freshPulse&&pulse?.positions.some(p=>!p.closedAtUtc))return reading('Syncing','Position details pending');
  const watch=freshPulse?pulse?.entryWatch:null;
  if(view.marketCode==='sensex'&&watch&&Date.parse(watch.startUtc)<=now&&recent(Date.parse(watch.startUtc),now,59999)){
    return reading('Watching '+watch.strike+' '+watch.side,watch.stage==='OpeningOffer'?'Waiting for opening offer':
      watch.stage==='Signal'?'Waiting for rebound':'Waiting for a new dip and rebound','caution');
  }
  const d=view.engineRead, auto=view.paperAutomation;
  const at=Date.parse(d?.candleTimeUtc??'');
  const recentView=recent(clock,now,30000);
  if(auto&&recentView&&recent(Date.parse(auto.observedAtUtc),now,30000)&&
      (!auto.tradingPermitted||auto.status!=='Scanning')&&!auto.activeSignalId)
    return reading(auto.status.replace(/([a-z])([A-Z])/g,'$1 $2'),auto.message||'Latest engine status');
  if(d&&Number.isFinite(at)){
    const name=d.outcome.replace(/([a-z])([A-Z])/g,'$1 $2');
    const label=recentView&&recent(at,now,125000)&&d.outcome==='NoSignal'?'No signal':'Last: '+name;
    return reading(label,ist.format(at)+' · '+(d.reason||'No reason recorded'));
  }
  return recentView&&auto?reading(auto.status,auto.message):reading('Waiting','No recent engine decision');
}

type Market=typeof deskMarkets[number];
function buildPanel(market:Market, view:TradingWorkspaceSnapshot, pulse:WorkspaceValuationSnapshot|undefined,
    current:Context|null, peer:Context|null, premium:PremiumWindow,now:number){
  const active=(view.overlays??[]).filter(t=>t.fillPrice!=null&&!t.exitTimeUtc&&
    (t.lifecycleStatus?.startsWith('Active')||t.lifecycleStatus==='Entry filled'));
  const blank=missing('Waiting for fresh data and consecutive 5m candles.');
  return {
    market,live:!!current,
    maturity:current?trend(current):blank,
    pullback:current?pullback(current):blank,
    breakout:current?breakout(current):blank,
    premium:premium.read(now),
    agreement:current?agreement(current,peer,market):blank,
    opportunity:opportunity(view,pulse,active,now),
    health:new Map(active.map(t=>[t.signalId,health(t,current,now)]))
  };
}
export type MarketRead=ReturnType<typeof buildPanel>;

export class MarketReads {
  private readonly minute={nifty:new FormingMinute(),sensex:new FormingMinute()};
  private readonly window={nifty:new PremiumWindow(),sensex:new PremiumWindow()};
  private readonly panels=new Map<Market,MarketRead>();
  private readonly inputs=new Map<Market,{view:TradingWorkspaceSnapshot;now:number;value:Context|null}>();
  get(market?:string|null){return isDeskMarket(market)?this.panels.get(market):undefined;}
  observe(value:WorkspaceValuationSnapshot){
    if(isDeskMarket(value.market))this.window[value.market].observe(value);
  }
  update(views:Pick<ReadonlyMap<Market,TradingWorkspaceSnapshot>,'get'>,
      pulses:ReadonlyMap<string,WorkspaceValuationSnapshot>,now:number){
    for(const market of deskMarkets){
      const view=views.get(market), cached=this.inputs.get(market);
      if(!view||view.marketCode!==market){this.inputs.delete(market);this.panels.delete(market);continue;}
      if(view!==cached?.view||now!==cached.now)
        this.inputs.set(market,{view,now,value:context(view,now,this.minute[market])});
    }
    for(const market of deskMarkets){
      const input=this.inputs.get(market);
      if(!input)continue;
      const peer=this.inputs.get(market==='nifty'?'sensex':'nifty');
      this.panels.set(market,buildPanel(market,input.view,pulses.get(market),input.value,peer?.value??null,this.window[market],now));
    }
  }
}
