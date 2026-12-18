import {TestBed} from '@angular/core/testing';
import {FuturesPressureComponent} from './futures-pressure.component';
import {WorkspaceFuturesPressure} from './workspace-valuation';

describe('futures pressure', () => {
  const open = Date.parse('2026-12-11T04:00:00Z');
  const tick = open + 57_000;
  const stamp = new Date(tick).toISOString();
  function setup(market:string, minutes:number, changes:Partial<WorkspaceFuturesPressure> = {}) {
    const fixture = TestBed.createComponent(FuturesPressureComponent);
    const flow = {openUtc:new Date(open).toISOString(), asOfUtc:stamp, provider:'Upstox', contract:'NIFTY26DECFUT',
      buyPercent:63, confidence:'Medium', coveragePercent:50, samples:17, ...changes};
    const set = (name:string, value:unknown) => fixture.componentRef.setInput(name, value);
    set('market', market); set('minutes', minutes); set('now', tick);
    set('quote', {market,receivedAtUtc:stamp, futuresPressure:[{...flow,minutes:1}, {...flow,minutes:5,buyPercent:42}]});
    const read = () => {fixture.detectChanges(); return fixture.nativeElement.textContent as string;};
    return {set, read, fixture};
  }

  for (const market of ['nifty','sensex']) {
    it('keeps '+market+' resting orders separate and rejects stale or thin books', () => {
      const {read,set,fixture}=setup(market,1);
      const book={minutes:1,asOfUtc:stamp,contract:'FUT',provider:'Groww',bidPercent:68,changedSeconds:24,minimumCoverage:40};
      const quote={market,receivedAtUtc:stamp,bookPressure:[book]};
      set('quote',quote);
      expect(read()).toContain('Book');
      expect(read()).toContain('Bid 68%');
      expect(read()).toContain('Ask 32%');
      fixture.nativeElement.querySelector('button').click();
      expect(read()).toContain('not executed trades');
      set('quote',{...quote,bookPressure:[{...book,changedSeconds:23}]});
      expect(read()).not.toContain('Bid 68%');
      set('quote',{...quote,futuresPressure:[{...book,openUtc:new Date(open).toISOString(),buyPercent:55,confidence:'Medium'}]});
      expect(read()).toContain('Buy 55%');
      expect(read()).not.toContain('Bid 68%');
      set('quote',quote); set('now',tick+8001);
      expect(read()).not.toContain('Bid 68%');
    });
    it('follows the selected '+market+' candle without showing another index or expired results', () => {
      const {read,set,fixture}=setup(market,1);
      expect(read()).toContain('Buy 63%');
      expect(read()).toContain('Sell 37%');
      expect(read()).toContain('Medium conf.');
      expect(read()).not.toContain('Upstox');
      fixture.nativeElement.querySelector('button').click();
      expect(read()).toContain('Upstox');
      expect(read()).toContain('50% of observed volume');
      set('now',open+60_000);
      expect(read()).not.toContain('63%');
      set('minutes',5);
      expect(read()).toContain('42%');
      set('market','another');
      expect(read()).not.toContain('42%');
      set('market',market); set('now',tick+8001);
      expect(read()).not.toContain('42%');
    });
  }
  it('distinguishes confirmed Sensex options and never extends their source freshness', () => {
    const {read,set,fixture}=setup('sensex',1,{optionsConfirmed:true,contract:'SENSEX 84500 CE/PE'});
    expect(read()).not.toContain('Bull');
    set('now', open+60_000);
    expect(read()).toContain('Opt. + stocks');
    expect(read()).toContain('Bull 63%');
    fixture.nativeElement.querySelector('button').click();
    expect(read()).toContain('Last minute minimum per leg');
    set('now', tick+8001);
    expect(read()).not.toContain('Bull');
    expect(read()).not.toContain('63%');
  });
  it('labels standby and does not invent a split during warmup', () => {
    const {read,fixture}=setup('sensex',1,{provider:'Groww',confidence:'Low',samples:1,buyPercent:null});
    expect(read()).toContain('Sampling');
    expect(read()).not.toContain('Buy');
    fixture.nativeElement.querySelector('button').click();
    expect(read()).toContain('Groww');
  });
});
