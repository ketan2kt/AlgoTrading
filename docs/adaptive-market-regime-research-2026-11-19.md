# Adaptive market regime intelligence research

Research date: 19 November 2026. Source revision: `66dffb9f332f9dca5b1134a06a9e74a5095dc941`. Research only; no trading, risk, recorder, settings or deployment changes.

## Decision

Build on the existing market-state router and persistent directional thesis rather than add another blanket chop filter. Separate **directional structure**, **volatility**, **entry readiness** and **data quality**. Use the resulting context to select existing strategies, not to automatically close a winner when a short-window indicator weakens.

The historical tests do not establish a profitable new regime policy. They do establish why a generic ADX/efficiency gate is a poor implementation choice: apparent savings on losing days can erase large directional winners. The recommended architecture is a design proposal, not a claimed after-cost improvement.

## What exists and what needs reconciling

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
