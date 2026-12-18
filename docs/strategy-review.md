# Trading review and release discipline — 16 Dec 2026

## What changes now

There is no fixed waiting period for Nifty or Sensex. Optional observationSessions are completed IST dates in increasing order, not a minimum sample or a substitute for evaluation. Record the deployed two-index revision as the operational baseline; 14cc6b8 predates the retirement. Include days with zero trades, reconcile the exchange calendar and mark outages or missing evidence unknown. Correct genuine engineering faults promptly and record any interruption or change to comparable behavior.

Show **previous net → current net → difference** in that order for every comparison, never the difference alone. Label simulations and distinguish a reduced loss from profit. Report missed winners for each market and evaluation period, including their effect in the after-cost comparisons. A nonzero count does not veto a release. This is distinct from cutting a winner short or increasing a loss on a retained trade.

When reviewing a day use `./scripts/tasks.ps1 analysis -Date yyyy-MM-dd -Market all` after the close. No new host, recording job, recurring task or intraday polling is required.

1. Inspect engineHealth first (failed entries, slow cycles, price and database issues), open positions, and coverage. Distinguish confirmed defects from unprofitable trades and missing evidence.
2. In strategyReview reconcile regular + other against closed paper results. Check approved units against original fill, not the final remainder. Suggested fractions are advice; full-size flags are not approval failures. Missing old receipts are unverified. This does not reconcile live broker fills.
3. Review the three separate breakdowns. Never sum across them. Use a setup's own recorded market condition, not the eventual day label. Separate first entries, following wins, following losses, and same-side exposure across indexes. Do not double-count a position that belongs to more than one breakdown.
4. Track whether post-win entries are worse when another index is already open on the same side. Compare against same-index, same-side and comparable quantities without that exposure. Record net after fees, winners, worst loss, daily drawdown and session count. Separate missing or altered records. Do not silently change quantity, trading switches, protection or stops.

## Baseline: 33 completed sessions, 468 regular closed paper trades

Database-backed paper ledger, after recorded charges. Excludes 15 Dec (in progress), research and other non-regular legs. Split is descriptive, not an unseen holdout. Versions and quantities changed.

| Group | 26 Oct–24 Nov (19 sessions) | 25 Nov–14 Dec (14 sessions) |
|---|---:|---:|
| All regular | 291 / +₹126,107.51 | 177 / −₹223,374.14 |
| Bank Nifty | 98 / +₹71,674.96 | 68 / −₹178,068.34 |
| Bank Nifty first of day | 8/15 wins / +₹9,482.98 | 3/14 wins / −₹58,041.48 |
| Bank Nifty, confirmed 150 units only* | 67 / +₹77,302.18 | 41 / −₹98,600.80 |
| After win + another index holding same CE/PE | 16/26 wins / +₹26,966.41 | 5/20 wins / −₹106,990.43 |

*Linked size data available through 4 Dec only (397 regular trades across all indexes). Both weak patterns were negative in 25 Nov–4 Dec and 7–14 Dec separately. In the second period from 25 Nov, Sensex entered 14 of 20 post-win overlaps; Bank Nifty was already open on 17 of 20. This does not establish causation. Removing all 46 such rows mechanically excludes ₹171,120.82 of losses and ₹91,096.80 of winners (21 trades), leaving −₹17,242.61 with replacements **unknown**, not a modeled strategy gain. No filter proposed.

## Technical release review for entry modules

Full strategy replacements may retain zero observed regular entries. Report
the actual counts against a nonempty baseline. This removes only the minimum
retention requirement, not the separate strategy evidence requirements.

Local preflight from the project root, including untracked files: `./scripts/verify-entry-path-review.ps1 -Base HEAD -Head HEAD -WorkingTree`. CI still checks the committed diff only.

The existing entry-path impact check remains mandatory. Add exactly one JSON review under `docs/strategy-reviews/` for the full change. Run `./scripts/verify-strategy-promotion.ps1 -Path <review>` in PowerShell 7 and `./scripts/test-strategy-promotion.ps1`. CI runs the promotion check from the existing entry-path job for the files it covers. ReviewOnly validates just a historical receipt. This is a check on **submitted evidence**, not independent verification of the market data, methodology or engineering classification.

- Engineering only: see [sizing report example](strategy-reviews/daily-sizing-20261215.json). Confirm by inspecting the diff that the declaration is true. No exemption for changing entry selection, timing rules, quantity, protections or exits. Review deployment and safety requirements separately.
- Permanent retirement: the approved 15 Dec removal is not an engineering parity claim or a strategy promotion. Require a reconciled zero-open, zero-pending ledger, no retired subscriptions on either broker, both surviving historical reviews, and passing regression suites. Stage first and run the entry-path preflight plus ./scripts/test-market-retirement.ps1. The retirement validator accepts only the approved base and exact reviewed source, tool, UI and test trees before the next session. Checks validate submitted evidence, not live broker accounts. Do not reuse this receipt for strategy changes.
- Strategy: declare the actual decision changes, affected indexes and test files. Any observation dates supplied must be completed, chronological sessions. Financial analysis is independent of deployment. Technical checks do not establish profitability. Review [the combined release](strategy-reviews/combined-release-20261218.json) for an example.

## Optional financial assessment (not a release gate)

Use `./scripts/verify-strategy-promotion.ps1 -Path <research-review> -FinancialReview` for the separate financial assessment. Store research-only records under `docs/strategy-reviews/research/`. Keep unverified or failed findings explicit; a technical pass does not change those findings.

- Strategy: use the field layout in [the synthetic validator tests](../scripts/test-strategy-promotion.ps1), never their values. Declare reason, test paths, affected markets, baseline, data coverage and an evidence reference. Predeclare a positive meaningful rupee minimumGain, stress assumptions and frozen candidate **before** inspecting the held-out period. Previously mined dates are not unseen. Supply chronological, disjoint history and unseen windows with dates, session counts, each market separately, and combined peak-to-trough drawdown (positive magnitude from a synchronized equity series, not a sum of individual drawdowns).
- Price both arms with actual historical option data, realistic fill delays, same exposure and lot settings. Re-run the complete sequence, including replacements, delayed and missed trades. Report gross, total fees plus slippage, higher total costs and drawdown for each arm. Include replacementNet and delayedNet within totals, not on top. Unpriced decisions, shortened winners, enlarged losses or higher drawdown do not qualify. Require positive net and improvement under both cost assumptions for the combined result and each changed index; do not hide a losing component behind another index. A pass is necessary, not sufficient.
