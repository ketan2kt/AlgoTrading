import {provideHttpClient} from '@angular/common/http';
import {HttpTestingController,provideHttpClientTesting} from '@angular/common/http/testing';
import {TestBed} from '@angular/core/testing';
import {SwingScannerComponent} from './swing-scanner.component';
import {SwingMarket,SwingScannerBoard,SwingAutomationView} from './swing-scanner.service';

describe('automatic Swing Scanner monitor',()=>{
  beforeEach(()=>TestBed.configureTestingModule({imports:[SwingScannerComponent],providers:[provideHttpClient(),provideHttpClientTesting()]}));
  afterEach(()=>{TestBed.inject(HttpTestingController).verify();TestBed.resetTestingModule();});
  const board=(market:SwingMarket='BANKNIFTY'):SwingScannerBoard=>({market,checkedAt:'2026-11-29T06:30:00Z',asOf:'2026-11-27',status:'PendingReview',setup:'RepeatedSupportReclaim',underlyingInvalidation:60000,
    universeCount:30,evaluatedCount:24,notes:['Completed-session prices, not live quotes.'],rows:[{contract:'NSE_FO|123',right:'CE',strike:61000,expiry:'2026-12-29',lotSize:30,entryReference:500,spotForDouble:61500,indicativeStop:350,indicativeTarget:1000,capitalPerLot:15000,status:'Pending review',entryPlan:{maximumPendingSessions:1,maximumPremiumRise:.02,lastEntryTime:'09:45:00',preserveDecisionStop:true}}]});
  function start(){const f=TestBed.createComponent(SwingScannerComponent);f.detectChanges();return f;}
  const view=(b:SwingScannerBoard):SwingAutomationView=>({state:{market:b.market,status:'Scanning',detail:'Automatic discovery',checkedAt:new Date().toISOString(),scan:b,pending:null},positions:[]});
  it('shows all requested fields and separates research levels from live positions',()=>{
    const f=start();const http=TestBed.inject(HttpTestingController);
    http.expectOne(endpoint).flush(all());f.detectChanges();
    const text=f.nativeElement.textContent;
    for(const value of ['Swing Scanner','61000CE','500.00','350.00','1,000.00','Candidate','27 Nov 2026','29 Dec 2026','Automatic','24 / 30'])expect(text).toContain(value);
    expect(f.nativeElement.querySelectorAll('tbody tr').length).toBe(2);
    for (const item of ['original decision-stop floor','61,500.00','09:20–09:45','Repeated Support Reclaim']) expect(text).toContain(item);
    expect(Array.from(f.nativeElement.querySelectorAll('button')).some((b:any)=>/buy|place order|execute/i.test(b.textContent))).toBe(false);f.destroy();
  });
  const endpoint='/api/research/swing-automation';
  const all=(bank=view(board()))=>[bank,view({...board('NIFTY'),rows:[],status:'NoSetup'}),view(board('SENSEX'))];
  it('switches all three markets during a single read without extra calls',()=>{
    const f=start();const http=TestBed.inject(HttpTestingController);
    const request=http.expectOne(endpoint);
    const select=(text:string)=>Array.from(f.nativeElement.querySelectorAll('nav button')).find((b:any)=>b.textContent===text) as HTMLButtonElement;
    select('Nifty').click();f.detectChanges();expect(request.cancelled).toBe(false);
    request.flush(all());f.detectChanges();
    expect(f.nativeElement.textContent).toContain('No setup');expect(f.nativeElement.querySelector('table')).toBeNull();
    for(let i=0;i<10;i++){select('Sensex').click();select('Bank Nifty').click();select('Nifty').click();}
    f.detectChanges();http.expectNone(endpoint);expect(f.nativeElement.querySelector('table')).toBeNull();f.destroy();
  });
  it('makes errors retryable and does not retain a previous result as fresh',()=>{
    const f=start();const http=TestBed.inject(HttpTestingController);
    http.expectOne(endpoint).flush({}, {status:503,statusText:'Unavailable'});f.detectChanges();
    expect(f.nativeElement.querySelector('[role=alert]').textContent).toContain('Unable to load');
    (f.nativeElement.querySelector('.refresh') as HTMLButtonElement).click();f.detectChanges();
    http.expectOne(endpoint).flush(all(view({...board(),rows:[],status:'Stale'})));f.detectChanges();
    expect(f.nativeElement.textContent).toContain('Stale data');expect(f.nativeElement.querySelector('table')).toBeNull();f.destroy();
  });
  it('closes on Escape and cancels outstanding reads',()=>{
    const f=start();const closed=vi.fn();f.componentInstance.closed.subscribe(closed);
    const request=TestBed.inject(HttpTestingController).expectOne(endpoint);
    document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));expect(closed).toHaveBeenCalledOnce();
    f.destroy();expect(request.cancelled).toBe(true);
  });
  it('shows persisted positions and live errors without treating paper PnL as broker PnL',()=>{
    const f=start();const http=TestBed.inject(HttpTestingController);const data=view(board());
    data.positions=[{id:'1',contract:'BANKNIFTY26122961000CE',status:'Active',quantity:60,entry:500,current:520,stop:350,target:1000,
      netPnl:1100,costs:100,entered:'2026-11-30T04:00:00Z',exited:null,liveBroker:'Groww',liveStatus:'ProtectionSubmitting',liveError:'Verifying stop'}];
    http.expectOne(endpoint).flush(all(data));f.detectChanges();
    for(const text of ['Paper net P&L','1,100.00','Protection Submitting','Verifying stop','60'])expect(f.nativeElement.textContent).toContain(text);
    expect(f.nativeElement.textContent).toContain('closing this screen does not stop');
    const history={...data.positions[0],id:'2',contract:'BANKNIFTY2600060000PE',strike:60000,status:'SwingStopLoss',netPnl:-3500,
      averageExit:407.5,exited:'2026-12-02T04:30:00Z',liveStatus:'Closed',liveError:null};
    const refresh=()=>{f.nativeElement.querySelector('.refresh').click();f.detectChanges();return http.expectOne(endpoint);};
    refresh().flush(all({...data,positions:[history,...data.positions]}));f.detectChanges();
    const ledger=()=>f.nativeElement.querySelector('app-swing-ledger').textContent;
    expect(ledger()).toContain('Open');expect(ledger()).not.toContain('60000PE');
    refresh().flush({}, {status:503,statusText:'Retry'});f.detectChanges();
    expect(ledger()).toContain('1,100.00');expect(ledger()).toContain('Last saved');
    f.nativeElement.querySelector('.ledger-tabs button:last-child').click();f.detectChanges();
    expect(ledger()).toContain('60000PE');expect(ledger()).toContain('407.50');expect(ledger()).toContain('−3,500.00');
    expect(ledger()).not.toContain('Verifying stop');http.expectNone(endpoint);
    refresh().flush(all({...data,positions:[history]}));f.detectChanges();
    expect(f.nativeElement.querySelector('[role=alert]')).toBeNull();expect(ledger()).toContain('60000PE');
    f.nativeElement.querySelector('.ledger-tabs button').click();f.detectChanges();
    expect(ledger()).toContain('No active swing trades');f.destroy();
  });
});
