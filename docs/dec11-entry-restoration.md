# 11 December 2026: Bank Nifty and Sensex entry corrections

**Local only.** Base: website revision `5790a64`. No deployment, order, recorder, risk, exit, sizing or Nifty policy change.

## What changed, and when

The Bank Nifty closed regular paper ledger contains 98 trades through 24 November, net +₹71,674.96; 23 November alone contributed +₹48,426.69. The same pre-change entry release (`ada301f`) was live throughout 25 November. Four trades that day netted −₹34,076.78. The next release was **after** that session. From 25 November through 1 December the net was −₹50,047.89; 2–10 December −₹75,925.90; 11 December −₹33,409.93. The additional EMA pullback entry (`1a24967`, after the 1 December close) therefore did not start the drawdown. Through 11 December, 25 Bank entries attributed to that approach by their recorded reasons netted −₹1,04,001.73, including six winners worth ₹46,961.93. The 8 December range-edge addition (`2fafa21`) is separate. None of the six Bank trades on 11 December was the newest repeated-peer-turn entry: four EMA pullbacks, one range-edge call and one momentum-breakout put.

**Bank, 14:35 PE.** A put attempt at 13:50 had already failed, and the larger trend was still up. At 14:35 the breakout put's signal close (64,382.85) was still **137.90 points above** the first attempt's low (64,244.95). A rolling-window breakout retry must actually close past its previous extreme. An intervening opposite regular exit resets the test. First entries remain eligible. See below for the wider investigation, including the 14:55 pullback.

**Sensex, 14:16 CE.** After a profitable same-side trade the engine compared earlier wick prices with the *last* candle's moving average. It could see a pullback that never touched the average at the time. Each candle now uses its own EMA and volatility. A genuine compact base or two completed closes past the last position's extreme can still qualify. At the signal only one close beat 84,659.50 (84,639.55 then 84,667.15); the next candle, not used in the decision, closed back at 84,658.05. Direct affected fill −₹18,288.50. The earlier +₹12,865.11 winner was not the affected entry. A genuine 11 November continuation winner was preserved.

**Nifty:** +₹1,193.90 on 11 December. A five-candle confirmation screen on 30 relevant historical EMA entries rejected a ₹4,075.36 winner and avoided no losses. No change.

## What the evidence proves

Production daily reports cover 32 dates with 457 regular closed positions across all three, 26 October–11 December. Actual 11 December closed net: Bank −₹33,409.93, Sensex +₹17,099.72, Nifty +₹1,193.90, combined **−₹15,116.31**. The two Bank retry fills and the Sensex correction directly concern original losing entries worth ₹25,652.03 combined. This is not the net P&L of a newly generated day.

## The bigger Bank issue: different treatment of a new move and the same failed idea

**Midday call.** The live audit used the same 12:15 rejected price (63,631.45) on eight decision candles from 12:21 to 12:49. On the finalized chart, a complete five-minute bar stayed entirely above the old range; a subsequent pullback held above it, and the 12:27 candle reclaimed the pullback high. Only once that candle closed, at 12:28, does the new rule retire the old rejection. This does not generate an order on its own or bypass instrument selection, open-interest barriers, quotes, portfolio capacity or stops. The old better-price reset still works. The price rejection now logs its direction. The portal's Groww-tagged candles and independent Upstox candles agreed throughout this midday interval. The live rejected close and finalized 12:14 close differ by 0.45 point: use the production receipt for the original rejection, not an invented reconstruction.

**Afternoon puts.** Changing the label from “breakout” to “pullback” no longer makes the next attempt against an intact larger trend independent. If the last same-direction attempt failed against that same trend, a pullback retry can still qualify without passing the old extreme if its own twelve-candle pattern retests a fresh session extreme after the exit. Missing session history cannot create this additional veto. The 14:35 breakout and 14:55 pullback are both rejected even when the rejected 14:35 position is omitted from the 14:55 decision. Actual losses: ₹4,768.69 and ₹2,594.84. Checking 161 actual Bank fills on 28 Bank trading dates (19 applicable consecutive failed-attempt cases with charts), these were the only two affected original entries. This test advances original non-rejected fills, not newly generated replacement entries. The other four Dec 11 losses, including three morning entries totaling ₹20,639.21, are not avoided by this check.

**What the midday opportunity was worth, conditional on a fill.** Based on the first subsequent rejected candle (12:28), the next minute's open of the nearest monthly contract, 29 Dec 63,800 CE, was ₹1,138.75. It first traded through a 10% gain at 12:37. Below, seed a hypothetical 150-unit entry, then run `HistoricalMarketOptionPositionPolicy` and `HistoricalPortfolioReplay` on the broker’s dated one-minute option opens and completed underlying bars. The engine controls partials, reversal checks, protection and final exit. Buy prices include buy slippage rounded up to the tick; sale prices and NSE modeled fees come from the runner. No substitute depth or intra-minute ticks were invented. Without the bid pairs the confirmed bid-based trail may act differently. Downstream eligibility of a never-filled trade (notably OI and executable quotes), all alternative entries, and actual full-day net cannot be reconstructed.

| Scenario, local IST | Exit of 60 / 90 units | Conditional net after costs |
|---|---|---:|
| 12:29 entry ₹1,139.35; 0.05% slippage per side | 12:38 partial / 12:53 final | +₹23,994.17 |
| 12:30 entry ₹1,151.40; same slippage | 12:39 partial / 12:53 final | +₹20,887.01 |
| 12:30 entry ₹1,153.70; 0.25% slippage per side | 12:39 partial / 12:53 final | +₹20,154.17 |

Deleting the stretched-retry veto altogether instead of expiring it properly added a losing replacement worth −₹6,757.79 in the historical comparison. A broad session-open direction gate cost ₹18,387.95 and missed 23 winners. Neither is retained. The narrower changes preserve the modeled Nov 25 11:56 put winner (+₹6,046.99). No clock cutoff, trade-count limit, profit-protection, risk, sizing or execution setting was changed.

Final verification: both entry-path reviews and all 1,414 unit tests passed. The paired option-data run for the final code matched all 135 supported Bank positions, with no changed fills, replacements or missed winners. No deployment. The rejected experimental code and throwaway study binaries were removed; dated comparison results were kept.

The next table uses a **separate** matched before/after simulation on independently generated signals, dated option quotes, modeled costs, and subsequent fills; it does not use actual-ledger P&L as its baseline. Identical settings and input hashes per pair; baseline positions 135 Bank / 77 Sensex. In the retained comparison all **82 Bank and 50 Sensex winning positions** were unchanged. No replacements, worsened losers or incremental P&L in these earlier windows. Some windows are partial; unsupported inputs (three Bank, two Sensex) excluded. Availability of a ledger or single-contract chart on the other dates does not constitute full quote/decision coverage. The offline comparison does not establish a four-year result or recover the timing of every production-only input (including peer observations).

Net rupees after costs. “Old Bank”: actual pre-25 November entry selection with current costs, stops and sequencing. “No basic EMA”: only the basic December pullback discovery removed, leaving independent alternatives and the narrow retry correction in place. Neither rollback was retained.

| 2026 date/window (MM-DD) | Bank before | Bank retained | Sensex before | Sensex retained | Old Bank | No basic EMA |
|---|---:|---:|---:|---:|---:|---:|
| 11-09-from1407 | — | — | 0.00 | 0.00 | — | — |
| 11-11 | -10412.61 | -10412.61 | 4240.05 | 4240.05 | -5148.67 | -3273.71 |
| 11-12 | -5990.62 | -5990.62 | -1624.05 | -1624.05 | -20494.47 | -17939.94 |
| 11-13 | 8535.28 | 8535.28 | 4336.62 | 4336.62 | 13571.68 | 5635.40 |
| 11-17 | 44822.26 | 44822.26 | 7452.86 | 7452.86 | 20146.19 | 24787.59 |
| 11-18 | 33981.35 | 33981.35 | 9560.52 | 9560.52 | -9531.93 | -7815.90 |
| 11-19 | 1265.58 | 1265.58 | -2418.53 | -2418.53 | 6971.66 | -5766.08 |
| 11-20 | -2681.91 | -2681.91 | 25083.34 | 25083.34 | -4090.55 | 13997.06 |
| 11-23-from0930 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 |
| 11-25 | -899.43 | -899.43 | -823.84 | -823.84 | -15913.14 | -20508.43 |
| 11-26 | 18515.88 | 18515.88 | 3387.09 | 3387.09 | -6893.13 | 20162.04 |
| 11-27 | -18998.24 | -18998.24 | -31784.68 | -31784.68 | -6494.77 | 17403.21 |
| 11-30 | -11498.42 | -11498.42 | 0.00 | 0.00 | 1596.87 | 2939.87 |
| 12-01 | -20114.54 | -20114.54 | -4322.17 | -4322.17 | -39078.49 | -38277.91 |
| 12-02 | 16803.28 | 16803.28 | 5868.28 | 5868.28 | 11706.47 | 4121.62 |
| 12-03 | 7299.53 | 7299.53 | 17094.40 | 17094.40 | -2755.52 | 10395.44 |
| 12-04 | 19230.89 | 19230.89 | -7318.53 | -7318.53 | 7275.49 | 15614.36 |
| **Total** | **79,858.30** | **79,858.30** | **28,731.38** | **28,731.38** | **−49,132.30** | **21,474.64** |

Old Bank: −₹1,28,990.59, 58 original winning entries absent, 55 replacements. Removing only basic EMA: −₹58,383.66, 52 original winners absent, 45 replacements. Identical dates and inputs; date values are rounded. Requiring a five-candle break on the whole early route lost ₹23,568.67 and 15 original winners. Extending the prior failed-level requirement to unrelated pullbacks also lost a ₹6,046.99 winner. No rejected trial code retained.

**Reproduction:** historical comparison used the offline EntryRunnerReplayStudy `--replay-entry-matrix` with frozen controls under `.worktree-shared-late-entry/.local/december-entry-20261205/{remaining-final,additive-ema}`, and `--compare-entry-studies` on separate baseline/candidate output directories. Closed-candle examples (including mirrored cases and an absent prior bar) are embedded in `DecemberEntryStructureTests` for verification without access to accounts or to the retired recorder.
