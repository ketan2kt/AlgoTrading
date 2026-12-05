# Adaptive market regime intelligence research

Research date: 19 November 2026. Source revision: `66dffb9f332f9dca5b1134a06a9e74a5095dc941`. Research only; no trading, risk, recorder, settings or deployment changes.

## Decision

Build on the existing market-state router and persistent directional thesis rather than add another blanket chop filter. Separate **directional structure**, **volatility**, **entry readiness** and **data quality**. Use the resulting context to select existing strategies, not to automatically close a winner when a short-window indicator weakens.

The historical tests do not establish a profitable new regime policy. They do establish why a generic ADX/efficiency gate is a poor implementation choice: apparent savings on losing days can erase large directional winners. The recommended architecture is a design proposal, not a claimed after-cost improvement.

## What exists and what needs reconciling

### 5 December follow-through: qualified confirmation corrections, deployment held

Latest December1/2/4 follow-through uses the accepted E1B33F56 BankDec3 fix as its control, retaining all earlier work. Two additional corrections qualify locally: Nifty's strong-trend label cannot bypass a mature EMA entry after an oversized impulse without a real contemporaneous EMA-zone pullback or accepted held-base reset; Bank's existing held-base trigger can clear the completed5m range even if that preceding candle has opposite colour. The trigger must establish progress beyond its extreme; retained direction alone is still insufficient. No stop, protection, size, exit, live-switch, recorder or Sensex strategy change.

All57attempts/17available execution dates rerun:50supported (28complete modeled windows,22common flat prefixes),7unsupported. Additional net120186.741625→135562.087875, **+15375.34625 after costs**: NiftyDec1+12429.0825 from an avoided late EMA loss, BankDec2+2946.26375 from a one-minute-earlier entry whose loss shrinks9070.93875→6124.675. The Bank replacement still loses and exits about4m44s later under unchanged management—do not describe it as a winner or no duration trade-off. All131control winners retained exactly; no matched loss financially enlarged, no control support interval shortened. All15separate later December windows unchanged. Dec4 remains unchanged; no qualifying additional correction claimed. Earlier BankDec3+24541.1665 is already in the control, not new benefit. [Latest exact results, every date, replacements and scope](remaining-december-entry-validation-20261205.json). Final source/replay module B417536E;1500independent checks and full backend1343unit/548contract/72nonDBintegration/4architecture pass,34DBskips. Rejected/no-op candidates and diagnostic instrumentation removed; nothing deployed.

Additional December-focused validation retained a **Bank-only earlier confirmation**, not another tightening filter: for an already-selected continuation, a completed held2/3-candle base must clear the supporting completed5m candle's directional extreme, with pre-existing direction, protected swing and the existing extension budget. It cannot override an explicitly invalidated confirmation. Reclaiming the body while still inside that5m candle admitted a Nov11 loser and displaced three winners; that weaker variant was rejected. A remembered directional thesis is not sufficient entry readiness.

All57execution-study attempts/17dated inputs were rerun against the previous accepted local F45C0DE4 control:50supported,7unsupported;217→217positions, all130control winners retained, no matched loser enlarged or control support interval shortened. Additional **+24541.1665 after modeled costs**, entirely BankDec3: existing10:39PE now fills earlier and earns9378.864 instead of the later10:46PE losing15162.3025. Common prefix ends12:04IST; not actual/full-day parity. Dec1,2,4 and other supported dates remain unchanged. Fifteen independent later December windows also remain unchanged, without claiming resumed inventory across omissions. Do not count prior+34529.25125 again. [December findings, individual replacement and all dated results](december-entry-validation-20261205.json). Final module E1B33F56,1498independent checks and full backend1333unit/548contract/72nonDBintegration/4architecture pass;34DBskips. Previous fixes remain; no deployment. Failed Nifty/Sensex candidates and broad Bank new-entry routes removed, not kept disabled.

The full27-day chart study was followed by independent causal context and chronological execution tests, against current accepted main `fb95ec2` rather than an older unfixed engine. Retained two narrow corrections: reject an entirely invalidated5m confirmation until two completed closes reaccept it or a fresh5m confirmation forms (allthree existing callers); require the specific Bank5m entry level still held when a broader directional thesis persists through locally rotating candles. Ordinary inside-range pullbacks/wicks, unestablished openings, existing risk and directional participation are preserved.

All57retained attempts/17dated inputs Nov9–Dec4 were tested;50supported (28complete modeled windows,22common flat prefixes),7unsupported excluded. Independently rerunning the old module reproduced ALL57saved result objects exactly. Matched net61116.323875→95645.575125, **+34529.25125 after modeled costs**, NOT actual ledger parity. Nifty+13999.65625 (Nov11), Sensex+7709.1875 (Nov19, INCLUDING profitable replacement), Bank+12820.4075 (Nov25).219→217positions,129original winners retained, no existing loser enlarged. All other supported dates, including Dec1–4, unchanged; compared closed-trade drawdown unchanged. This does not solve every recent red day. [Exact results, intervals, changed trades and source hashes](weak-market-entry-validation-20261205.json). Local report and raw paired runs `.local/weak-market-20261205/`.

Do not repeat the rejected broad version: requiring every5m breakout/reclaim level continuously held gained24691.96375 but displaced8identity-based winners. Do not describe the existing Bank range-edge playbook as a newly profitable strategy: balanced-regime and local-rotation trials each hadZEROportfolio effect on all19Bank attempts, and their source was removed. Current-context retrospective association (148regular entries with retained direction+localrotation,−83973.99, including72winners) is NOT an executable filter or saved-P&L claim. The tests support a specific setup-invalidation correction, not blanket tightening or banning chop. No deployment, risk/recorder change or automatic future job in this follow-up.

| Existing component | Current capability | Research finding |
|---|---|---|
| `Regime/MarketRegimeEngine.cs` | Gap, trend, range, compression and high-volatility states; used by Nifty automation | One mutually exclusive state mixes volatility and direction. Thresholds include fixed percentages. It has no state-transition memory. Documentation describing it as unhosted is stale. |
| `Strategies/MarketStructureQualityAnalyzer.cs` | Efficiency, direction flips, VWAP crossings, swing quality, extension and room | Useful ingredients already exist. Some labels depend on candidate direction/location, so they are not a pure market classification. |
| `Execution/MarketDecisionResearchV2.cs` | `MarketStateRouterV2`, persistent-trend override, range/chop/compression/expansion labels, range playbook | Do not duplicate these. The router is stateless and combines maturity, volatility and direction in one label. |
| `Execution/PersistentDirectionalThesisV1.cs` | Directional persistence, different establishment/retention thresholds, structural invalidation, continuation entry windows | Existing anti-flapping mechanism should be reused. Sensex uses the thesis for entries; Nifty also records shadow evidence. |
| `Strategies/MultiTimeframeDecisionPolicy.cs` | 1/5/15-minute consensus and opposition checks | Aggregation can include an incomplete higher-timeframe bucket. This is not future leakage, but a provisional bucket can change before close. Explicitly distinguish provisional from completed evidence. |
| `Execution/MiddayChopConfirmationPolicy.cs` | Range-like detection and completed five-minute confirmation | Despite the name, it is already used beyond a midday-only window. It correctly requires complete, contiguous five-minute buckets. No new 10:30 gate is needed. |
| `Strategies/IndexMomentumBreakoutPolicy.cs` and Bank pre-quote gates | Efficiency/flips, EMA separation, impulse, range escape, location and chop checks | Bank Nifty does not use the same V2 routing path as Sensex. A shared context must preserve its specific admission rules rather than copy Sensex's thresholds wholesale. |
| `Execution/HistoricalSessionRegimeClassifier.cs` | Retrospective session classification for reporting | All 15 complete, nonflat index-days in the available 11/12/13/16/17 November chart sample classify as Range. That includes Bank Nifty's approximately 1% rise on 17 November. This classification is not a useful sole benchmark for trend-versus-chop research. It is not itself the live entry blocker. |

Both structure analyzers compare previous closes with the **current** VWAP when counting crossings. That describes oscillation around today's current benchmark, not crossings of VWAP as it evolved. If the intended feature is historical VWAP interaction, store/use contemporaneous VWAP values and name the two features differently. This is a semantic concern, not evidence that every such crossing caused a loss.

Nifty's entry-chain consistency policy can intentionally reinterpret a generic chop/exhaustion label after a separately validated entry. Eliminating that exception blindly would repeat the false-blocking problem. Record the reason for an override in the shared context instead.

## Historical evidence and scope

Inputs are the existing production-backed exports and quote archives under `D:/AlgoTrading/.tools/setup-boundary-20261118`:

- `chart-inputs.json`; Daily Analysis ledgers for 12, 13, 17 and 18 November; existing quote shards.
- 65 closed regular trades have matching pre-entry chart history: Nifty 11, Bank Nifty 27, Sensex 27. Hero Zero, expansion pairs and additions are outside this entry study.
- 18 November's shared chart snapshot ends around 14:27 IST. It is not a full-day comparison. The additional late Nifty entry has replay output but is excluded from the common classification cohort.
- 10 November's flat placeholder series was excluded. The 16 November no-trade session coincided with the documented authentication outage; it is not evidence of profitable chop avoidance.
- Features use only candles closed by each decision time. Five-minute study features require complete contiguous buckets. The provider-native chart exports are not independently certified original engine receipts; this is a causal reconstruction, not exact historical decision parity.

The existing `EntryRunnerReplayStudy --recorded-entries` was run for all three markets on 12/13/17/18 November. It calls `HistoricalPortfolioReplay` and the production-shared exit adapters. Results are saved as `regime-research-current-{12,13,17,18}.json` and `regime-research-current-sensex-{12,13,17,18}.json` in the same evidence directory.

Of 66 seeded entries, 52 produced supported modeled exits: Nifty 9, Bank Nifty 24, Sensex 19. Fourteen executions remain unresolved by the supplied books. The common classification comparison contains **51 supported paths**, excluding the late Nifty entry outside the shared feature history.

Entries retain the actual entry price/time/units. Exits use reconstructed 10% initial stop/target, supplied regime/settings, observed backup books, 0.05% modeled exit slippage and modeled exchange costs. A reported entry-gate result is separate from the seeded exit simulation. These results do **not** represent a fresh full-session run of all current entry rules. Skipping entries does not simulate replacement entries, shared capital or changed re-entry sequencing. No unresolved execution is assigned a verified P&L.

## Candidate admission screens

These deliberately simple comparisons test whether common regime filters add value before considering a larger system. They were calculated outside production source; no experimental policies or disabled flags were added.

- Efficiency screen: block when the latest 20 one-minute closes have efficiency below 0.25.
- ADX screen: block when session-reset Wilder ADX14 is available and below 20. Missing warmup values are not treated as zero.
- CHOP screen: block when CHOP14 exceeds the conventional 61.8 threshold.
- Two-scale confirmed-chop screen: fast noise requires at least 12 bars, 20-close efficiency at most 0.25, nonzero direction-flip fraction at least 0.50 and adjacent candle overlap at least 0.40. A completed five-minute trend anchor takes precedence when its recent up-to-six closes have efficiency at least 0.45, with at least four buckets, and agree with session EMA9/21. Require two consecutive observations before changing state. Exempt existing range-edge/rejection-reversal strategies from the chop admission block. These are research parameters, not production settings.

### Same 51 supported modeled paths, after costs

| Admission screen | Net without screen | Net after screen | Difference | Profitable paths blocked |
|---|---:|---:|---:|---:|
| Efficiency below 0.25 | ₹13,095.46 | ₹4,489.70 | −₹8,605.76 | 10 |
| ADX below 20 | ₹13,095.46 | ₹7,864.40 | −₹5,231.06 | 11 |
| CHOP above 61.8 | ₹13,095.46 | ₹13,095.46 | ₹0.00 | 0; no entries affected |
| Two-scale confirmed chop | ₹13,095.46 | ₹8,860.59 | −₹4,234.87 | 1 |

CHOP's lack of effect is not proof that it is useless at every timeframe. It demonstrates no admission value at this conventional setting on these entries. These losses reject the tested blanket screens, not all possible uses of ADX or efficiency as contextual features.

### ADX screen separately by market

| Market | Supported paths | Net without screen | Net after screen | Difference |
|---|---:|---:|---:|---:|
| Nifty | 8 | ₹6,268.28 | ₹4,403.94 | −₹1,864.35 |
| Bank Nifty | 24 | ₹10,739.01 | ₹9,676.62 | −₹1,062.39 |
| Sensex | 19 | −₹3,911.83 | −₹6,216.16 | −₹2,304.33 |

### Directional opportunities versus loss-heavy sessions

| Date | Supported paths | Net without ADX screen | Net with ADX screen | Difference |
|---|---:|---:|---:|---:|
| 12 November | 11 | −₹5,092.80 | ₹3,035.45 | +₹8,128.26 |
| 13 November | 4 | −₹21,000.84 | −₹18,704.15 | +₹2,296.69 |
| 17 November | 21 | ₹40,180.19 | ₹19,791.94 | **−₹20,388.24** |
| 18 November, partial | 15 | −₹991.08 | ₹3,741.15 | +₹4,732.23 |

Totals/differences use unrounded values; displayed rounded cells can differ by one paise. These are selected path cohorts, not the day's actual account totals. In particular, the 17 November opportunity-rich session would lose about half its modeled net under the ADX screen. Bank Nifty had a strong upward session; Nifty and Sensex also contained mixed intraday legs, so this is not a claim that all three were uninterrupted trend days.

The Nifty 17 November 09:49 entry had ADX about 15.82. The ADX filter rejects it despite actual net profit of ₹17,895.06 and modeled net of ₹13,827.22. Low ADX is not sufficient evidence that an emerging move should be refused.

### Why actual-ledger deletion alone can mislead

Deleting ADX-blocked trades from the 65 recorded outcomes appears to improve total net by ₹34,770.40. Applying the same screen to the common supported modeled exits instead worsens net by ₹5,231.06. Different exits, support coverage and historical policy versions change the answer. Neither calculation can stand in for a complete current-policy versus proposed-policy portfolio run.

The confirmed-chop screen appears to save ₹11,856.31 in recorded-outcome deletion, but:

| Removed trade | Actual net | Modeled net | Interpretation |
|---|---:|---:|---|
| Bank Nifty 12 Nov 12:05 PE | +₹6,463.10 | +₹6,561.56 | Missed winner |
| Bank Nifty 12 Nov 14:52 CE | −₹4,339.48 | −₹2,326.69 | Avoided loss |
| Bank Nifty 13 Nov 10:35 CE | −₹4,450.04 | Unresolved | Recorded loss, not verified modeled saving |
| Sensex 12 Nov 13:24 PE | −₹9,529.89 | Unresolved | Already rejected by the latest Sensex gate; not a new benefit |

On supported paths this candidate sacrifices ₹6,561.56 to avoid ₹2,326.69: net worse by ₹4,234.87. It must not be promoted as a proven improvement.

### Drawdowns and transitions

Recorded closed-trade equity drawdown, resetting at the start of each date, is below. This is an actual-ledger deletion diagnostic, **not** intratrade mark-to-market or a replacement-entry portfolio drawdown.

| Date | Original closed-trade drawdown | After ADX deletion | After confirmed-chop deletion |
|---|---:|---:|---:|
| 12 Nov | ₹23,485.56 | ₹19,670.47 | ₹24,806.33 |
| 13 Nov | ₹35,510.74 | ₹22,021.97 | ₹31,060.70 |
| 17 Nov | ₹10,885.58 | ₹10,885.58 | ₹10,885.58 |
| 18 Nov, partial | ₹37,887.97 | ₹14,119.50 | ₹37,887.97 |

Across 15 index-date traces on 11/12/13/17/18 November, the simple two-observation persistence rule reduces state changes from 476 to 388, only 18.5%. It still switches 18–40 times per index-session. That is insufficient as an anti-flapping solution. Reuse the structural memory and asymmetric thresholds already in `PersistentDirectionalThesisV1` instead of adding a generic two-candle delay.

The prototype produces its first trend classification between 09:36 and 09:51 in these traces; those timestamps are availability, not demonstrated classification accuracy. Bank Nifty 13 November first reaches confirmed chop at 10:35; other markets sometimes do so much later or never. It therefore does not establish reliable early identification of every loss-prone session.

The 65 entry-time labels include 35 trend, 24 transition, four chop, one range and one unknown. Only one entry has the study's short/long ATR expansion ratio above 1.45. Balanced-range and volatile cohorts are too sparse for a four-regime profitability claim. A full confusion matrix requires separately specified evaluation labels; using the proposed classifier's own labels as ground truth would be circular. Missed profitable trades and switching frequency are measured above instead.

## Recommended design

### One causal context per index

Extend existing components into a versioned, persisted context consumed by entry selection, entry admission, position management and replay. Do not create another independent veto after the strategy has already approved an entry.

Maintain separate fields:

1. **Directional structure:** up, down, balanced or transition/unknown, with the active structural boundary and thesis age.
2. **Volatility:** compression, normal expansion or shock. A volatile upward trend remains an upward trend.
3. **Entry readiness:** continuation, confirmed retest, range-edge rejection, unresolved breakout or poor location. This is candidate-specific; a valid trend is not permission to buy every extension.
4. **Execution/data quality:** fresh executable option prices/depth, spread and feed provenance. A stale feed must never be interpreted as a quiet market.

Store inputs, closed-bucket timestamps, feature availability, state age, transition reason, strategy eligibility and policy version. Label scores as scores until probability calibration is demonstrated. Current score values such as 0.58 are not a measured 58% success probability.

### Fast evidence without premature trend reversal

Use one-minute structure and failed-break/retest evidence for early entry readiness; use fully completed five-minute structure as the slower trend anchor. Update on every completed observation, not at 10:30. Preserve the existing warmup/entry rules while the new context is observational.

A normal pullback can move entry readiness to Waiting while the directional thesis remains intact. Switch the thesis only on the existing structural invalidation plus persistent contrary evidence. A large ATR-normalized extension marks entry risk, not an automatic reversal or exit. Keep hard stops, sizing, partials and profit protection unchanged during the first routing comparison.

### Strategy suitability

| Condition | Preferred existing behavior | What must not happen |
|---|---|---|
| Established directional trend | Existing breakout-retest, VWAP/EMA pullback and compact continuation; preserve runner eligibility | Refuse a valid emerging trend solely because ADX is low; convert a pullback into an automatic trend reversal |
| Balanced, sufficiently wide range | Existing range-edge rejection/VWAP-rejection candidates, with confirmed rejection and cost-adjusted room | Buy in the middle of the range or repeatedly chase its first boundary touch |
| Compression | Retain the setup and wait for accepted expansion/retest using existing confirmation | Treat low volatility as permanent no-trade, or buy an unaccepted first spike |
| Noisy, repeatedly failing structure | Withhold generic momentum entries until an existing structural acceptance/retest condition is met | Force a range strategy into random movement merely to maintain trade frequency |
| Volatile directional move | Apply directional strategy and unchanged execution/risk controls | Treat volatility alone as chop |
| Transition | Select only setups supported by new local structure, with the old thesis explicitly invalidated when applicable | Immediately flip CE/PE on every fast indicator crossover |

Sensex already has a range playbook; the sample contains only one actual range-edge trade, net −₹359.01. Non-trending profitability is not established. Test that playbook first rather than add option-selling strategies, which would change the product's execution and risk model. Keep expiry-specialty/Hero Zero logic separate unless explicitly included in a later study.

Use the same context contract across all three, but retain index-specific strategy selection and calibrate differences only when supported by evidence. Nifty's current entry-chain exceptions, Bank Nifty's momentum/location gates and Sensex's local-resumption/re-entry guards are not interchangeable.

## Indicator selection and outside research

- **Structure, efficiency, directional persistence and ATR normalization:** reuse existing calculations as contextual features. The tested efficiency veto worsened modeled results; it should not become a standalone prohibition.
- **ADX/DMI:** optional corroboration of strength/direction, not a mandatory entry floor. Wilder's original interpretation does not demonstrate profitability on our option trades. The official calculation requires smoothing directional movement and then DX; a cold-start five-minute ADX14 needs approximately 28 bars, about 11:35, much too late as the sole opening classifier. [TradingView ADX documentation](https://www.tradingview.com/support/solutions/43000589099-average-directional-index-adx/).
- **CHOP:** a nondirectional measure, not a reversal forecast. Its conventional 61.8 setting changed no entry in this sample. Do not add it as another gate without incremental value. [TradingView CHOP documentation](https://www.tradingview.com/support/solutions/43000501980-choppiness-index-chop/).
- **VWAP interaction and candle overlap:** plausible contextual inputs, but overlapping formulations are correlated. Test each against the existing feature set rather than count several correlated indicators as independent confirmation.
- **Volume/futures confirmation:** use timestamp-aligned futures observations, not zero cash-index volume. Distinguish missing volume from low volume. Existing relative-volume checks already serve this purpose; their incremental contribution must be tested separately before adding or loosening them.
- **HMM/ML:** not the first implementation. Four traded research dates, repeatedly inspected for earlier fixes, are not sufficient to justify a fitted high-dimensional regime model or a claimed out-of-sample result.

Repeatedly trying thresholds on the same losing sessions selects favorable accidents. Freeze a small candidate set, split evaluation by whole dates and preserve an untouched chronological test period. Do not randomly split neighboring minutes. [Bailey et al., The Probability of Backtest Overfitting](https://www.davidhbailey.com/dhbpapers/backtest-prob.pdf).

## What would establish an improvement

The next implementation decision should be a bounded shared-context/routing experiment, not a bundle of new stops and indicators. Required comparison:

1. Freeze the current policy/configuration as baseline. Run complete chronological entries, exits and re-entries with shared capital on the same supported interval/universe; do not use actual-entry seeding as the final answer.
2. Record market context independently at every decision using only contemporaneously available observations. Evaluate both day-level character and changing intraday segments; use a separate, documented retrospective labeling rule only for evaluation, never as an input.
3. Separate Nifty, Sensex and Bank Nifty, and separate trend, balanced range, chop, volatility and transitions. Volatility is an overlapping axis, not a fourth mutually exclusive direction.
4. Measure after-cost net, mark-to-market drawdown, largest-winner retention, blocked profitable opportunities, replacement-entry losses, adverse/favorable excursion, false trend starts, transition delay, time in unknown and state changes. Supply counts and coverage with each metric.
5. Remove one feature at a time to measure its incremental value. Preserve existing safety controls and do not credit losses already removed by deployed fixes.
6. Reject a candidate if chop savings depend on materially sacrificing directional profits. Set the acceptable trend-retention trade-off before examining the final holdout, not after seeing its winners.

**Bottom line:** the system already has much of the required intelligence. The most defensible next design is consistent multi-timescale context and strategy routing, with separate volatility and entry readiness. The measured blanket filters are not suitable for deployment. A profitable adaptive replacement policy, balanced-range profitability and full four-regime portfolio comparison remain unproven; no code or deployment has been changed to imply otherwise.

## Living trading knowledge base — 4 December 2026

Purpose: retain what actual trades, previous changes and external research establish, including negative results. This is a seed/index into existing evidence, not a completed classification of every historical trade. The current all-three entry-consistency implementation and all-available-session comparison remain a separate active task; no new strategy change or benefit is established by this documentation.

### Evidence levels and decision record

Keep three labels distinct: external finding/hypothesis; observed local failure; locally tested policy result. Each pattern/change needs its market, regime, first actionable timestamp, actual entry timestamp and route, contemporaneous inputs, policy/build/configuration identity, supported replay interval, baseline parity status, after-cost daily difference, replacements, winners missed and adverse cases. Record implemented/tested/deployed/operationally verified separately. Link evidence rather than copy numbers across changing baselines. Keep rejected findings, not rejected executable code.

| Knowledge | Evidence and scope | Decision |
|---|---|---|
| More breakout confirmation can worsen timing rather than cure weak entries. | The rejected Nov26 Bank low-efficiency/high-flip confirmation candidate displaced five modeled winners and introduced replacement losses; completed exploratory windows worsened by 19,433.67 after modeled costs. The original study has causal-universe/partial-window qualifications. [Full comparison and replacements](entry-and-replay-audit-2026-11-26.md). | Rejected candidate, not production logic. Do not repeat it as a new improvement or call removed-loser totals savings. |
| A seemingly sensible Sensex location restriction can lose more than it saves. | The same study's controlled-pullback candidate worsened modeled completed windows by 241.35 and cut Nov17's winner. Not actual-ledger parity. [Evidence](entry-and-replay-audit-2026-11-26.md). | Candidate removed; do not restore as an untested filter. |
| Targeted route consistency is different from a blanket momentum ban. | Dec4 accepted Nifty unreset-impulse and Sensex rejection/reclaim changes: original-policy replay independently matched all 11 actual positions. Combined counterfactual net -8,601.31 to +12,169.61, difference +20,770.92 after costs; this is modeled benefit, not realized money. Original Nifty 14:56 winner +4,075.36 was missed; two replacement Nifty trades net +2,818.52. [Detailed evidence](entry-path-reviews/full-day-replay-20261204.json). | User explicitly accepted this trade-off. It is part of the current main baseline, not a new gain to credit to subsequent work. Deployment was dispatched; operational completion has not been inspected here. |
| Runtime delay can also make a timely setup late. | Dec4 exact input journals established serial cross-market waits in the old Sensex/Bank scheduler; new independent lanes and acquisition timestamps were tested. [Handover engineering evidence](handover.md). | Distinguish selection/confirmation delay from quote, database and submission delay. Do not try to repair infrastructure latency by tightening strategy thresholds. No financial improvement inferred from unit tests. |

### External research reviewed, not directly imported as trading rules

- [Osler, Currency Orders and Exchange-Rate Dynamics, New York Fed SR125](https://www.newyorkfed.org/research/staff_reports/sr125): evidence from a foreign-exchange dealing bank links clustered stop/take-profit orders to reversals near levels and acceleration after crossings. Relevance: test rejection versus accepted breakout, not a universal fade of resistance. Its FX results do not validate an Indian index-option rule.
- [Osler, Stop-Loss Orders and Price Cascades, New York Fed SR150](https://www.newyorkfed.org/research/staff_reports/sr150.html): stop clusters can contribute to self-reinforcing price moves. This does not establish that a particular pullback deliberately targeted our stop, nor that every stop sweep should be bought.
- [Lo, Mamaysky and Wang, Foundations of Technical Analysis](https://stuff.mit.edu/people/wangj/pap/LoMamayskyWang00.pdf): systematic pattern recognition found incremental information in some patterns in historical US equities. Use explicit causal pattern definitions, not hindsight candle descriptions or a claim of profitable Indian option execution.
- [Bailey et al., The Probability of Backtest Overfitting](https://www.davidhbailey.com/dhbpapers/backtest-prob.pdf): searching many variations on the same history creates selection risk. Retain attempted/rejected variants and evaluate chronological unseen/forward sessions; repeatedly inspected dates are not an untouched holdout.

### Research questions for the authorized entry-consistency work

1. Does every route consume the same as-of setup identity, direction, originating evidence and invalidation? Can an alternate route relabel an already stale setup without new evidence?
2. Was the move first actionable earlier, or was required evidence genuinely unavailable? Separate thesis direction, setup readiness and execution freshness; track loss of room without automatically betting against the move.
3. Does a pullback provide new acceptance/reclaim evidence, or merely a brief bounce within rejection? Compare accepted continuation, failed breakout and structural reversal separately, without widening hard stops.
4. Does a decision remain valid after quote acquisition/provider changes or a new completed candle? Production and historical adapters must use the same causal decision contract.
5. Across every available market/date and supported partial interval, what are the after-cost net change, replacements, delays, missed winners and enlarged losers? Keep Nifty, Sensex and Bank results separate; external plausibility cannot substitute for these measurements.

No automatic web ingestion, live AI supervisor, extra entry filter, risk change or deployment is implemented by this knowledge-base update.

### Completed local entry-consistency comparison — 4 December follow-through

Current baseline: main `d2d7e55`, including the previously accepted Nifty/Sensex changes. Their earlier +20,770.92 result is NOT counted again. No deployment.

- **Shared correction, all three:** earlier candles can no longer become a claimed pullback solely because a later trigger moved the EMA/ATR reference. Each earlier candle uses its own completed prefix. Existing thresholds, stops, sizes, partials and profit protection are unchanged. Bank's targeted retry/opportunity rules remain intact. This corrects a demonstrated classification defect; it does not establish additional Bank/Sensex P&L.
- **Nifty only:** production and historical adapters call the same `EvaluateNifty` entry policy, using the already existing pre-trigger extension calculation rather than allowing the trigger to move its own reference. The continuation ceiling stays 1.25ATR. No blanket morning/chop restriction or new indicator.
- **Sensex evidence correction:** persist one decision snapshot AFTER final route selection. Previously a non-null preliminary momentum candidate could remain in the snapshot after a different route took ownership, while a null preliminary candidate could cause a duplicate snapshot when filled. Actual selected strategy/direction/confidence/reasons are now recorded consistently. This is descriptive, not a new admission rule.
- **Rejected:** applying pre-trigger extension globally to Sensex/Bank. It delayed/replaced winners; e.g. SensexNov11's14:20 winner1,146.40 became a14:22 winner638.12, and BankNov20 modeled net9,816.73 became-7,044.77. The global-default change is removed; no rejected flag or disabled candidate remains in source.

Replay inventory: all locally available dated quote archives, **17 dates November9–December4**, including late-start Nov9/Nov23 windows rather than treating absent opening catalogs as healthy zero-trade days.57 paired attempts:29 completed modeled windows,21 common completed-trade prefixes and7 unsupported attempts. Unsupported attempts are excluded, not counted as zero-profit evidence. Dates beforeNov9 have no qualifying option-book execution comparison in the retained corpus; this is not an October26–December4 full-actual-trade reproduction. Native spot/futures-volume inputs, identical dated contract/quantity/fee settings, causal opening-observed catalog; source gaps stop uncertain execution. No missing data is fabricated.

The reusable `--compare-entry-studies` tool checks identical input keys/settings/universe/windows, includes replacement trades and changed fills, and moves both incomplete runs back to the same flat portfolio boundary.100 independent checks against the original serialized completed-position amounts reconcile exactly. [Every market/date, interval, fill and source hash](entry-consistency-replay-20261204.json).

| Market | Paired supported-window net before | After | After-cost difference | Original winners missed/reduced |
|---|---:|---:|---:|---:|
| Nifty | -10,322.26 | -837.24 | +9,485.02 | 0 |
| Sensex | -3,910.89 | -3,910.89 | 0.00 | 0 |
| Bank Nifty | +54,726.53 | +54,726.53 | 0.00 | 0 |
| Compared cohort | +40,493.39 | +49,978.40 | +9,485.02 | 0 |

These are paired modeled window totals, NOT the actual account/session ledger or a profit forecast.130 baseline winners retained unchanged; no existing matched loser enlarged.223 before positions,222 after positions. Exact decimal sums are retained in JSON; displayed totals are rounded independently.

Changed trades, after costs:
- Nov25 Nifty14:41 25750PE: baseline-8,969.635; avoided entirely. That day's two existing winners+9,613.50/+7,587.49 retained; no replacement. Day Nifty8,231.35875→17,200.99375.
- Dec3 Nifty12:45 25550PE: baseline-522.76 removed, replaced by12:47 same-contract entry-7.38; improvement+515.38, not522.76. Day Nifty-20,303.84→-19,788.46 in this model; these are NOT the original actual Nifty ledger totals.
- Every other supported market/date comparison is unchanged. Dec4 shared-correction as-observed replay also completed with zero missing entry/exit/partial and exactly the same serialized result as the already accepted current-baseline proposal:11 positions/net12,169.61. That supplementary run preceded the Nifty-only anchor; the final Nifty anchor is separately covered by the native Dec4 comparison (unchanged). Do not call the supplementary run an original-policy actual-ledger match: the prior original-policy11/11 financial parity remains separate evidence.

| Date | Combined supported cohort before | After | Difference |
|---|---:|---:|---:|
| Nov9 | 0.00 | 0.00 | 0.00 |
| Nov11 | +10,078.70 | +10,078.70 | 0.00 |
| Nov12 | +4,042.05 | +4,042.05 | 0.00 |
| Nov13 | +8,745.97 | +8,745.97 | 0.00 |
| Nov17 | +41,436.82 | +41,436.82 | 0.00 |
| Nov18 | -3,447.82 | -3,447.82 | 0.00 |
| Nov19 | +36,897.05 | +36,897.05 | 0.00 |
| Nov20 | +43,388.57 | +43,388.57 | 0.00 |
| Nov23 | +10,099.17 | +10,099.17 | 0.00 |
| Nov25 | -15,698.85 | -6,729.22 | +8,969.64 |
| Nov26 | -19,195.75 | -19,195.75 | 0.00 |
| Nov27 | -50,336.77 | -50,336.77 | 0.00 |
| Nov30 | -10,956.27 | -10,956.27 | 0.00 |
| Dec1 | -3,001.25 | -3,001.25 | 0.00 |
| Dec2 | -18,289.56 | -18,289.56 | 0.00 |
| Dec3 | +419.14 | +934.52 | +515.38 |
| Dec4 | +6,312.17 | +6,312.17 | 0.00 |

Rows mix complete and common-prefix windows, not certified full-day totals; exact per-market intervals and unsupported attempts are in the linked JSON. The November9 zero is only a compared late supported window, not a whole-day zero-trade claim. Earlier unavailable option-book dates are not silently relabeled as completed replays.

### Additional Sensex/Bank entry research — no qualifying improvement retained

Decision at the end of that earlier phase: no additional financial improvement had qualified. The subsequent earlier-body-reclaim work below supersedes that unresolved outcome. No deployment; do not credit the previous Nifty benefit to the Sensex/Bank follow-up.

The frozen baseline contains that previous local work. Every retained dated option-book input was tried:17dates Nov9–Dec4,38market/window attempts including the late Nov9/Nov23 windows. The final route trial has33supported comparisons (14completed modeled windows,19common flat completed-position prefixes);5unsupported attempts are excluded.166positions,100baseline winners. Before/after financials are modeled on identical dated settings, recorded books and costs, not the original ledger or certified full-day/month totals. No qualifying earlier option-book execution input is present in this retained corpus.

| Tested change | Own matched baseline → candidate, after costs | Winner/replacement evidence | Decision |
|---|---:|---|---|
| Require a causally completed session pullback for the non-Nifty paths | 49,397.239 →45,810.845; **-3,586.394** | 8original winners displaced;15replacement positions included | Rejected/removed |
| Combine the existing extended-trigger budget with mature-move/older-level room | 49,856.36725 →47,952.9695; **-1,903.39775** | 6original winners displaced/delayed;7replacement positions included | Rejected/removed |
| Retain failed-breakout rebuild permission only while its level stays held | 50,815.64525 →50,815.64525; **0** | No financial changes | Trial removed; no improvement claimed |
| Align opposing-entry chop/freshness definitions | 50,815.64525 →50,815.64525; **0** | No financial changes | Trial removed; no improvement claimed |
| Prior-candle causal EMA/ATR reference for Sensex controlled pullbacks; existing Bank failed-auction guard on primary route | Sensex -3,910.8855 →-3,910.8855; Bank54,726.53075 →54,726.53075; **0** | All166positions/100winners unchanged;0replacements or enlarged matched losers | Trial removed; no improvement claimed |

Different trial baselines reflect different conservative common supported prefixes when execution uncertainty changes; they are NOT additive gains or comparable actual-account balances. Earlier warmed-Sensex-EMA, broad Bank pullback-origin-budget and local-rotation retry trials also damaged directional winners and were removed.

Concrete adverse examples prevent cherry-picking avoided losses:

- Extended-room guard delayed SensexNov11's14:20 PE:1,146.40→638.1175 (-508.2825), and Nov20's11:42 CE:19,438.256→18,093.467 (-1,344.789). The latter still won, but the winner was cut short.
- On BankNov25 it removed a10:41 CE winner5,600.095 and allowed an11:02 CE replacement -5,157.31375: **-10,757.40875**, not a saving.
- BankDec2 improved -14,990.55125→-7,315.75375 under that same candidate: **+7,674.7975**, including its replacement loser -1,396.14125. This positive day does not rescue the candidate's winner damage elsewhere.

The final zero-effect trial's complete daily inputs, intervals, module hashes, before/after positions and accounting are retained in [paired replay evidence](sensex-bank-entry-candidate-replay-20261204.json). Independently comparing complete serialized result objects found0differences in all38attempts, not merely offsetting positive/negative totals. Raw rejected packages/comparisons remain under `.local/sb-entry-20261204/`; no rejected executable code, candidate flags/tests or temporary diagnostic fields remain in the release worktree. Final retained-source unit suite1293/1293passes; strategies/risk/recorder were not deployed or changed by these rejected trials.

### Earlier completed-pullback entries — retained locally, not deployed

**Result: +9,345.6925 after modeled costs in matched supported windows, with no compared winner reduced or lost and no compared loser enlarged.** This is additional to the current LOCAL baseline, not a recomputation of the actual account. The previous Nifty improvement and already deployed changes are not credited again.

Implemented an additive earlier entry, not a new veto of existing trades. The current fast continuation requires a completed close through the preceding candle's wick. A new body-reclaim opportunity can act earlier when:

1. EMA direction and price progress already existed BEFORE the counter-colour pullback.
2. The pullback holds the existing four-bar structural extreme, and the resumption does not make a new adverse extreme.
3. A completed candle reclaims the counter-colour candle's entire body. No unfinished-candle anticipation.
4. The existing1.25ATR pre-trigger extension/VWAP budget and every downstream admission, liquidity, cooldown, stop, sizing and protection rule still pass.

Both selectors try this only AFTER existing candidates are absent. Bank retains its existing failed-auction, freshness and shared-context gates and position strategy. Sensex permits this weaker, earlier confirmation only outside the existing range-like classification and within the existing1.5ATR EMA9 extension budget. In choppy/extended Sensex conditions its normal confirmed routes remain available. Nifty does not call the new method; its previous fix is preserved. No exit/risk/recorder/live-switch changes.

#### All available dated inputs and after-cost outcome

Final frozen policy was replayed on all17retained dated option-book inputs Nov9–Dec4, including late Nov9/Nov23 windows:38paired attempts,33supported comparisons =13completed modeled windows +20common flat completed-position prefixes;5unsupported attempts are excluded. These are native-bar current-policy simulations, not original-ledger financial parity. [Every dated interval, original/candidate position, winner match and module/input identity](earlier-sensex-bank-entry-verified-20261204.json).

| Market | Matched-window baseline net | New net | After-cost improvement |
|---|---:|---:|---:|
| Bank Nifty | 56,518.761 | 64,858.316 | **+8,339.555** |
| Sensex | -3,910.8855 | -2,904.748 | **+1,006.1375** |
| Compared cohort | 52,607.8755 | 61,953.568 | **+9,345.6925** |

162baseline positions→163new positions. All98compared baseline winners retain at least their original net:95same-entry winners unchanged,3uniquely matched same-contract winners enter earlier with higher net. All64compared losers remain unchanged. No losing trade was simply excluded to manufacture a benefit; direct losses avoided=0. One additional winning trade contributes7,269.355 and the three earlier winners contribute2,076.3375. The comparator deliberately still lists the3different-entry winners under identity-based`MissedWinners`; the final report adds explicit`EarlierWinnerReplacements`,`UnmatchedWinners`(0),`ReducedSameEntryWinners`(0) and`WinnersPreserved`(98), rather than hiding raw accounting. Unique matching rejects lower net, different size and ambiguous one-to-many assignments;7accounting tests PASS after the full strategy suite.

| Trade / actual modeled fill times IST | Original net | New net | Difference |
|---|---:|---:|---:|
| BankNov11 61100PE, added fill12:24:13 | No position | +7,269.355 | +7,269.355 |
| BankNov17 61900CE,09:45:06→09:44:24 | +4,296.01825 | +4,298.98575 | +2.9675 |
| BankDec3 63300PE,11:46:35→11:41:19 | +4,530.51375 | +5,597.74625 | +1,067.2325 |
| SensexNov17 82700PE,14:46:06→14:45:02 | +1,191.005 | +2,197.1425 | +1,006.1375 |

The added BankNov11 opportunity was decided12:23, admitted12:23:03, and fills only12:24:13 when the model finds full displayed liquidity. Its7,637.145 gross minus367.79 modeled costs gives7,269.355 net. Do not portray its decision time as an immediate broker fill or the cohort as actual booked money.

| Date | Sensex net change | Bank Nifty net change |
|---|---:|---:|
| Nov9 | 0, late supported prefix only | Unsupported |
| Nov11 | 0 | +7,269.355 |
| Nov12 | 0 | 0 |
| Nov13 | 0 | 0 |
| Nov17 | +1,006.1375 | +2.9675 |
| Nov18 | 0 | 0 |
| Nov19 | 0 | 0 |
| Nov20 | 0 | 0 |
| Nov23 | 0, late supported prefix only | 0, late supported prefix only |
| Nov25 | 0 | 0 |
| Nov26 | 0 | 0 |
| Nov27 | 0 | 0 |
| Nov30 | 0 | 0 |
| Dec1 | 0 | 0 |
| Dec2 | 0 | 0 |
| Dec3 | 0 | +1,067.2325 |
| Dec4 | 0 | 0 |

The BankDec3 candidate later opens a12:04PE whose12:19exit is unsupported; BOTH arms are conservatively clipped before that position. Its later tail is outside this winner-preservation result, not silently counted as saved profit. This changes that date's compared baseline to5,420.81325, not its old full modeled3,628.583; never subtract unequal windows. The previous zero-effect cohort had166positions/14full windows; this cohort has162baseline positions/13full windows because the common boundary changes. Exact intervals in JSON control the totals; a zero above does not certify a whole missing/uncertain session. These development dates are not an untouched out-of-sample holdout.

#### Verification and disposition

- Independent exact-decimal audit reconciled325original/candidate gross-cost-net identities, all33source position sums, total difference,98winners and64unchanged losers. Earlier replacements require the same contract/strategy/original size, an earlier entry overlapping the old opportunity, and at least the old net; each match is unique.
- Final source Application SHA256`7813A69FAF0A47D7FFD659D58C38FE84F56997D8ECCBF0C377C2E720B3EA4641` equals the frozen final replay module. Full1311unit tests PASS, including18mirrored new pattern/routing/chop/budget/active-position tests;38affected entry/risk/protection/market contracts PASS. Complete NiftyNov25 andDec3 serialized result objects remain exactly unchanged.
- Rejected broad-body variants are not separate retained branches/flags. The first variant added Sensex losses2,023.2575 and4,436.7825; the retained Sensex readiness uses existing chop and extension definitions to reject those NEW weaker confirmations without vetoing old entries. Earlier failed filter experiments remain evidence only. Existing diagnostic now explicitly supports native context timelines without a ledger (`ledgerAvailable:false`), verified on allthree markets forNov11/13/17, with no fabricated trade records.
- **Implemented and tested locally; no commit/push/deployment or production mutation.** No operational or future-session profitability claim. Retained raw final runs/packages/tests: `.local/sb-entry-20261204/qualified-body*`.
