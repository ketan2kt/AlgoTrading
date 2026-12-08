# Independent entry continuation — 8 December 2026

## Outcome

**The requested durable, large, after-cost entry improvement for all three is
NOT achieved.** No new trading candidate passed qualification. No new rupee
gain is claimed, and none of these candidates is recommended for deployment.
Previous retained local entry/engineering work is unchanged.

This was an additional, separate test beyond the earlier2024Dec–2026 research,
not another rerun claimed to be unseen. All failing candidate source, flags and
tests have been removed from the release tree. Reproducibility snapshots and
results remain in ignored `.local/entry-independent-20261208/` only.

## Untouched data acquired

105 official public Upstox monthly minute-history pages, January2022–November2024,
no credentials/subscriptions/orders/production changes:

| Index | Regular-minute candles | Dated sessions | Complete375-minute sessions |
|---|---:|---:|---:|
| Nifty |269,082|719|716|
| Bank Nifty |269,035|719|716|
| Sensex |269,092|720|717|

Total807,209 regular-minute candles. Discovery reused the existing
four-family study (accepted break, completed retest, failed-break reclaim,
existing early/body reclaim), with actual15/12/12bar warmups. Discovery finished
79.8seconds;248,246 causal events are retained. Complete raw response bytes,
checksums and partial-minute inventories remain under `raw/`.

2022 was development;2023 was selection; January–November2024 was unopened until
the final candidate choices were frozen. Previously inspected2024Dec–2026 was
not recycled as fresh proof. `docs/independent-entry-protocol-20261208.md` records
the hypotheses and pre-holdout integrity corrections.

## What was tested

1. Separate shallow causal-feature trees per index, trained ONLY on2022,
   day-balanced, selected on2023, with distinct-day shrinkage and minimum samples.
   All three failed selection: they avoided all trades. Zero trading was not
   treated as a successful fix. No tree was advanced as a profitable strategy.
2. Direct entry timing instead of more indicators:25/50/75% signal-body pullback
   limits or completed pullback/body reclaim, inside the original two-minute
   opportunity lifetime. Same original structural stop, absolute target and
   horizon; conservative same-bar fills; pending orders reserve inventory.
   Applied universally, all six variants per market failed absolute-profit
   qualification on2023.
3. Targeted per-index timing: use the same bounded mechanisms only on stretched
   Nifty breakout/early patterns, Bank aligned early continuations, or Sensex
   aligned breakouts. Other entries/range/reversal patterns remain unchanged.
   Select one variant per index on2023, freeze it, then open2024. Bank passed
   the paired-improvement screen on2023 but failed the untouched-period test.

These are **index structural-risk R results with normalized friction**, not
option-price replay, actual reported charges or rupee gains. They are not a test
of every production admission, option selection or exit policy. No R figure has
been converted into rupees or presented as a financial improvement to our engine.

## Frozen targeted comparison

Primary screening case: first3 chronological, nonoverlapping positions/day,
30minute original horizon, one extra minute entry delay,.2R normalized friction.
Stop and absolute target are held fixed between each original/candidate setup.
The underlying study's explicit exits are NOT a replacement for current live
hard stops/protection or a claim of their full policy parity.

| Index | Period | Before net R | After net R | Difference R |
|---|---|---:|---:|---:|
| Nifty |2023 selection|−134.74|−132.27|+2.47|
| Nifty |2024 untouched|−132.64|−140.77|−8.13|
| Bank Nifty |2023 selection|−164.17|−121.07|+43.10|
| Bank Nifty |2024 untouched|−140.71|−153.87|−13.16|
| Sensex |2023 selection|−183.14|−201.89|−18.75|
| Sensex |2024 untouched|−135.61|−124.51|+11.10|

All2023 timing arms executed735 positions/index across245 dates with zero
censored selected inventory after the research integrity corrections.2024
comparisons retain225 mutually supported dates/index. Nifty/Sensex/Bank totals
can use slightly different supported prefixes; do not silently combine them.
All15/30/60minute,0/1extra-delay,0/.1/.2R cases are retained, not just this table.

Untouched2024 changes, same primary case:

| Index | Missing baseline winning entries | Reduced matched winners | New replacement entries |
|---|---:|---:|---:|
| Nifty |60|0|142|
| Bank Nifty |71|3|184|
| Sensex |19|0|49|

"Missing baseline winning entries" uses exact family/direction/signal identity;
it is not a claim all corresponding market moves were entirely missed. Every
replacement and both daily position lists are saved so overlapping/re-entered
moves can be examined without hiding the changed inventory. Reduced matched
winners are separately disclosed. New entry price/stop/target/horizon fields are
retained. The failure is visible without promoting a misleading aggregate gain.

## Financial scope and the unresolved requirement

There is **no verified new after-cost rupee gain** from this continuation.
The historical chart screen rejected these candidates; it cannot establish a
large profitable current-policy replacement. Current-engine rupee qualification
still requires normal option-contract replay with replacements, correct fees,
and untouched evaluation data. The six-contract Groww historical access probe
from the earlier task is not that completed test.

No private historical option export, broker renewal, live order, production
configuration change, remote CI or deployment was performed during this
continuation. No claim is made that the user's requested outcome is finished.

## Engineering issue found and retained

The research Python selector previously conflated two null labels: missing
execution data versus an order already invalidated by the known next-open price.
The latter is a known unfilled rejection, not unknown open inventory. The C#
selector already distinguished it. The C# event export now emits an explicit
`knownInvalidatedBeforeFill` result field; Python skips only that explicit known
rejection. Real missing intervals still censor subsequent inventory. The timing
study classified this from verified raw next-open prices before final freezing.
Pre-correction freeze files are retained as INVALID diagnostic artifacts, not
the final outcome. This changes research accounting, not trading rules or exits.

## Evidence identity and checks

- Final frozen timing models SHA256:
  `CDBA20A6BD01C83AB4B76FC50409C359E9FDEC2BE6D5394849A8F09329FA256F`.
- Evaluation artifact SHA256:
  `BF44899A9CB07694BAD5600AD79A742D023AE74914B1DA14863ABB49BB0A3674`.
- Files: `frozen-targeted-final.json`, `untouched-timing-results.json`, all earlier
  selection trials, protocol and ignored `rejected-research-source/` snapshots.
- Prior-to-removal candidate integrity tests passed:5tree/7timing, including
  future-period isolation, pending inventory, fixed stops/targets, expiry,
  same-bar ambiguity and real missing-path censoring.
- Final retained checks:9C# historical-study unit tests and5Python integrity
  tests PASS. Both known pre-fill invalidation versus missing execution data and
  future-feature isolation are covered. `git diff --check` PASS. No production
  rule changed.
- [Official minute-history API](https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/).

Bottom line: the promising2023 Bank timing result did NOT survive the genuinely
untouched2024 period. Retaining it would not meet the user's acceptance criterion.
