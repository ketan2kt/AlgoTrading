# 26 November: broader entry audit and full-month replay coverage

## Local implementation and replay follow-up — not deployed

**Status: replay performance improved and tested; a new Sensex/Bank entry improvement has NOT passed acceptance.** Both rejected entry candidates were completely removed from production source. Nifty entry rules were not changed. Hard stops, exits, profit protection, sizing, live execution and recorder remain unchanged. No push, CI dispatch or deployment.

### Findings and retained corrections

- **Sensex entry candidate rejected:** deep controlled-pullback entries were required to clear a three-bar countertrend structure when the existing ordinary -0.90ATR location budget was exceeded. The actual-entry screen flagged Nov3 13:46 (-4,044.06) and Nov26 14:05 (-6,789.04), but those are not replay savings. Chronological comparison cut Nov17's 12:18 winner (+1,315.12), replacing it with a later opposite-side +974.62. Nov18 improved +99.15, but completed modeled windows together worsened **241.35**. Nov26 was unchanged in the chronological model: its original 14:05 actual trade is not reproduced by the neutral-prior model. Removed the candidate method and selection hook.
- **Bank entry candidate rejected:** low-efficiency/high-flip breakouts needed two-close acceptance or an existing completed retest, with opposing slower-context reversals preserved. Across completed exploratory windows it removed three losing entries totaling **12,958.34**, but displaced five winners totaling **21,910.98** and introduced four replacement trades totaling **-10,481.03**: net deterioration **19,433.67** after modeled costs. Nov26 alone looked better by7,955.80; Nov25 worsened24,265.04. Removed the candidate and restored the entry-policy version. This is why excluded-loser totals cannot justify an entry change.
- **Nifty selective review:**112 actual monthly rows, no new entry rule retained. The14 explicitly linked single-signal/exploration receipts contain8 winners+60,457.60 and6 losers-50,869.48. Suppressing that lane would remove more observed winning P&L than losing P&L; it is not a proven fix. Those amounts are observed ledger results, not a replacement-entry replay.
- **Replay engine optimization retained:** HistoricalSensexSignalPolicy previously rebuilt every earlier thesis prefix at every decision. It now memoizes an identical causal prefix per policy instance. Changed bars, changed/late futures volumes, shorter/backward frames rebuild from the original supplied prior thesis; portfolio state is never cached. Thread-safe cache publication. This changes replay computation, not production trading decisions.
- **Offline study optimization retained:** content-hashed raw quote-input cache shared by both comparison arms. Includes raw shard bytes, filename set and contract selectors; preserves all quote/depth/source-time fields. Corruption rebuilds, source changes during preparation fail, atomic publication is serialized by an OS mutex across study processes. Removed a duplicate Sensex evaluation used only for outcome reporting; preserved futures-price-independence checks.
- **Study reproducibility correction:** explicit dated expiry/lot/quantity metadata; expired fallback metadata now fails clearly. Catalogs inferred from quotes cannot include instruments first observed after the replay start. Added Bank load/cache timing. These are research-runner corrections, not a new capture source or a change to strict replay eligibility.

### Candidate comparisons by date (rejected, not retained)

After-cost modeled net, rupees. These exploratory runs used identical reconstructed configuration in each arm, neutral prior Sensex thesis, recorded spot/futures volume and observed books. They are NOT actual-ledger reproduction. Sensex uses modeled paper quantity (displayed-size enforcement false); Bank enforces displayed size. No comparison is called actual money saved.

The initial exploratory runner used a09:15 start with an inferred catalog observed through09:27. That assumption is inappropriate for pre09:27 causal claims. It has been corrected, and final retained-code parity was rerun separately from09:27 with both arms using only then-observed instruments. The rejected candidate table is diagnostic evidence, not a release-validated whole-session counterfactual; early fills must not be used as proof. No code is retained on its strength.

| Date | Sensex before → candidate | S difference | Bank before → candidate | B difference | Coverage |
|---|---:|---:|---:|---:|---|
| 2026-11-11 | +8,445.24 → +8,445.24 | +0.00 | −18,906.14 → −18,906.14 | +0.00 | closed modeled windows |
| 2026-11-12 | +1,555.30 → +1,555.30 | +0.00 | −6,853.38 → −6,853.38 | +0.00 | S incomplete; B incomplete |
| 2026-11-13 | −511.00 → −511.00 | +0.00 | +0.00 → +0.00 | +0.00 | S incomplete; B incomplete |
| 2026-11-17 | +9,318.97 → +8,978.48 | −340.49 | +11,631.27 → +11,631.27 | +0.00 | B incomplete |
| 2026-11-18 | +4,036.00 → +4,135.15 | +99.15 | −10,353.82 → −8,039.46 | +2,314.36 | closed modeled windows |
| 2026-11-19 | +4,641.51 → +4,641.51 | +0.00 | +9,493.77 → +5,641.35 | −3,852.41 | closed modeled windows |
| 2026-11-20 | −3,180.51 → −3,180.51 | +0.00 | −12,915.34 → −14,501.72 | −1,586.38 | closed modeled windows |
| 2026-11-25 | −1,348.34 → −1,348.34 | +0.00 | −5,547.40 → −29,812.44 | −24,265.04 | closed modeled windows |
| 2026-11-26 | −5,731.16 → −5,731.16 | +0.00 | −43,453.84 → −35,498.04 | +7,955.80 | closed modeled windows |

Incomplete rows are only closed segments, not complete-day totals. The zero BankNov13 closed segment is not a zero-trade/full-day result.

The other12 traded dates were included in the monthly ledger/candle audit, not silently dropped: **Oct26,27,28,29,30; Nov2,3,4,5,6,9,23**. No new full-session entry-counterfactual profit is established for those dates. The earlier Bank fixed-entry exit study onNov23 is not an entry/replacement test. The inventory below covers all21 actual traded dates; it must not be represented as21 completed all-three execution replays.

#### Bank trades displaced by the rejected candidate

| IST date/time | Contract | Baseline net | Effect |
|---|---|---:|---|
| 2026-11-25 11:01 | BANKNIFTY26DEC64000CE | +7,817.05 | Winner removed/delayed |
| 2026-11-25 12:06 | BANKNIFTY26DEC64000PE | +2,593.71 | Winner removed/delayed |
| 2026-11-26 10:49 | BANKNIFTY26DEC64000CE | −7,955.80 | Losing entry removed |
| 2026-11-18 09:40 | BANKNIFTY26NOV62000PE | +5,071.72 | Winner removed/delayed |
| 2026-11-18 13:13 | BANKNIFTY26NOV61900PE | −4,897.91 | Losing entry removed |
| 2026-11-19 09:41 | BANKNIFTY26NOV62200CE | +4,842.11 | Winner removed/delayed |
| 2026-11-19 11:28 | BANKNIFTY26NOV62400CE | −104.62 | Losing entry removed |
| 2026-11-20 11:21 | BANKNIFTY26NOV63400CE | +1,586.38 | Winner removed/delayed |

Replacement details:
- Nov25 11:01CE+7,817.05 became11:02CE-5,157.31; the changed exit opened an11:58CE-8,696.97 instead of12:06PE+2,593.71. Day delta-24,265.04.
- Nov18 09:40PE+5,071.72 delayed to09:42PE+2,488.17; avoiding13:13PE-4,897.91 gave a net day improvement+2,314.36 **while still damaging a winner**, so it fails acceptance.
- Nov19 09:41CE+4,842.11 delayed to09:46CE+885.08; avoiding11:28CE-104.62 did not offset it: day-3,852.41.
- Nov20 11:21CE+1,586.38 was missed.
- Nov26 10:49CE-7,955.80 was avoided in the model; no replacement.

### Retained-code performance and parity verification

Final causal comparison: **09:27 onward**, same explicit inputs/settings and frozen baseline versus optimized code, nine dates for each market. SensexNov11/18 baseline totals return to+2,329.43/+8,605.34 after excluding the earlier exploratory start; this is a window difference, not strategy profit.

- **18/18 market-date comparisons have exactly identical serialized replay results and entry evidence.** All nine Sensex outcome-count dictionaries also match. Identical results include fills, costs, drawdown, partials and missing-execution counts; incomplete sessions stay incomplete.
- Sensex engine time over nine dates: **79.27s →21.57s (72.8% lower,3.68×)**. Loading+engine with warm cache in both arms: **101.12s →47.50s (53.0% lower,2.13×)**. Shared-machine timings, not a latency SLA.
- Separate eight-date cold/warm input-cache comparison: **73.08s →19.62s loading (73.2% lower)**. The first broader nine-date combined load/engine comparison was144.14s→46.31s; use the final causal benchmark above for the primary claim.
- Bank engine was already short; no Bank engine-speed improvement is claimed. Its inputs now reuse the cache, and its load time is explicitly reported.
- No result for Nifty replay runtime is claimed; its trading/exit logic is untouched.

Checks: replay tool Release build passes; focused backend replay suite **350passed,1PostgreSQL-dependent test skipped** (201unit,130contract,18integration,1architecture); final focused cache/reconstruction suite **19/19passed** after fixing a concurrent cache-publication race exposed by the new test. Tested cache content invalidation, contract-subset identity, corruption, missing checksum, failed source loading, changing sources and concurrent publication; thesis repeated/rewound/corrected/late-volume/concurrent frames match fresh reconstruction. Sandbox test-host IPC initially timed out; the authorized local IPC retry passed. No CI or deploy requested/performed.

Evidence: `D:/AlgoTrading/.tools/entry-refinement-20261126/`: frozen baseline package; every baseline/candidate/optimized JSON; `month-results.json`; final `causal-speed-parity.json`. Raw inputs remain in `session-analysis-20261126` and `history`. Candidate Application hash4DA6C2F5EC675886CC7B0FF0B16B6CEE3C0EAB96176035BD5EF2A65AF7FC569E identifies rejected artifacts; do not deploy or restore the candidate from those results.

**Outstanding:** the requested new Sensex/Bank entry fix is not complete. Available comparisons reject these two additional filters; they do not establish a beneficial replacement. Full-month all-three execution replay and original-entry baseline parity are not established. Keep the already released strategy fixes; retain only the tested replay computation/input-preparation corrections locally.

## Original broader audit (before this follow-up)

## Decision

Review only: no strategy, risk, recorder or deployment changes. The two fixes released today do not resolve every weak entry. Prioritize Sensex alternate-path location consistency, Bank Nifty's range-escape confirmation, and Nifty's single-strategy continuation quality. Do not apply a blanket morning/afternoon ban, stretch cap, or wider stop.

This review independently recalculated saved production daily reports for **391 trade rows across 21 traded sessions, October 26–November 26**. Includes 16 Hero Zero legs and all three requested markets; excludes BANKEX. A trade row is not necessarily a distinct strategy opportunity (partial/pyramid/specialty records must not be treated as independent signals). Entry windows are 09:30–11:00, 11:00–13:00 and 13:00 onward IST; three earlier Bank entries are separate. Saved reports span changing strategy versions and quantities: the following are actual historical aggregates, not a backtest of today's configuration.

## Actual monthly results after costs

| Market | Morning | Midday | Afternoon | Before 09:30 |
|---|---:|---:|---:|---:|
| Nifty | -50,683.07 | +40,197.94 | +82,873.91 | 0 |
| Sensex | -21,786.67 | -1,448.47 | +22,133.08 | 0 |
| Bank Nifty | -15,558.60 | +50,616.09 | -23,490.51 | +32,545.91 |
| All three | **-88,028.34** | **+89,365.56** | **+81,516.48** | **+32,545.91** |

Total net: **+115,399.61**. Afternoon Bank performance fell from +8,082.53 through Nov23 to -23,490.51 after Nov25–26. Nifty afternoon remains strongly positive; treating all markets/time windows as one weakness is not supported.

## Every November 26 trade reviewed

| Entry IST | Market/side | Actual net | Entry/exit conclusion |
|---|---|---:|---|
| 10:03 | Sensex CE | -9,218.92 | Failed breakout followed by a bounce without reclaim. Today's failed-breakout confirmation specifically addresses this. |
| 10:42 | Sensex CE | +9,128.33 | Compact continuation-base breakout; profitable even after a large prior move. Preserve. |
| 10:43 | Nifty CE | +6,179.48 | Three-strategy consensus, pullback/retest/ORB; protection operated. Preserve. |
| 10:49 | Bank CE | -7,237.80 | Context explicitly NoisyChop, efficiency21%, flips56%; accepted range escape/completed-five-minute exception admitted the breakout. Today's exit fix does not change this admission. |
| 11:06 | Bank PE | +9,988.44 | Opposite-context structural exception captured a valid reversal. Blanket opposing-context rejection would remove a winner. |
| 11:55 | Bank CE | -611.16 | The same opposite-context family failed here. The permission needs pattern-quality discrimination, not unconditional removal. |
| 12:00 | Sensex PE | -68.43 | Range-edge rejection; approximately break-even after costs. Not a large failed-entry loss. |
| 12:52 | Sensex PE | +2,209.27 | Persistent thesis; profitable, though later continuation raises a separate runner question. Reported room only0.029ATR: a blanket room veto would also remove this winner. |
| 13:00 | Bank CE | -9,085.03 | Five-bar impulse admitted while efficiency22%, flips72%. Retained structural direction takes precedence over the noisy path classification. Entry quality remains open. |
| 13:50 | Bank PE | +6,156.22 | Efficiency25%, flips72%, yet profitable. Same-day counterexample to blanket flip/efficiency veto. Today's protection fix improves its fixed-entry modeled exit. |
| 13:58 | Nifty PE | -14,650.45 | Single-strategy exploration EMA-pullback allowance, unlike the morning consensus winner. Direction looked bearish, then reversed. Later option prices continued lower; not evidence for widening the stop. |
| 14:05 | Sensex PE | -6,789.04 | Controlled early-pullback path, despite afternoon time; reported room0.186ATR, signed trigger extension-1.223ATR. Supplemental path bypasses the main adaptive evidence gate. Not fixed by today's specific failed-breakout pattern. |
| 14:24 | Bank CE | +6,302.26 | Valid opposite-context exception. Today's protection change targets giveback, not entry rejection. |
| 14:38 | Sensex HZ CE | +1,877.90 | Evaluate together with PE, not as separate directional entry quality. |
| 14:38 | Sensex HZ PE | -933.27 | Basket +944.63 net; no evidence for changing HZ entry from the losing leg alone. |

Actual today: morning -1,148.91, midday +11,518.12, afternoon -17,121.41, total -6,752.20.

## What still deserves correction/testing

### Sensex: entry-path location rules are not uniform

`MultiMarketPaperTradingService` rejects a failing `EvaluateEvidenceGate` only when `!supplementalSensexEntry`. The historical Sensex policy mirrors that exception. The alternate controlled-pullback confidence/lifecycle test can allow signed extension down to -1.25ATR when the persistent thesis agrees. It does not itself enforce opposing-level room. The mature-pullback room check in `SensexEntrySelectionPolicy` applies specifically to directional participation, not every alternate path.

Therefore a main-path room warning is not a universal prohibition. The14:05 entry was not a processing timeout: its receipt was about15.85seconds after the decision candle, and it qualified under an alternate rule. The signed extension is not elapsed time or distance traveled since the first setup. The room metric uses the nearest prior observed high/low, not necessarily a strong swing; today's profitable12:52 entry also had tiny reported room. Recommended test: reuse a meaningful defended/confirmed opposing structure and its acceptance/reclaim state across applicable paths, rather than copying a blunt0.75ATR veto or the main gate's expiry/time bans.

### Bank Nifty: directional memory and entry permission are different

`SharedMarketContextPolicy.Analyze` returns Directional whenever its retained five-minute structural direction exists, before considering low-efficiency/high-flip classification. `Admit` allows same-direction candidates, and in noisy/unestablished conditions accepts either a two-close range escape OR completed-five-minute confirmation. This explains why context can report22%efficiency/72%flips yet allow a directional entry. It is intentional hysteresis, not proof that a new entry has favorable location.

The existing anti-chase rule already defers an accelerating five-minute move of at least3ATR near its extreme. On today's native Groww spot bars, the10:49 losing CE moved approximately1.01ATR overfive minutes;13:00CE about2.22ATR. Both fall below that specific cap. The profitable13:50PE moved2.76ATR and14:24CE2.33ATR. Lowering the cap would not cleanly separate them.

Recommended test: retain slow directional memory for position management, but assess whether a new local breakout actually establishes acceptance outside the current rotation or has already failed/re-entered it. Compare every affected winner and delayed/replacement entry. Do not disable all opposite-context trades:11:06 and14:24 are counterexamples.

### Nifty: weaker single-strategy entries warrant a separate review

13:58PE used the existing exploration single-signal allowance;10:43CE had three-strategy consensus. Its last15-minute move was approximately2.79ATR and five-minute move1.29ATR on completed spot bars. That is not by itself an extreme chase diagnosis.

Across the saved monthly receipts,14 Nifty entries explicitly report the exploration lane:8 winners totaling+60,457.60,6 losers totaling-50,869.48. These are only rows with linked receipts, not complete lane population. Removing the lane would cut meaningful winners. Recommended test: continuation resumption against opposing structure and local failure state within this lane, not a new afternoon time ban or wholesale consensus-only restriction.

### Timing evidence is incomplete

The linked profit-review receipts explicitly do not establish the first actionable setup time. No `FirstActionable`/`FirstQualified` field was found in the application/infrastructure search. The final daily report retains500 recent decisions, starting14:23IST, so it does not contain the full pre-entry rejection sequence for the earlier trades. Entry receipts establish why an entry qualified; they do not prove it could have entered a specific number of minutes earlier. A useful diagnostic correction is durable setup-first-qualified, first-blocked-reason, invalidated/rebuilt, and eventual-entry receipts, using existing setup lifecycle/audit machinery. Do not call candle age setup lateness.

## Whole-month causal entry screen

Rechecked346 non-HZ trade rows with at least31 contiguous completed native Groww spot minutes before entry. Exact index symbols only, no futures-as-spot, no provider splicing, no future candles; option suffix determines CE/PE direction (some ledgers' Buy refers to buying either option). Thirty-one-minute windows exclude29 ordinary rows lacking that window;16HZ legs excluded from directional test.

A simple illustrative cap on a favorable move exceeding3ATR over15minutes would flag:

| Window | Market | Flagged winners / net | Flagged losers / net |
|---|---|---:|---:|
| Morning | Nifty | 7 / +44,832.98 | 7 / -55,603.29 |
| Morning | Sensex | 5 / +21,578.55 | 11 / -72,777.90 |
| Morning | Bank | 8 / +34,998.60 | 6 / -24,354.90 |
| Afternoon | Nifty | 11 / +73,850.52 | 5 / -32,238.55 |
| Afternoon | Sensex | 20 / +42,089.67 | 13 / -58,005.49 |
| Afternoon | Bank | 9 / +34,001.02 | 14 / -82,295.35 |

These are actual P&Ls of flagged entries, **not counterfactual savings**: no replacement/delayed trades are modeled by this screen. Threshold is an illustrative stress test, not proposed production logic. It decisively rejects the assumption that all mature moves should be avoided. The in-memory screen took3.51seconds, excluding initial file loading; it is not a full execution replay.

## What was really replayed: complete date inventory

`S` is the current Sensex chronological before/after model; `B` is Bank's current fixed-recorded-entry exit-path comparison. Zero means unchanged only within the named evidence, never a declaration of a full verified day. Nifty was unchanged in today's release; its older Nov23 morning-rule study is separate.

| Session | Actual net all3 | Sensex comparison | Bank comparison |
|---|---:|---|---|
| Oct26 | +28,396.53 | Candle entry screen only | No qualifying local bid-path comparison |
| Oct27 | +38,905.93 | Candle entry screen only | Same |
| Oct28 | +24,583.40 | Candle entry screen only | Same |
| Oct29 | +15,877.44 | Candle entry screen only | Same |
| Oct30 | -19,545.23 | Screen flags one loser; replacement unverified | Same |
| Nov02 | +34,331.31 | Candle entry screen only | Same |
| Nov03 | -7,336.21 | Candle entry screen only | Same |
| Nov04 | -29,544.90 | Candle entry screen only | Same |
| Nov05 | +55.52 | Candle entry screen only | LTP observations, no qualifying bid depth |
| Nov06 | -8,067.36 | Candle entry screen only | LTP observations, no qualifying bid depth |
| Nov09 | -9,421.32 | Candle entry screen only | Two paths unchanged; two no path |
| Nov11 | +9,319.82 | S0; completed modeled window | B0; older feed model, baseline discrepancy |
| Nov12 | -16,035.92 | S0 on closed segment; incomplete execution | B0; older feed model, baseline discrepancy |
| Nov13 | -35,510.74 | S0 on closed segment; incomplete execution | B0; older feed model |
| Nov17 | +42,093.47 | S0; completed modeled window | B0;8 receipt-based trades |
| Nov18 | -26,053.03 | S0; completed modeled window | B0;4 receipt-based trades |
| Nov19 | +51,428.48 | S0; completed modeled window | B0;7 receipt-based trades |
| Nov20 | +4,888.54 | S+5,636.75; modeled -8,817.26 to -3,180.51 | B0;11 receipt-based trades |
| Nov23 | +66,359.94 | Candle entry screen only | B0;6 receipt-based trades |
| Nov25 | -42,573.86 | S0; completed modeled window | B0;4 receipt-based trades |
| Nov26 | -6,752.20 | S+16,011.54; modeled -21,742.70 to -5,731.16 | B+4,364.10;6 receipt-based trades |

Nov10/16 have no trades in saved reports; Nov24 holiday is not a traded session. Zero actual trades is not proof a modified strategy would also have no trades.

The nine Sensex final artifacts all carry application SHA256 `5EC01EAE03AF83099CAB3121748E6E14694CA025EF870401393152B31E6AB78A`. They use reconstructed configuration/neutral prior thesis and are **not actual-ledger reproduction**. Bank's46 receipt-based cases reproduce the actual after-cost baseline;27 older modeled paths have a different evidence basis. Separate Bank chronological runs cover nine dates but differ from the actual ledger and have incomplete execution on Nov12/13/17. Thus **no completed all-three, all-month execution replay is established**. The previous answer emphasizing only Nov20/26 described changed dates, not the whole tested set.

Older Nifty morning-rule comparison on Nov11/12/13/17/18/19/20: modeled differences0,0,+14,374.26,+7,999.19,0,0,0 respectively. These use a prior artifact version and are not new results for today's release or a fresh November26 Nifty entry fix.

## Why the analysis was slow, and the bounded correction needed

Measured saved artifacts, not estimates:

-18 Sensex baseline/final runs across nine dates: **682.89seconds total**:363.98seconds archive loading and318.92seconds engine execution. Individual runs15.34–66.65seconds including loading. Today's before54.82seconds; final47.45seconds.
-Bank November26 engine execution0.86/0.90seconds before/after; its timer **does not include archive loading**. Do not compare those values with Sensex total wall time.
-`BankSessionReplayStudy.ReadQuotes` decompresses and parses each dated raw archive every invocation, then filters symbols and sorts/deduplicates. Separate market/candidate processes repeat that work. The production system already has archive hydration/cache, manifests and streamed quote paths; do not build another unrelated replay engine.
-The90-minute overall investigation also included archive access/preparation, candidate revisions, rejected-candidate comparisons, tests and release preparation. No complete end-to-end wall-time trace exists to assign the remaining time precisely. It was not a single90-minute execution replay.

Recommended research-runner work: one authoritative month manifest; reuse production contract/configuration selection and existing quote-path/cache; materialize/validate a session once and share immutable inputs across before/after arms; cache results keyed by input/config/policy hash; bounded parallel execution across independent sessions; separate preparation/load/decision/fill/report timings. Use explicit status per market/date, retain partial-day usable segments, and never silently omit unsupported days or label unresolved fills zero profit. A first-qualified setup audit would make late-entry diagnosis reproducible rather than repeatedly reconstructing it.

No source, strategy, deployment or production mutation was made for this audit. Existing valid comparisons were reused instead of spending time rerunning unchanged binaries.

## Sources

- Saved production daily reports: `.tools/morning-review-20261123/daily-*.json`, `.tools/bank-entry-sequence-20261125/trades-2026-11-25.json`, `.tools/session-analysis-20261126/daily.json`.
- Monthly native candles and current comparison artifacts: `.tools/session-analysis-20261126/`, including `comparison-summary.json`, `sensex-*-final.json`, `history/`, `bank-fixed-entry-comparison.json`, `*-candles-export.json`.
- Code: SharedMarketContextPolicy, BankNiftyEntryStructurePolicy, SensexEntrySelectionPolicy, SensexPaperResearchEntryPolicy, SensexAdaptiveSetupPolicy, SensexMaturePullbackConfirmationPolicy, PriceActionStrategies, MultiMarketPaperTradingService, HistoricalSensexSignalPolicy, DailyProfitReview; existing EntryRunnerReplayStudy loaders.
