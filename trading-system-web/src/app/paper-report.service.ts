import { HttpClient } from '@angular/common/http';
export type DailyProtectionReceipt={atUtc:string;policy:string;stage:string;floorNet:number|null;stopPrice:number|null;decisionBid:number|null;triggered:boolean;version:string|null};
import type { SessionTimeline } from './session-timeline';
import type { DailyProfitReview } from './daily-profit-review';
import type { DailyCapitalSummary } from './daily-capital-summary.component';
import { inject, Injectable } from '@angular/core';

export interface TradeExitQualityMetrics { maximumFavourableExcursion:number; maximumAdverseExcursion:number; profitGiveback:number; capturedProfitRatio:number; bestPostExitIncrementalPnl:number; priceSamples:number; assessment:string; maximumFavourableAtUtc:string|null; maximumAdverseAtUtc:string|null; }
export interface PaperTradingCostBreakdown { scheduleVersion:string; brokerage:number; securitiesTransactionTax:number; exchangeTransactionCharges:number; investorProtectionFund:number; sebiTurnoverFees:number; goodsAndServicesTax:number; stampDuty:number; total:number; }
export interface PaperTradeHistoryItem { exitDisplayLabel?:string|null; signalId:string; contract:string; direction:string; quantity:number; entryPrice:number; exitPrice:number; realisedPnl:number; exitReason:string; signalTimeUtc:string; exitTimeUtc:string; strategy:string; regime:string; daysToExpiry:number; costs:PaperTradingCostBreakdown; exitQuality:TradeExitQualityMetrics; shadowStructureState:string|null; shadowTrendQuality:number|null; shadowWouldPermit:boolean|null; }
export interface DailyPaperPerformance { date:string; trades:number; wins:number; losses:number; netPnl:number; grossProfit:number; grossLoss:number; winRate:number; maximumDrawdown:number; }
export interface StrategyPerformanceBreakdown { strategy:string; regime:string; timeBucket:string; daysToExpiry:number; trades:number; wins:number; netPnl:number; winRate:number; averagePnl:number; expectancy:number; profitFactor:number; }
export interface DecisionReasonCount { reason:string; count:number; }
export interface StrategyDecisionFunnel { outcome:string; evaluations:number; averageConfidence:number; averageRelativeFuturesVolume:number; leadingReasons:DecisionReasonCount[]; }
export interface ResearchRecommendation { code:string; severity:string; message:string; supportingTrades:number; eligibleForExperiment:boolean; }
export interface PaperResearchSummary { closedTrades:number; expectancy:number; profitFactor:number; averageMaximumFavourableExcursion:number; averageMaximumAdverseExcursion:number; averageProfitGiveback:number; earlyExitCandidates:number; profitGivebackCandidates:number; }
export interface ShadowStructurePerformance { state:string; wouldPermit:boolean; trades:number; wins:number; netPnl:number; expectancy:number; }
export interface PaperTradingReport { daily:DailyPaperPerformance[]; trades:PaperTradeHistoryItem[]; breakdown:StrategyPerformanceBreakdown[]; decisionFunnel:StrategyDecisionFunnel[]; recommendations:ResearchRecommendation[]; research:PaperResearchSummary; shadowStructure:ShadowStructurePerformance[]; observedAtUtc:string; }
export interface PaperMarketPnl { market:string; trades:number; wins:number; losses:number; grossProfit:number; grossLoss:number; charges:number; netPnl:number; }
export interface PaperPnlSummary { from:string; to:string; market:string; markets:PaperMarketPnl[]; totalTrades:number; totalCharges:number; totalNetPnl:number; observedAtUtc:string; }
export type DailyDiagnosticsTrade={entryConfidence?:import('./entry-confidence').EntryConfidence|null;exitDisplayLabel?:string|null;protectionReceipts?:DailyProtectionReceipt[];market:string;tradeId:string;symbol:string;strategy:string;direction:string;quantity:number;entryPrice:number;exitOrCurrentPrice:number;openedAtUtc:string;closedAtUtc:string|null;exitReason:string|null;grossPnl:number;costs:number;netRealisedPnl:number;maximumFavourableExcursion:number|null;maximumFavourableExcursionAtUtc:string|null;maximumAdverseExcursion:number|null;maximumAdverseExcursionAtUtc:string|null;excursionCoverage:string;excursionSampleCount:number;signalId:string|null};
export type StopComparisonRow={paperAt:string|null;paperStop:number|null;paperQuantity:number|null;confirmedAt:string|null;brokerStop:number|null;brokerQuantity:number|null;orderId:string|null;secondsToConfirmation:number|null;secondsBeforeCall:number|null;secondsInCallAndVerification:number|null;fillObservedAt:string|null;fillPrice:number|null;fillQuantity:number|null;finding:string};
export type LivePnlComparison={status:string;reason:string;closedUnits:number|null;liveGross:number|null;estimatedCharges:number|null;estimatedNet:number|null;matchedPaperGross:number|null;executionDifference:number|null;entryDifference:number|null;exitDifference:number|null};
export type DailyLivePnlSummary={confirmed:number;comparable:number;paperOnly:number;notFilled:number;open:number;incomplete:number;confirmedGrossSubtotal:number|null;estimatedNetSubtotal:number|null;matchedPaperGrossSubtotal:number|null;matchedExecutionDifference:number|null};
export type ExecutionReviewRow={pnl?:LivePnlComparison|null;tradeId:string;market:string;symbol:string;intentStatus:string;finding:string;entryRoute?:string|null;observedAtUtc:string|null;paperToIntentSeconds:number|null;intentToSubmittedSeconds:number|null;stopHistory?:StopComparisonRow[]};
export type PressureTrial = {
  atUtc: string; side: string; status: string; symbol?: string|null; units?: number|null;
  earlierNet?: number|null; laterNet?: number|null; earlierAtUtc?: string|null;
  laterAtUtc?: string|null; endAtUtc?: string|null; source?: string|null;
  overlapSymbol?: string|null; overlapNet?: number|null;
};
export type PressureReview = {
  feedDetails?: {provider:string;state:string;count:number;lastBlockedMinuteEndUtc?:string|null;lastDetail?:string|null}[]; lateScans?:number|null;
  feedChecks?: number; upstoxReady?: number; growwReady?: number; growwRescues?: number; optionRescues?: number;
  bookChecks?: number; bookScans?: number;
  feedOnlyChecks?: number; feedOnlyReady?: number;
  deferredBreaks?: number; earlyEntries?: number; earlyEntryNet?: number;
  market: string; scans: number; ratedScans: number; backupScans: number;
  closedTrades: number; ratedTrades: number; actualNet: number; omissionNet: number|null;
  actualDrawdown: number; omissionDrawdown: number|null; avoidedLosses: number; missedProfits: number;
  entries: {tradeId: string; symbol: string; atUtc: string; action: string; reason: string; net: number}[];
  turns: PressureTrial[];
};
export type DailyEngineHealth = {
  market: string; status: string; coverageWarning: string|null; observations: number;
  issues: {engine:string; phase:string; code:string; description:string; count:number;
    firstAtUtc:string; lastAtUtc:string; source:string; maxElapsedMs:number|null}[];
};
export interface StrategyBucket {
  name:string; trades:number; wins:number; losses:number; gross:number; costs:number; net:number; worstNet:number;
}
export interface StrategyReview {
  regular:StrategyBucket; other:StrategyBucket;
  bySetup:StrategyBucket[]; bySequence:StrategyBucket[]; byExposure:StrategyBucket[];
  exposureWarning:string|null; unverifiedSizes:number; sizeMismatches:number; fullDespiteSuggestionCount:number;
  entries:{tradeId:string; market:string; symbol:string; at:string|null; setup:string; regime:string;
    sequence:string; side:string|null; alreadyOpen:string[]|null; configuredUnits:number|null;
    advisoryFraction:number|null; approvedUnits:number|null; filledUnits:number|null;
    plannedRisk:number|null; sizeStatus:string; closedNet:number|null; fullSizeDespiteSuggestion:boolean}[];
}
export type DailyDiagnostics={swingConfidence?:import('./entry-confidence').SwingConfidence[];strategyReview?:StrategyReview|null;engineHealth?:DailyEngineHealth[];pressureReview?:PressureReview[];capitalSummary?:DailyCapitalSummary|null;profitReview?:DailyProfitReview|null;timeline?:SessionTimeline|null;livePnl?:DailyLivePnlSummary|null;executionReview?:ExecutionReviewRow[];tradingDate:string;market:string;generatedAtUtc:string;summary:{informationalDecisionCount?:number;noSetupDecisionCount?:number;mirroredDecisionCount?:number;decisionCount:number;acceptedDecisionCount:number;rejectedDecisionCount:number;completedTradeCount:number;openTradeCount:number;wins:number;losses:number;grossPnl:number;costs:number;netRealisedPnl:number;outcomes:Record<string,number>;lastCandleAtUtc:string|null};decisions:{market:string;source:string;candleTimeUtc:string;outcome:string;confidence:number;regime:string|null;bias:string|null;price:number|null;evidenceJson:string;signalId:string|null}[];trades:DailyDiagnosticsTrade[];systemEvents:{occurredAtUtc:string;severity:string;eventType:string;message:string;detailsJson:string|null}[];telemetryWarnings:string[];feeds:{provider:string;isAvailable:boolean;errorCode:string|null;lastSuccessAtUtc:string|null}[]};
@Injectable({providedIn:'root'})
export class PaperReportService {
  private readonly http=inject(HttpClient);
  get(){return this.http.get<PaperTradingReport>('/api/market-analysis?days=30');}
  getDaily(date:string){return this.http.get<DailyDiagnostics>('/api/market-analysis/daily',{params:{date}});}
  getDailySessions(){return this.http.get<{dates:string[];earliestDate:string;latestDate:string}>('/api/market-analysis/daily/sessions');}
  getTimeline(date:string){return this.http.get<SessionTimeline>('/api/market-analysis/daily/timeline',{params:{date}});}
  getPnlSummary(from:string,to:string,market:string){
    return this.http.get<PaperPnlSummary>('/api/market-analysis/pnl-summary',{params:{from,to,market}});
  }
}
