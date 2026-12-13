import {DatePipe, DecimalPipe, PercentPipe} from '@angular/common';
import {AfterViewInit, ChangeDetectorRef, Component, ElementRef, HostListener, inject, OnDestroy, OnInit, output} from '@angular/core';
import {Subscription} from 'rxjs';
import {SwingMarket, SwingScannerService, SwingAutomationView} from './swing-scanner.service';

import {SwingLedgerComponent} from './swing-ledger.component';

@Component({selector:'app-swing-scanner',imports:[DatePipe,DecimalPipe,PercentPipe,SwingLedgerComponent],
  templateUrl:'./swing-scanner.component.html',styleUrl:'./swing-scanner.component.scss'})
export class SwingScannerComponent implements OnInit, AfterViewInit, OnDestroy {
  readonly closed=output<void>();
  private readonly service=inject(SwingScannerService);
  private readonly view=inject(ChangeDetectorRef);
  private readonly element=inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly previousFocus=typeof document==='undefined' ? null : document.activeElement as HTMLElement|null;
  private request?:Subscription;
  private timer?:ReturnType<typeof setInterval>;
  protected readonly markets:{code:SwingMarket;name:string}[]=[{code:'NIFTY',name:'Nifty'},{code:'BANKNIFTY',name:'Bank Nifty'},{code:'SENSEX',name:'Sensex'}];
  protected market:SwingMarket='BANKNIFTY';
  private readonly snapshots=new Map<SwingMarket,SwingAutomationView>();
  protected history=false;
  protected loading=false;
  protected error='';
  protected get automation(){return this.snapshots.get(this.market);}
  protected get board(){return this.automation?.state.scan;}
  protected get active(){return this.automation?.positions.filter(p=>!p.exited && p.status==='Active')??[];}
  protected get completed(){return this.automation?.positions.filter(p=>!!p.exited || p.status!=='Active')??[];}

  ngOnInit():void {this.load();this.timer=setInterval(()=>this.load(),10_000);}
  ngAfterViewInit():void {this.element.nativeElement.querySelector<HTMLButtonElement>('.back')?.focus();}
  ngOnDestroy():void {clearInterval(this.timer);this.request?.unsubscribe();this.previousFocus?.focus();}
  protected select(market:SwingMarket):void {this.market=market;}
  protected load():void {
    if(this.loading)return;
    this.loading=true;
    this.request=this.service.readAll().subscribe({
      next:values=>{
        if(!Array.isArray(values)||!this.markets.every(m=>values.some(v=>v?.state?.market===m.code &&
          (!v.state.scan || v.state.scan.market===m.code) && Array.isArray(v.positions)))){
          this.failed();return;
        }
        for(const market of this.markets)this.snapshots.set(market.code,values.find(v=>v.state.market===market.code)!);
        this.error='';
        this.loading=false;
        this.view.markForCheck();
      },
      error:err=>{
        if(err.status===401||err.status===403)this.snapshots.clear();
        this.failed();
      }
    });
  }
  private failed():void {
    this.loading=false;
    this.error=this.automation?'Refresh delayed. Showing saved trades; retrying automatically.':'Unable to load swing trades. Retrying automatically.';
    this.view.markForCheck();
  }
  protected get stale():boolean {
    const state=this.automation?.state;
    return !!this.error || !state || ['DataUnavailable','Unavailable','Starting'].includes(state.status) ||
      !(Date.now()-Date.parse(state.checkedAt)<=60_000);
  }
  protected label(status:string):string {
    return ({PendingReview:'Candidates ready',NoSetup:'No setup',NoEligibleContract:'No eligible contract',WarmingUp:'More history needed',Stale:'Stale data',Unavailable:'Data unavailable'} as Record<string,string>)[status]??status;
  }
  protected setup(value:string|null):string {return value?.replace(/([a-z])([A-Z])/g,'$1 $2')??'No confirmed setup';}
  @HostListener('document:keydown',['$event'])
  protected keyboard(event:KeyboardEvent):void {
    if(event.key==='Escape'){event.stopPropagation();this.closed.emit();return;}
    if(event.key!=='Tab')return;
    const elements=Array.from(this.element.nativeElement.querySelectorAll<HTMLElement>('button:not(:disabled), summary, [tabindex="0"]'));
    const first=elements[0],last=elements.at(-1);
    if(!this.element.nativeElement.contains(document.activeElement)){event.preventDefault();first?.focus();return;}
    if(event.shiftKey && document.activeElement===first){event.preventDefault();last?.focus();}
    else if(!event.shiftKey && document.activeElement===last){event.preventDefault();first?.focus();}
  }
}
