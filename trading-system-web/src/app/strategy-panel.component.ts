import {HttpClient} from '@angular/common/http';
import {Component, Input, OnChanges, OnDestroy, inject, signal} from '@angular/core';
import {Subscription} from 'rxjs';
import type {ChartOverlayVisibility} from './chart-indicator-preferences';
import type {TradingWorkspaceSnapshot} from './trading-workspace';
import type {ShadowExecutionRow} from './paper-report.service';
import {Board, StrategyDesk, Section, contract, exposure, nameOf, radar, strategyOptions, tradeName} from './strategy-panel';

const integer=new Intl.NumberFormat('en-IN',{maximumFractionDigits:0});
const price=new Intl.NumberFormat('en-IN',{minimumFractionDigits:2,maximumFractionDigits:2});
const clock=new Intl.DateTimeFormat('en-GB',{timeZone:'Asia/Kolkata',hour:'2-digit',minute:'2-digit',
  second:'2-digit',fractionalSecondDigits:3,hourCycle:'h23'});

@Component({
  selector:'app-strategy-panel',
  templateUrl:'./strategy-panel.component.html',
  styleUrl:'./strategy-panel.component.scss'
})
export class StrategyPanelComponent implements OnChanges,OnDestroy {
  @Input({required:true}) desk!:StrategyDesk;
  @Input({required:true}) snapshot!:TradingWorkspaceSnapshot;
  @Input({required:true}) now!:number;
  @Input({required:true}) options!:ChartOverlayVisibility;

  private readonly http=inject(HttpClient);
  private boardRequest?:Subscription;
  private entryRequest?:Subscription;
  private market='';
  private nextBoard=0;
  private nextEntry=0;
  private lastId='';
  protected detail:Section|null=null;
  protected scan?:ReturnType<typeof radar>;
  protected book:ReturnType<typeof exposure>=null;
  protected readonly board=signal<Board|null|undefined>(undefined);
  protected readonly entries=signal<ShadowExecutionRow[]|null|undefined>(undefined);
  protected readonly fields=strategyOptions;
  protected readonly name=nameOf;
  protected readonly tradeName=tradeName;
  protected readonly contract=contract;
  protected readonly time=(value:number|string)=>clock.format(new Date(value));
  protected readonly price=(value:number)=>price.format(value);
  protected readonly percent=(wins:number,n:number)=>Math.round(100*wins/n)+'%';
  protected readonly tone=(n:number|null)=>n==null?'':n>0?'up':n<0?'down':'';
  protected readonly money=(n:number|null,signed=true)=>n==null?'—':
    (n<0?'−':signed&&n>0?'+':'')+'₹'+integer.format(Math.abs(n));
  protected open(key:Section){this.detail=this.detail?null:key;}
  protected get empty(){return !strategyOptions.some(o=>this.options[o.key]);}
  protected get fills(){
    return this.snapshot.overlays.filter(t=>t.entryTimeUtc && t.fillPrice!=null)
      .sort((a,b)=>Date.parse(b.entryTimeUtc!)-Date.parse(a.entryTimeUtc!));
  }
  protected observations(id:string){return this.entries()?.filter(row=>row.sourceId===id)??[];}

  ngOnChanges(){
    const code=this.snapshot.marketCode;
    if(code!==this.market){
      this.cancelRequests();
      this.market=code??'';
      this.nextBoard=this.nextEntry=0;
      this.lastId='';
      this.entries.set(undefined);
      this.board.set(undefined);
      this.detail=null;
    }
    if(this.detail&&!this.options[this.detail])this.detail=null;
    this.scan=this.options.strategyRadar||this.options.strategyAgreement?radar(this.snapshot,this.now):undefined;
    this.book=this.options.combinedExposure?exposure(this.desk,this.now):null;
    if((code!=='nifty'&&code!=='sensex')||document.hidden)return;
    const url='/api/trading-workspace/'+code;
    if(this.options.strategyBoard && this.now>=this.nextBoard && (!this.boardRequest || this.boardRequest.closed)){
      this.nextBoard=this.now+60000;
      this.boardRequest=this.http.get<Board>(url+'/strategy-board',{timeout:8000}).subscribe({
        next:board=>this.board.set(board),error:()=>this.board.set(null)
      });
    }
    if(!this.options.entryQuality)return;
    const fill=this.fills[0];
    if(!fill)return;
    if(fill.signalId!==this.lastId){
      this.lastId=fill.signalId;
      this.nextEntry=Math.min(this.nextEntry,this.now+4000);
    }
    if(this.now>=this.nextEntry && (!this.entryRequest||this.entryRequest.closed)){
      const recent=this.now-Date.parse(fill.entryTimeUtc!)<30000;
      this.nextEntry=this.now+(recent&&!this.observations(fill.signalId).length?10000:60000);
      this.entryRequest=this.http.get<ShadowExecutionRow[]>(url+'/entry-quality',{timeout:8000}).subscribe({
        next:rows=>this.entries.set(rows),error:()=>this.entries.set(null)
      });
    }
  }
  private cancelRequests(){this.entryRequest?.unsubscribe();this.boardRequest?.unsubscribe();}
  ngOnDestroy(){this.cancelRequests();}
}
