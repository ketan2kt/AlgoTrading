# Historical entry research — 8 December 2026

## Decision

Use separate, causally evaluated entry playbooks for each index, with the same
unchanged risk/execution boundaries. Do not promote a universal EMA/chop filter
or a rule selected because it improves the most recently inspected losing day.
No new research model passed the independent-period profitability test. The
existing local, paired-replay improvements remain separate from that conclusion.
No commit, push, remote CI or deployment was performed.

The two-year test infrastructure and historical option-data access are now real,
not a recommendation to look for charts later. This research is complete; a
durably profitable replacement entry policy has **not** been established.

## What was actually studied

- Official one-minute index candles: **559,503**, 186,501 per index, 499 dated
  sessions per index from **2 December 2024 through 4 December 2026**. Each has
  493 complete 375-minute regular sessions and six explicitly partial sessions.
- Separate 7 December intraday responses: 375 regular minutes per index.
  Combined coverage is **500 dates per index /560,628 regular minute records**.
  This does not describe 500 complete days; partial intervals remain identified.
- Actual database-backed closed trades: **488**, of which **468 regular and20
  Hero Zero**, across **28 trading dates,26 October–7 December 2026**. All488
  satisfy gross minus costs equals net within one paisa.
- Historical completed chart context could be associated with463 of488 trades.
  The other25 lacked enough continuous completed warmup bars. Their actual P&L
  remains included in ledger totals, not erased from the study.
- All six selected historical CE/PE contracts for27 November2025 were retrieved
  through Groww's existing valid authentication. OHLC/volume and available OI
  are retained. This six-contract probe proves access, not two years of options
  coverage, bid/ask history, execution parity or certified historical lot sizes.

Raw responses, SHA256 receipts, missing-minute inventories, every emitted signal,
model parameters and every stress result are retained under ignored
`.local/long-history-20261207/`. No credentials are in those artifacts.

## Actual trades: the weaknesses differ by index

Regular intraday trades only; **actual net P&L after reported costs**, not replay
savings. Morning09:15–11:30, midday11:30–13:30, afternoon13:30 onward.

| Index | Trades | Full period | Morning | Midday | Afternoon |
|---|---:|---:|---:|---:|---:|
| Nifty |123|₹24,073.13|−₹26,123.17|₹63,582.00|−₹13,385.70|
| Bank Nifty |142|−₹30,165.44|₹8,712.42|₹13,391.37|−₹52,269.23|
| Sensex |203|₹13,955.23|−₹12,319.27|₹25,405.36|₹869.14|

Known-at-entry chart associations (final historical completed bars, not a claim
these were the engine's exact original observed revisions):

- **Nifty:**51 entries more than the existing1.25ATR budget from the pre-trigger
  EMA9 produced−₹30,183.20;69 within-budget entries produced₹55,904.46. Range-like
  context66 trades−₹35,800.73 versus54 non-range-like₹61,521.99. This warrants
  investigating timely pullback/retest entries rather than buying extension.
- **Bank:**123 EMA-aligned entries still produced−₹44,841.56; nine opposed entries
  produced₹13,622.31. An EMA-agreement filter alone cannot solve it and could
  remove valuable reversals. Its34 afternoon trades lost₹52,269.23. Classify
  continuation, reversal and spent moves separately; a time ban is not proposed.
- **Sensex:**83 range-like entries produced₹45,599.46 versus108 other classified
  entries−₹10,636.21. Blanket chop avoidance would discard an important profitable
  group. Study entry location and actual strategy within rotations, not simply
  transfer Bank or Nifty's treatment to Sensex.

These groups are associations across changing historical policy versions and
quantities, **not** independently replayed prevented losses. Removing a row may
change replacement trades and later inventory; none of the figures above is
advertised as prospective savings. `actual-entry-context-verified.json` retains
all rows and verifies source hashes/conflicting duplicates before association.

## Independent historical tests

Development: Dec2024–Dec2025; validation: Jan–Jun2026; historical test:
Jul–23Oct2026; previously examined:26Oct onward. Outcomes from inspected periods
are never relabelled fresh holdouts.

Reused existing accepted-break/retest functions and early-pullback/body-reclaim
discovery. Added an explicitly research-only failed-break/reclaim hypothesis.
Every decision uses only completed prefix candles. Entries use the next minute
open, with a separate additional-minute delay stress. One open research position,
chronological first-three and unlimited portfolios, fixed structural stop,2R
target,15/30/60minute horizons, stop-first ambiguous bars, worse gap opens and
0/.1/.2R normalized friction are all retained. Missing intervals censor unresolved
inventory rather than allowing a later known winner to replace it.

**These are index structural-risk units, not option after-cost rupee P&L or a
full production-policy replay.** Whole-day classifications are reporting strata
only, never admission inputs. Index volume is not treated as futures volume/OI.

The original three-family23-bar-warmup output is preserved. A separately named
scope-complete variant includes the current early/body-reclaim discovery and
actual Nifty15/Bank12/Sensex12 completed-bar warmups. It is not passed off as the
original experiment or as all production admissions/exits.

Existing early-pullback discovery, first3 chronological trades/day,30minute
horizon,0extra-minute delay,.1R friction:

| Index/cohort | Development net R | Jan–Jun2026 net R | Jul–23Oct2026 net R |
|---|---:|---:|---:|
| Nifty/all |−1.12|−50.04|−3.15|
| Nifty/EMA aligned |−18.03|−39.92|13.27|
| Bank/all |−54.61|−5.76|0.76|
| Bank/EMA aligned |−51.05|−51.15|4.35|
| Sensex/all |−8.59|−10.75|−25.01|
| Sensex/EMA aligned |−47.92|−39.74|5.59|

Thus EMA-aligned early patterns can look positive in one period while failing
elsewhere. This is evidence against promoting that simple rule, not evidence
that the complete current engine has those R results. Existing-pattern discovery
and all stress cases completed in72.9seconds; separate7Dec completed in0.4seconds.
Those are local offline chart-study timings, not hosted replay latency promises.

A separate fixed causal-feature model combined EMA/ATR, efficiency, direction
flips, progress, extension, overlap, prior-day/five-day/opening/current-prefix
levels, room to known levels and completed five-minute proof. It was trained only
on Development; regularization was selected inside that period and a fixed.20R
score threshold was evaluated afterward. The more scope-complete variant found:

- Nifty validation21 trades+7.36R; historical test8 trades−2.80R.
- Bank validation1 trade+1.90R; historical test0 trades: inadequate evidence,
  not a successful strategy that avoids all losses.
- Sensex validation14 trades−.26R; historical test5 trades−2.50R.

Sample sizes and blocked-day intervals do not support a reliable positive edge.
All delay/friction cases, missed winning setups and replacement setups remain
in `existing-pattern-feature-evidence.json`. No fitted model, experimental
filter, research score or rejected candidate is wired into trading.

## Concrete engineering correction found

Groww returned successful historical option responses whose optional
`closing_price` metadata was null. The typed parser required a nonnullable decimal
and rejected valid candles as malformed JSON for all six probe contracts.
Both historical response records now represent this field as nullable; missing
metadata stays missing, never zero or an invented candle close. No calculation
consumes this field. Per-market contract tests verify valid candles survive the
null metadata. Existing candle/interval/error validation remains unchanged.

The operator-only export tool never starts workers, renews tokens, resolves an
order client or writes production tables. PostgreSQL is transaction-read-only;
existing credentials stay in memory. Its isolated temporary remote helper was
removed after a successful export and process-stop check. Local evidence remains
recoverable; website/recorder directories were untouched.

## What would establish a production improvement

1. Define the index-specific entry change before reading its test-period outcome.
   Preserve hard stops, protection, sizing and live switches.
2. Establish the original-policy baseline against actual trades wherever exact
   observed inputs exist. Keep final-bar chart research separately labelled.
3. Replay the full chronology, including new/replacement/delayed trades and actual
   contract-level fees; report every date/index and every winner reduced/lost.
4. Require stability across independent chronological periods, adverse execution
   and market regimes—not only a positive combined number on familiar losses.
5. A maximum1–3 opportunities can be tested as chronological selection, never
   retrospectively choosing the day's best winners. Fewer trades alone is not edge.

This validation route is now executable with retained data/tools. The present
study rejects the easy universal rules; it does **not** certify a new profitable
all-market replacement. No new strategy is recommended for release on this evidence.

## Separate existing paired-replay gains, not counted as new historical proof

- Bank newly-confirmed held-base discovery: strict50comparable all-index windows,
  combined₹159,489.03→₹170,069.69, **+₹10,580.66** after modeled costs, entirely
  Bank20Nov.134same-entry winners retained, no missed/reduced matched winners;
  seven unsupported attempts excluded. Other dates, includingDecember, unchanged.
- Nifty7Dec original-policy baseline matched all four actual trades/net₹1,319.00;
  local candidate net₹8,768.90, **+₹7,449.90** after modeled costs with replacement
  trades included. This is one-date evidence, not the two-year conclusion.
- Prior Sensex modeled-window gain+₹23,926.94 remains as previously documented,
  including adverse dates and the₹13.23 reduced winning trade.

## Verification and sources

- Final affected-area backend check:57unit /39contract PASS, including all-three
  history/null metadata, causal early warmups, replay integrity, Bank discovery,
  lifecycle and per-index historical policies. Python causal integrity4/4PASS.
- Both operator/research builds PASS; `git diff --check` PASS. Earlier broad run
  had one Windows manifest-sharing failure; the exact test and final affected
  lifecycle set passed isolated. This is not a claim the earlier full run was clean.
- Protocol: `docs/long-history-entry-study-20261207.md`.
- [Official Upstox minute-history API](https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/).
- [Official Groww historical backtesting API](https://groww.in/trade-api/docs/curl/backtesting).
- [Upstox expired-contract history and entitlement](https://upstox.com/developer/api-documentation/get-expired-historical-candle-data/).
- [Backtest overfitting methodology](https://www.davidhbailey.com/dhbpapers/backtest-prob.pdf)
  supports separating search from independent evaluation; it is not evidence of
  an Indian index-option trading edge.
