import {TestBed} from '@angular/core/testing';
import {DailyPressureReviewComponent} from './daily-pressure-review.component';
import type {PressureReview} from './paper-report.service';

describe('daily pressure shadow', () => {
  it('keeps skips, timing estimates, gaps and insufficient observations separate', () => {
    const fixture=TestBed.createComponent(DailyPressureReviewComponent);
    const stamp='2026-12-11T04:00:00Z';
    const row:PressureReview={market:'nifty',scans:12,ratedScans:8,backupScans:2,
      closedTrades:2,ratedTrades:2,actualNet:-115,omissionNet:0,actualDrawdown:215,omissionDrawdown:0,
      earlyEntries:1,earlyEntryNet:-215,deferredBreaks:3,
      feedChecks:12,upstoxReady:7,growwReady:6,growwRescues:2,
      bookChecks:11,bookScans:6,
      feedOnlyChecks:8,feedOnlyReady:2,
      avoidedLosses:215,missedProfits:100,entries:[{tradeId:'one',symbol:'61000CE',atUtc:stamp,
        action:'Wait',reason:'AbsorbedAtExtreme',net:100}],
      turns:[{atUtc:stamp,side:'CE',status:'Estimated',earlierNet:46,laterNet:76,units:30,
        overlapSymbol:'62000CE',overlapNet:-215},{atUtc:'2026-12-11T04:10:00Z',side:'PE',status:'Missing marks'}]};
    fixture.componentRef.setInput('rows',[row,
      {...row,market:'sensex',omissionNet:null,entries:[],turns:[],ratedScans:0,ratedTrades:0,
        upstoxReady:0,growwReady:0,growwRescues:0,optionRescues:3,lateScans:4,feedDetails:[
          {provider:'Upstox',state:'IncompleteMinute',count:12},
          {provider:'Groww',state:'NoVolume',count:12},
          {provider:'Options + stocks',state:'MissingStockBar',count:2,lastDetail:'RELIANCE',lastBlockedMinuteEndUtc:stamp}
        ]}]);
    fixture.detectChanges();
    const body=fixture.nativeElement.textContent as string;
    expect(body).toContain('Early entry net');
    expect(body).toContain('Breaks deferred');
    expect(body).toContain('9 / 12 scans');
    expect(body).toContain('Five-minute order book: 6 / 11 on-time scans');
    expect(body).toContain('Feed ready without an on-time entry scan: 2 / 8 minutes');
    expect(body).toContain('75%');
    expect(body).toContain('Groww alone 2');
    expect(body).toContain('Neither 3');
    expect(body).toContain('3 / 12 scans');
    expect(body).toContain('Options + stocks 3');
    expect(body).toContain('No qualifying source 9');
    expect(body).toContain('Missing Stock Bar: 2');
    expect(body).toContain('Latest: RELIANCE');
    expect(body).toContain('Minute ending 09:30 IST');
    expect(body).toContain('4 late decisions');
    expect(body).toContain('Upstox · Incomplete Minute: 12');
    expect(body).toContain('Groww · No Volume: 12');
    expect(body).not.toContain('Observation only');
    for (const text of ['Nifty','Sensex','09:30:00','Would skip','Absorbed At Extreme',
      '₹115.00','No rated closed trades','₹-30.00','overlaps 62000CE','Missing marks'])
      expect(body).toContain(text);
  });
});
