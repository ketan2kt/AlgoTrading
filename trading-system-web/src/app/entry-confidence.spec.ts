import {TestBed} from '@angular/core/testing';
import {confidenceRows, DailyConfidenceComponent, EntryConfidence, EntryConfidenceComponent} from './entry-confidence';

const at='2026-12-17T04:00:00Z';
const value=(score:number,profile='Intraday'):EntryConfidence=>({
  version:'v1',profile,score,capturedAtUtc:at,coverage:85,
  factors:[{name:'Direction',weight:85,points:Math.round(.85*score),evidence:'Bullish'},
    {name:'Premium response',weight:15,points:null,evidence:'Not available at entry'}]
});

describe('entry confidence',()=>{
  it('keeps swing and intraday separate even with legacy records and refreshes on date changes',()=>{
    const fixture=TestBed.createComponent(DailyConfidenceComponent);
    const old={market:'NIFTY',closedAtUtc:at,netRealisedPnl:10,entryConfidence:null};
    fixture.componentRef.setInput('report',{trades:[old],swingConfidence:[{...old,tradeId:'a',symbol:'CE'}]});
    fixture.detectChanges();
    expect(fixture.componentInstance.rows).toHaveLength(2);
    expect(fixture.nativeElement.textContent).toContain('0 scored / 2 closed');
    fixture.componentRef.setInput('report',{trades:[{...old,entryConfidence:value(82)}]});
    fixture.detectChanges();
    expect(fixture.componentInstance.rows).toHaveLength(1);
    expect(fixture.nativeElement.textContent).toContain('1 scored / 1 closed');
    expect(fixture.nativeElement.textContent).toContain('80–100');
  });
  it('separates markets, profiles and legacy trades; excludes open P&L and counts break-even only in the denominator',()=>{
    const trade=(score:number,net:number,market='NIFTY')=>({market,netRealisedPnl:net,closedAtUtc:at,entryConfidence:value(score)});
    const rows=confidenceRows([trade(80,10),trade(100,-8),trade(82,0),trade(79,10),trade(60,-7),
      trade(59,5),trade(40,4),trade(39,-1),trade(0,-3),trade(80,51,'SENSEX'),
      {...trade(80,990),closedAtUtc:null},{...trade(0,3),entryConfidence:null},
      {...trade(80,-9),entryConfidence:value(80,'Hero Zero')}]);
    expect(rows.filter(r=>r.market==='NIFTY'&&r.profile==='Intraday v1').map(r=>[r.band,r.closed,r.wins,r.losses,r.net]))
      .toEqual([['80–100',3,1,1,2],['60–79',2,1,1,3],['40–59',2,2,0,9],['Below 40',2,0,2,-4]]);
    expect(rows.find(r=>r.market==='SENSEX')?.net).toBe(51);
    expect(rows.find(r=>r.band==='Not scored')?.net).toBe(3);
    expect(rows.find(r=>r.profile==='Hero Zero v1')?.net).toBe(-9);
  });
  it('shows zero distinctly from missing and exposes the entry evidence on demand',()=>{
    const fixture=TestBed.createComponent(EntryConfidenceComponent);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Not scored');
    fixture.componentRef.setInput('value',value(0));
    fixture.componentRef.setInput('expandable',true);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('summary').textContent).toContain('0/100');
    expect(fixture.nativeElement.textContent).toContain('85% evidence');
    expect(fixture.nativeElement.textContent).toContain('Premium response —');
  });
});
