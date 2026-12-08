# Actual entry-policy correction — 8 December 2026

Status: implemented and tested locally; **not deployed**. This is recorded-option-price replay, not the separate underlying-chart/R research. The new Bank improvement is modest and has adverse trades; a large, independently unseen-period improvement for all three has **not** been established.

## What changed, in plain language

- **Bank Nifty:** an earlier low before a later high could incorrectly qualify as a pullback from that high. The entry gate now requires the actual completed retracement and first reclaim when the broader direction is not established. It reuses the existing body/held-base patterns. A genuinely new completed five-minute confirmation and an already aligned trend retain their existing paths; an old confirmation is not borrowed to justify a later chase. No new time cutoff or trade-count restriction.
- **Nifty:** the trigger candle no longer increases the ATR allowance used to judge its own size/extension. The prior accepted opportunity-expiry, fixed-entry-area and ready-alternative corrections remain. The additional ATR correction changes no measured monetary results in this corpus.
- **Sensex:** the previously qualified controlled-pullback alternative and opportunity checks remain. Additional causal/terminal/local-leg experiments did not qualify and their source, flags and tests were removed. No additional Sensex monetary gain is claimed from this continuation.
- **All three:** the retained framework compares eligible existing routes, freezes the accepted entry area and expiry, and rechecks structural validity before submission. The existing management recipe is identified explicitly, not changed. See [the earlier five-point implementation](opportunity-entry-results-20261207.md).

Hard stops, exits, profit protection, sizing, risk limits, live switches and the independent recorder are unchanged by these entry corrections. Separate pending display/streaming and replay-engineering work is preserved, not counted as strategy profit.

## New Bank change: the longer comparison is the decision-relevant result

The same earlier local Bank policy is compared with the final candidate using recorded option prices and modeled charges/slippage, including replacement trades. Two execution profiles must stay separate:

| Bank profile | Before net | After net | Difference | Coverage |
|---|---:|---:|---:|---|
| Recorded sides, paper quantity | ₹28,161.64 | ₹30,689.91 | 🟢 **+₹2,528.27** | 16 comparable windows: 14 completed modeled windows, 2 common prefixes |
| Strict displayed-size requirement | ₹93,399.95 | ₹1,18,638.17 | 🟢 +₹25,238.22 | 16 comparable windows: only 4 completed modeled windows, 12 common prefixes |

The paper-quantity profile uses actual recorded side/LTP prices but does not certify that the displayed quantity could fill the entire paper order. The strict profile stops sooner at execution uncertainty. **₹25,238.22 is not a full-day/month saving**: longer replay paths expose replacement losses, leaving only ₹2,528.27 in the broader paper-quantity sensitivity. Do not combine these profiles or add their totals.

### Every changed Bank date in the longer profile

All other comparable dates are unchanged. Dates with no comparable interval are not counted as zero-profit sessions.

| Date | Before net | After net | Difference |
|---|---:|---:|---:|
| 19 Nov | ₹3,401.14 | ₹1,265.58 | 🔴 −₹2,135.55 |
| 26 Nov | ₹17,103.65 | ₹9,149.56 | 🔴 −₹7,954.09 |
| 2 Dec | ₹1,670.58 | ₹14,288.49 | 🟢 +₹12,617.91 |
| Total, all 16 comparable windows | ₹28,161.64 | ₹30,689.91 | 🟢 +₹2,528.27 |

### Replacements and winners reduced — longer Bank profile

All times IST. Original and replacement P&L are net after modeled costs. These are independently simulated portfolios, not a sum of removed losses.

| Date | Original | Candidate / consequence |
|---|---|---|
| 19 Nov | 62300CE 09:43–09:46, **+₹3,471.37** | Delayed to 09:46, **+₹1,335.81**; winner reduced **₹2,135.55** |
| 26 Nov | 64000CE 09:33–09:41, **−₹10,797.52** | Not taken; replacement 63600PE 09:44–09:50 loses **₹8,882.97** |
| 26 Nov | 64000PE 11:00–11:31, **+₹11,825.03** | Delayed to 11:05–11:28, **+₹11,322.72**; winner reduced **₹502.32** |
| 26 Nov | No corresponding original trade | Additional 63800PE 11:34–11:52 loses **₹9,366.32** |
| 2 Dec | 63600PE 09:29–09:35, **−₹7,058.55** | Replacement 10:01–10:18, **+₹8,074.16** |
| 2 Dec | 63400PE 10:44–11:12, **−₹6,124.68** | Replacement 10:25–10:36, **−₹8,639.47**; this individual loser **worsens ₹2,514.79** |

Seventy-nine same-entry winners retain their original net result. Two overlapping same-contract winning moves remain profitable but are reduced as listed above; no unmatched winning move remains inside these compared windows. This does **not** mean every loser improves or every day improves.

Under the strict profile the 19 Nov winning 62300CE is ₹4,111.58 → ₹885.08 (−₹3,226.50). On 26 Nov the compared prefix ends at 09:44, before the replacement losses above; its +₹16,302.04 must not be advertised as a whole-day saving. On 2 Dec the strict prefix gives +₹12,162.68, including a winning replacement and a worse losing replacement.

## All pending entry changes versus the deployed control

This comparison includes earlier retained work, not just changes made in this continuation. Both arms use identical input bytes, contract universe, modeled settings and a common flat comparison boundary. No actual closed trades are seeded into the candidate.

| Index | Deployed-control modeled net | Final local modeled net | Difference |
|---|---:|---:|---:|
| Nifty | ₹25,591.49 | ₹25,591.49 | ⚪ ₹0.00 |
| Sensex | ₹4,804.44 | ₹28,731.38 | 🟢 +₹23,926.94, from earlier retained work |
| Bank Nifty | ₹82,819.29 | ₹1,18,638.17 | 🟢 +₹35,818.88, including earlier +₹10,580.66 |
| Total, strict comparable windows | ₹1,13,215.22 | ₹1,72,961.05 | 🟢 +₹59,745.83 |

This is **not actual monthly P&L or a full-month full-day replica**. Fifty comparable windows, seven unsupported attempts, zero unpaired attempts; 57 attempts across all 17 dates in the retained 9 November–4 December option-input corpus. Older October 26–November 6 ledger/chart records exist, but equivalent execution-input tapes are not in that corpus. The separate 7 December exact-input check is below, not added to this table.

### Every historical date, all three

Each cell is before → after (**difference**), after modeled costs. **W** means the requested modeled window completed, not necessarily a full session; **P** means only the common completed/flat prefix is included. All regular windows start 09:27 except 9 Nov's 14:07 restart and 23 Nov's 09:30 restart. Exact end boundaries and unsupported attempts remain in the comparison JSON. This table chooses the single supported window per index/date, not overlapping duplicate attempts.

| Date | Nifty | Sensex | Bank Nifty |
|---|---|---|---|
| 9 Nov | ₹0 → ₹0 (⚪ ₹0) W | ₹0 → ₹0 (⚪ ₹0) P | ⚪ unsupported |
| 11 Nov | ₹9,550.56 → ₹9,550.56 (⚪ ₹0) W | ₹9,646.22 → ₹4,240.05 (🔴 −₹5,406.17) W | ₹12,150.93 → ₹12,150.93 (⚪ ₹0) P |
| 12 Nov | ₹7,937.58 → ₹7,937.58 (⚪ ₹0) W | −₹1,624.05 → −₹1,624.05 (⚪ ₹0) P | −₹2,271.48 → −₹2,271.48 (⚪ ₹0) P |
| 13 Nov | ₹11,990.44 → ₹11,990.44 (⚪ ₹0) W | −₹1,551.16 → ₹4,336.63 (🟢 +₹5,887.79) P | −₹1,693.30 → −₹1,693.30 (⚪ ₹0) P |
| 17 Nov | ₹13,860.11 → ₹13,860.11 (⚪ ₹0) P | −₹7,263.21 → ₹7,452.86 (🟢 +₹14,716.08) W | ₹35,849.03 → ₹35,849.03 (⚪ ₹0) P |
| 18 Nov | −₹35,342.05 → −₹35,342.05 (⚪ ₹0) W | ₹9,560.52 → ₹9,560.52 (⚪ ₹0) W | ₹22,333.72 → ₹22,333.72 (⚪ ₹0) P |
| 19 Nov | ₹35,398.14 → ₹35,398.14 (⚪ ₹0) W | −₹2,418.53 → −₹2,418.53 (⚪ ₹0) W | ₹11,626.63 → ₹8,400.13 (🔴 −₹3,226.50) W |
| 20 Nov | ₹8,475.27 → ₹8,475.27 (⚪ ₹0) W | ₹25,096.58 → ₹25,083.34 (🔴 −₹13.23) W | ₹9,816.73 → ₹20,397.39 (🟢 +₹10,580.66) W |
| 23 Nov | ₹10,099.17 → ₹10,099.17 (⚪ ₹0) W | ₹0 → ₹0 (⚪ ₹0) P | ₹0 → ₹0 (⚪ ₹0) P |
| 25 Nov | ₹17,200.99 → ₹17,200.99 (⚪ ₹0) W | −₹823.84 → −₹823.84 (⚪ ₹0) W | −₹10,285.97 → −₹10,285.97 (⚪ ₹0) P |
| 26 Nov | −₹28,627.66 → −₹28,627.66 (⚪ ₹0) W | ₹3,387.10 → ₹3,387.10 (⚪ ₹0) W | −₹16,302.04 → ₹0 (🟢 +₹16,302.04) P |
| 27 Nov | −₹7,430.73 → −₹7,430.73 (⚪ ₹0) W | −₹33,815.18 → −₹31,784.68 (🟢 +₹2,030.50) W | −₹9,090.86 → −₹9,090.86 (⚪ ₹0) W |
| 30 Nov | −₹885.62 → −₹885.62 (⚪ ₹0) W | ₹0 → ₹0 (⚪ ₹0) P | −₹10,070.65 → −₹10,070.65 (⚪ ₹0) P |
| 1 Dec | ₹13,750.01 → ₹13,750.01 (⚪ ₹0) W | −₹4,322.17 → −₹4,322.17 (⚪ ₹0) P | ₹0 → ₹0 (⚪ ₹0) P |
| 2 Dec | −₹2,455.31 → −₹2,455.31 (⚪ ₹0) W | −₹843.70 → ₹5,868.28 (🟢 +₹6,711.99) P | −₹12,044.29 → ₹118.39 (🟢 +₹12,162.68) P |
| 3 Dec | −₹19,788.46 → −₹19,788.46 (⚪ ₹0) W | ₹17,094.40 → ₹17,094.40 (⚪ ₹0) P | ₹31,029.21 → ₹31,029.21 (⚪ ₹0) P |
| 4 Dec | −₹8,140.93 → −₹8,140.93 (⚪ ₹0) P | −₹7,318.53 → −₹7,318.53 (⚪ ₹0) P | ₹21,771.62 → ₹21,771.62 (⚪ ₹0) W |

Totals use unrounded values. The prior Sensex change adds a new −₹5,406.17 loss on 11 Nov and reduces the 20 Nov 83200CE winner by ₹13.23; these are not hidden by its positive aggregate. Its other changed dates are +₹5,887.79 (13 Nov), +₹14,716.08 (17 Nov), +₹2,030.50 (27 Nov), +₹6,711.99 (2 Dec). All original/changed/replacement positions are retained in JSON; the [earlier report](opportunity-entry-results-20261207.md#replacement-trades-and-every-altered-winner) lists each Sensex replacement.

## Last completed session: 7 December

The exact final Application package was rerun against the persisted native input journal and recorded replacement option quotes. This is separate from the historical normal-window model.

| Index / compared interval IST | Original net | Final local net | Interpretation |
|---|---:|---:|---|
| Nifty, 09:15–15:30 | ₹1,319.00 | ₹8,768.90 | 🟢 **+₹7,449.90** from the earlier retained opportunity correction; no additional ATR benefit |
| Bank, 09:15–09:50 | −₹8,349.47 | ₹0 | 🟢 avoided that loss in this prefix only; not a full-day saving |
| Sensex, 09:15–11:00 | ₹1,620.94 | ₹1,620.94 | ⚪ unchanged; original exit-clock mismatch remains identified |

Nifty's original approved policy reproduces all four actual positions and ₹1,319 net. The final candidate rejects the expired 10:05 PE, adds 25750PE 10:14–10:16 (+₹4,243.97, including partial exit) and 12:03–12:05 (+₹2,569.60). Both original winners (+₹2,858.38 and +₹2,352.63) and the remaining −₹3,255.68 loss remain unchanged. The two new positions pass all six recorded entry/exit quote checks, zero unsupported prices; no price is inferred from an underlying candle. Candidate/actual parity is intentionally false because the counterfactual differs.

Full Bank/Sensex Dec7 seals are not fabricated: cancelled management-persistence gaps remain at Bank 10:02:10–10:02:19 and Sensex 11:09:53–11:09:55 / 11:17:32–11:17:49. The later Bank winner crosses unresolved input references. No full-day Bank/Sensex improvement is certified from these prefixes, and no prefix estimate is added to the actual all-index −₹9,311.66 ledger.

Final local elapsed times (including input load): Nifty 40.22s / simulation 8.82s; Bank prefix 11.73s / simulation 3.05s; Sensex prefix 28.20s / simulation 16.41s.

## Verification and evidence

- Final source builds without warnings/errors. **1,420 unit tests and 594 contract tests pass**. Earlier full backend run also passed 72 non-database integration and 4 architecture tests; 34 database-dependent tests were skipped, not passed.
- Independent Decimal accounting checks reconcile every supported before/after/difference, replacement minus removed plus changed, and every aggregate. 238 arithmetic checks plus 57 exact package checks passed. Final Nifty replacement quote audit: 6 checks, 0 failures.
- Frozen control inputs are checksum-verified. The new `--replay-entry-matrix` reuses the actual chronological entry/position runners with invariant timestamps; it does not seed original trades. Comparison normalizes only known omitted legacy Bank strict-profile defaults; paper-quantity and displayed-size profiles remain distinct and have regression tests.
- Final source Application SHA256 exactly matches every historical final result and the immutable package: `4B53AAB6FA5561F8BC554E7AB88C9446B29D71B41A3E42272AC1BA0E6022857C`. Previous-local control: `4BC1BA031525EBFA85132944F737C9A16D30CB2E9D48097606643E3F9359DFC0`. Deployed historical control: `B417536E3E666EB6ACF1D8248F6398E38B013B94FAAD7175723E5935E493B16E`.
- Rejected broad causal, generic borrowed-break, Sensex terminal v8 and local-leg-anchor variants were removed from source/tests/flags. Only their ignored local evidence remains. No commit, push, remote CI, deployment, live order, recorder restart or production-setting change.

Evidence under `.local/actual-entry-20261208/`:

- `final-additional-comparison.json`: new change versus prior retained work, all three.
- `final-bank-paper-comparison.json`: longer Bank paper-quantity sensitivity, all trades and trade-offs.
- `final-versus-deployed-comparison.json`: all retained changes versus deployed historical control.
- `final-all/`, `final-bank-paper/`, `final-package/`: raw independent replay outputs and exact package.
- `final-nifty-dec7.json`, `final-bank-dec7-prefix.json`, `final-sensex-dec7-prefix.json`: final native-input reruns.
- `final-nifty-dec7-quote-audit.json`: per-fill recorded-price support.

**Bottom line:** there are real retained entry improvements, and the additional Bank correction has a small positive longer-profile result. It is not a huge all-three breakthrough, does not eliminate weak days, and reduces the explicitly listed winners. Deployment remains held as requested.
