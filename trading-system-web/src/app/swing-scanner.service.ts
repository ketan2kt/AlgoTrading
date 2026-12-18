import {inject, Injectable} from '@angular/core';
import {HttpClient} from '@angular/common/http';
import {timeout} from 'rxjs';

export type SwingMarket = 'NIFTY' | 'SENSEX';
export interface SwingScannerRow {
  contract:string; right:string; strike:number; expiry:string; lotSize:number;
  entryReference:number; spotForDouble?:number|null; indicativeStop:number; indicativeTarget:number;
  capitalPerLot:number; status:string;
  entryPlan:null | {maximumPendingSessions:number; maximumPremiumRise:number; lastEntryTime:string; preserveDecisionStop:boolean};
}
export interface SwingScannerBoard {
  session?:null|{closedAt:string;status:string;setup:string|null;pick:SwingScannerRow|null};
  market:SwingMarket; checkedAt:string; asOf:string|null; status:string; setup:string|null;
  underlyingInvalidation:number|null; rows:SwingScannerRow[]; universeCount:number; evaluatedCount:number; notes:string[];
}
export interface SwingAutomationView {
  state:{market:SwingMarket;status:string;detail:string;checkedAt:string;scan:SwingScannerBoard|null;
    pending:null|{signalDate:string;contract:SwingScannerRow;reference:number|null;decisionFloor:number|null;sessions:number;setup:string;sessionClose?:string|null}};
  positions:SwingPosition[];
}
export interface SwingPosition {
    entryConfidence?:import('./entry-confidence').EntryConfidence|null;
    strike?:number|null; expiry?:string|null; averageExit?:number|null; peak?:number|null; adverseLoss?:number|null;
    id:string;contract:string;status:string;quantity:number;remainingQuantity?:number;entry:number;current:number;stop:number;target:number;
    netPnl:number;costs:number;entered:string;exited:string|null;liveStatus:string|null;liveBroker:string|null;liveError:string|null;
}
@Injectable({providedIn:'root'})
export class SwingScannerService {
  private readonly http=inject(HttpClient);
  readAll() {
    return this.http.get<SwingAutomationView[]>('/api/research/swing-automation').pipe(timeout(10_000));
  }
}
