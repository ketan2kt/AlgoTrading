# Separate swing opportunity scanner and historical results

The figures below are the original scanner baseline. The subsequent Bank Nifty and Sensex entry refinement and its full before/after comparison are in [Swing entry resilience](swing-entry-resilience-2026-11-29.md).

The scanner is implemented locally for Nifty, Bank Nifty and Sensex. It looks for early multiday directional opportunities independently of the intraday engine. Existing entries, exits, stops, profit protection, quantities, broker routing and recording are unchanged. Nothing has been deployed.

The strongest evidence is for Nifty. Bank Nifty and Sensex are profitable in the baseline simulation but turn negative when entry is delayed and execution friction increases. Keep this as an advisory scanner, not an automatic swing-order strategy.

## What is built

- A shared, deterministic scanner using completed daily recovery, range escape and pullback-continuation setups, with optional completed-hourly alignment.
- Separate CE and PE candidates with exact contract identity, expiry, premium capital, prior-session volume and OI, underlying invalidation and nearby resistance or support.
- Premium scenarios showing the underlying level needed for 2x or 3x after seven calendar days, including a volatility-drop scenario. These are zero-carry Black-Scholes reference calculations fitted to the last premium, not quoted IV or return probabilities.
- A standalone historical runner with chronological positions, original-contract pricing, existing NSE/BSE cost calculations, input hashes, full session classifications and failed-trade records.
- A bounded, administrator-only, anti-forgery-protected research API. It accepts supplied historical observations; it does not place orders, call brokers, write positions or run a background collector.

The CLI and API are usable local interfaces. A dashboard screen, scheduled watchlist collection and automated swing execution are not included.

## Historical coverage and method

Official Upstox history supplies 81 index sessions per market from 3 August through 27 November 2026. Each run records all 243 market-date classifications: 60 warm-up observations, 109 with no setup, 54 watchlists and 20 signals without an eligible contract. After the 20-session warm-up, there are 61 evaluated dates for each index. All 74 detected signals are retained in the evidence, including liquidity rejections and signals skipped while another swing position is open.

The input contains 263 sampled contracts, mainly December monthlies plus three nearer-expiry Sensex contracts. It uses currently discoverable contracts with historical observations, not an exhaustive historical expired-contract universe. Contract selection uses only the signal-date premium, volume and OI, but this universe limitation still affects coverage. Selection does not search forward for whichever strike later doubled.

Candidate requirements are 14–120 calendar days to expiry, strike within 2.5% of spot, at least 50 lots of prior-session volume and 10 lots of OI. Ranking is nearest strike, then proximity to 45 days until expiry, then volume. OI measures participation, not bullish or bearish conviction. Hourly alignment and nearby-level room are displayed, not used as additional fitted filters.

The simulation buys one lot on the next supplied index session, using the first positive-volume candle within 30 minutes of the designated entry time. It permits one position per index, with no stacking or contract switching. Research exits use a 30% premium stop, a 2x or 3x target, and a maximum 15-session holding period. These settings apply only to this separate study and do not alter intraday risk controls.

Baseline execution adds 0.5% to entry and subtracts 0.5% from exit, then charges the existing exchange-specific option cost model. Overnight stops fill at the first observed opening price when below the stop. A candle touching both stop and target is uncertain, not a presumed winner. Missing sessions and unresolved positions are excluded from closed P&L and continue occupying their market slot.

All selected paths in the final runs use five-minute or finer option candles, with zero daily-bar fallback sessions. These are candle-modeled results, not bid/ask-depth-verified fills. Sparse intraday trades do not establish continuous executable depth. The 8 November special afternoon session is listed explicitly as unavailable where the normal morning-entry rule cannot enter; it is not silently shifted to another day.

## Net results after costs

All amounts below are modeled closed P&L for one lot per position. They are not actual account profits or improvements to the current intraday engine.

| Market | 2x baseline | 3x target | 2x with later entry and higher friction |
|---|---:|---:|---:|
| Nifty | +₹108,633.86 | +₹94,265.49 | +₹113,829.42 |
| Bank Nifty | +₹83,773.87 | +₹45,297.39 | −₹6,852.91 |
| Sensex | +₹17,289.57 | −₹5,688.17 | −₹14,767.13 |
| **Total closed** | **+₹209,697.30** | **+₹133,874.72** | **+₹92,209.37** |
| Closed-equity drawdown | ₹59,323.12 | ₹45,027.04 | ₹68,554.24 |
| Peak premium capital committed | ₹112,879.09 | ₹122,243.68 | ₹136,741.63 |

The stress run enters at or after 09:20 and applies 1% friction each way. It reruns the whole position sequence: changed exits can permit or prevent subsequent entries. It is not simply a fee deduction from the same trades. Open and missing-data positions also differ between runs, so the table does not establish a complete-portfolio optimum for 2x versus 3x.

Baseline: 17 closed trades, nine winners and eight losers; two open positions and one missing-session outcome. The open positions have separate liquidation estimates of +₹6,275.29 for Nifty and −₹3,824.64 for Bank Nifty. These are not included in the ₹209,697.30 closed result. Sensex's 23 November 83900CE path stops at the missing 25 November option session and contributes no invented profit or loss.

## Failed setups and gains are both included

| Entry | Market and contract | Outcome | Net after costs |
|---|---|---|---:|
| 1 Sep | Bank Nifty 57000CE Dec29 | Stop | −₹24,599.57 |
| 3 Sep | Nifty 24000PE Dec29 | 2x target | +₹25,735.63 |
| 16 Sep | Nifty 23000PE Dec29 | Stop | −₹7,435.06 |
| 23 Sep | Bank Nifty 55500PE Dec29 | 2x target | +₹19,567.80 |
| 25 Sep | Nifty 23000PE Dec29 | 2x target | +₹24,808.38 |
| 29 Sep | Bank Nifty 54000PE Dec29 | Stop | −₹8,447.63 |
| 5 Oct | Nifty 22400PE Dec29 | Gap stop | −₹8,054.23 |
| 14 Oct | Bank Nifty 55500CE Dec29 | Stop | −₹16,466.53 |
| 16 Oct | Nifty 23000CE Dec29 | Stop | −₹14,801.99 |
| 26 Oct | Bank Nifty 54500PE Dec29 | Stop | −₹11,552.75 |
| 30 Oct | Nifty 22950CE Dec29 | 2x target | +₹41,286.46 |
| 4 Nov | Bank Nifty 55500CE Dec29 | 2x target | +₹43,044.87 |
| 5 Nov | Nifty 23950CE Dec29 | 2x target | +₹47,094.68 |
| 6 Nov | Bank Nifty 57800CE Dec29 | 2x target | +₹38,588.41 |
| 12 Nov | Bank Nifty 60800CE Dec29 | 2x target | +₹43,639.26 |
| 12 Nov | Sensex 83000CE Dec3 | Gap stop | −₹5,688.17 |
| 17 Nov | Sensex 82000CE Dec3 | 2x target | +₹22,977.74 |

By entry month, baseline closed results are September +₹29,629.55, October −₹9,589.04 and November +₹189,656.80. November dominates the gains; this is not evidence of consistent profitability every month. Recovery setups contribute −₹14,581.63, pullback continuations +₹85,590.41 and range escapes +₹138,688.53. These same-sample results are not grounds to delete recovery setups and claim a validated improvement without another comparison.

## Decision

- 🟢 Nifty remains positive in all three tested settings and merits continued separate swing research.
- 🔴 Bank Nifty and Sensex become loss-making under the delayed-entry/high-friction test. Their baseline gains are execution-sensitive; they remain watchlist candidates, not automatically approved trades.
- ⚪ The intraday engine is unchanged. No losses avoided or winners preserved are claimed for it because this is a different, separately capitalized opportunity set.

Keep the scanner local as requested. Its purpose is to identify and explain candidates, preserve failed examples, and test holding-period outcomes before any decision to add execution.

## Verification and evidence

Backend checks: 1,074 unit, 479 contract, four architecture and four focused endpoint tests passed. Tests cover causal data use, CE/PE direction, expiry/market identity, costs, overnight gaps, stop-before-recovery paths, ambiguous candles, missing sessions, unresolved-position occupancy, current-day candle restrictions and API safety metadata. Database-dependent integration tests were not needed for this stateless addition. No intraday source file was changed.

Final historical execution loaded inputs in 1.434 seconds and completed all three studies in 1.794 seconds. The full report contains every trade for every scenario and every session's status. JSON includes signal reasons, candidates, skipped entries, outcomes and exact costs; input receipts include SHA256 hashes.

- [Full historical report](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-fine/report.md)
- [2x baseline results](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-fine/target-2-friction-0.005-delay-0.json)
- [3x target results](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-fine/target-3-friction-0.005-delay-0.json)
- [Delayed-entry stress results](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-fine/target-2-friction-0.01-delay-5.json)
- [Input manifest and hashes](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-fine/inputs.json)
- [Usage and interfaces](../tools/SwingOpportunityScanner/README.md)
