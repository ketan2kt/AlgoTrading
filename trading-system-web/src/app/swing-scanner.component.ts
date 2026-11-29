import {DatePipe, DecimalPipe, PercentPipe} from '@angular/common';
import {AfterViewInit, ChangeDetectorRef, Component, ElementRef, HostListener, inject, OnDestroy, OnInit, output} from '@angular/core';
import {Subscription} from 'rxjs';
import {SwingMarket, SwingScannerBoard, SwingScannerService, SwingAutomationView} from './swing-scanner.service';

@Component({selector:'app-swing-scanner',imports:[DatePipe,DecimalPipe,PercentPipe],
  templateUrl:'./swing-scanner.component.html',styleUrl:'./swing-scanner.component.scss'})
export class SwingScannerComponent implements OnInit, AfterViewInit, OnDestroy {
  readonly closed=output<void>();
  private readonly service=inject(SwingScannerService);
  private readonly view=inject(ChangeDetectorRef);
  private readonly element=inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly previousFocus=typeof document==='undefined' ? null : document.activeElement as HTMLElement|null;
  private request?:Subscription;
  private timer?:ReturnType<typeof setInterval>;
  protected automation:SwingAutomationView|null=null;
  protected readonly markets:{code:SwingMarket;name:string}[]=[{code:'NIFTY',name:'Nifty'},{code:'BANKNIFTY',name:'Bank Nifty'},{code:'SENSEX',name:'Sensex'}];
  protected market:SwingMarket='BANKNIFTY';
  protected board:SwingScannerBoard|null=null;
  protected loading=false;
  protected error='';
  ngOnInit():void {this.load();this.timer=setInterval(()=>{if(!this.loading)this.load(true);},10_000);}
  ngAfterViewInit():void {this.element.nativeElement.querySelector<HTMLButtonElement>('.back')?.focus();}
  ngOnDestroy():void {clearInterval(this.timer);this.request?.unsubscribe();this.previousFocus?.focus();}
  protected select(market:SwingMarket):void {if(this.market!==market){this.market=market;this.load();}}
  protected load(background=false):void {
    this.request?.unsubscribe();if(!background){this.board=null;this.automation=null;}this.error='';this.loading=true;
    this.request=this.service.read(this.market).subscribe({
      next:value=>{this.automation=value;this.board=value.state.scan;this.loading=false;this.view.markForCheck();},
      error:()=>{this.loading=false;this.error='Status refresh failed. Displayed values may be stale; server-side management runs independently.';this.view.markForCheck();}
    });
  }
  protected get stale():boolean {return !!this.automation && Date.now()-Date.parse(this.automation.state.checkedAt)>60_000;}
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
