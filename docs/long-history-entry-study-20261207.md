# Long-history entry study — frozen research protocol, 7 December 2026

## Objective and boundary

Find repeatable entry conditions across Nifty, Bank Nifty and Sensex, rather than
selecting another rule against the repeatedly examined November/December trades.
No deployment or trading/risk/recorder change is authorized by this study.

Official Upstox V3 historical candles support minute history from January 2022,
with at most one month per request for intervals of 1–15 minutes:
https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/
A credential-free read-only probe returned 150 five-minute Nifty candles for
27–28 November 2025. Bulk acquisition must independently verify all three.

## Data and reproducibility

- Request 1 December 2024 through 7 December 2026, one-minute OHLC, all three.
- Preserve original dated responses and SHA256 receipts in ignored local evidence;
  never overwrite downloaded evidence or renew broker authentication for research.
- Validate ordering, OHLC bounds, duplicates, regular-session coverage and gaps.
  No invented flat candles or filled prices. Keep partial sessions explicitly labelled.
- Use our native charts/actual ledgers from 26 October onward as a separate audit.
  Independent historical candles are not original as-observed engine inputs.
- Spot-index volume is not futures volume or option OI; do not manufacture VWAP,
  Greeks, depth, historical contract metadata or option fill costs from index candles.

## Frozen hypotheses before inspecting the longer sample

Compare a small predeclared set, without tuning cutoffs against the test period:

1. Accepted breakout: two completed closes beyond the prior 20-bar boundary.
2. Breakout/retest: initial break, a held return to its original boundary, then
   the first completed resumption. Reuse the existing eight-bar level/six-bar
   retest horizon and quarter-ATR touch tolerance where applicable.
3. Failed breakout/reclaim: an excursion beyond a known boundary fails, followed
   by completed acceptance back inside; distinguish this from blindly fading a move.

Assess existing causal context: pre-trigger EMA9/21 direction, ATR14, twenty-bar
price efficiency/flip rate, trigger extension, prior-day/opening-range location,
and completed-five-minute confirmation. Future bars may label outcomes only;
they must never choose a candidate, its entry time or its context.

Frozen cohorts: all signals; pre-trigger EMA9/21-aligned signals; aligned signals
within the existing1.25ATR pre-trigger EMA9 extension budget. Compare0/1additional
minute entry delay and0/.10/.20R normalized round-trip friction, without selecting
only the best stress case. These are underlying structural-risk units, not fees.

Evaluate all chronological candidates and a separate first-three-per-session
research portfolio. Never select the best three retrospectively. Model entry at
the next available bar open, one open research position per market, fixed
structural invalidation, and both-sided intrabar ambiguity conservatively.

Report 15/30/60-minute horizons together, not whichever horizon looks best.
Index research outcomes are points/R, with explicit normalized friction stress,
NOT option rupee P&L. Only the existing paired option-price replay can support
after-cost option-profit claims. Keep existing hard stops/protection unchanged.

## Independent periods and acceptance

- Development: December 2024–December 2025.
- Validation: January–June 2026.
- Historical test: July–23 October 2026 (not the repeatedly inspected trade days).
- Previously examined current-system audit: 26 October–7 December 2026.

Once a period's outcome has been inspected it cannot be reused as a fresh holdout.
Record every hypothesis tried, including rejected versions and adverse days.
Compare each market/regime separately; report sample counts, distribution of
outcomes, drawdown, losses, missed moves, transitions, delays and cost sensitivity.
An apparent chart edge is not a production trading improvement until the paired
option replay includes replacements, changed winners and enlarged losses.

## Secondary feature study, frozen after the first family results

The initial family comparison is retained unmodified as frozen-setup-study.json.
It found no broad after-friction edge from simple accepted breakouts; the reused
strict retest geometry is too rare for a sufficient independent sample. A
second, separately identified research stage will assess whether combined causal
features distinguish good entries better than a single indicator. This is not
a rerun claimed to be the original untouched trial.

Emit every causal event, including unsupported outcomes, with pre-trigger EMA
spread/distance, efficiency, flips, impulse, trigger extension, three-bar progress,
range position/width, structural risk and completed/fresh-five-minute proof.
Do not use whole-day regime, future peaks, result labels or the eventual best
trade as predictors. Fit each market separately on Development only, using a
small ridge regression; choose regularization only inside Development's own
chronological train/validation split. Freeze a0.20R expected-return threshold
before observing its separate Validation/HistoricalTest results. Evaluate the
first three chronologically qualifying non-overlapping trades, not the highest
three future scores. Carry every unsupported selected trade as censored inventory.
Report all horizons/delays/friction cases and day-block uncertainty, including
negative results, without recursively tuning against HistoricalTest.

## Existing local work carried forward, not a new claim

Third explicit scope extension: the original three-family study used a23-bar
research warmup and did not include the existing early-pullback discovery lane.
It therefore is not a test of the current production engine. Preserve its output.
The separately named --long-history-existing-setups variant uses the actual
15-bar Nifty /12-bar Bank/Sensex warmups, existing early-pullback functions and
Bank/Sensex body-reclaim fallback; the other three families are retained. Emit
the first consecutively ready pattern per side, not the best future outcome.
Keep every horizon/delay/friction case. No new application trading rules or
fitted model are introduced, and already inspected periods are not fresh holdouts.

The separate newly-confirmed Bank held-base discovery candidate has a strict
16-window modeled gain of 10580.6615; a separately labelled recorded-price
paper-quantity study has 11040.9375. Neither is a longer-history validation or
proof that December's losses are solved. Earlier rejected reversal/direction/
unscoped held-base variants have been removed from source. All-three capture
fast-path/durability work is engineering evidence, not trading P&L.
