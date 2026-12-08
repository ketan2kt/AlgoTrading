# Overnight engine research — 8 December 2026

## Objective and release boundary

Find substantial after-cost improvements separately for Nifty, Sensex and Bank
Nifty, including entry/exit interactions, replacement inventory and reduced or
missed winners. Production remains unchanged during research. User conditionally
authorizes deployment only after the requested substantial all-three result is
demonstrated, results are shown, required checks/CI pass, and capture has ended.
The previously measured modest Bank gain does not meet this release condition.

Use fixed quantities and original hard stops first; raising exposure is not an
improvement. A discovery headline is not sufficient. Require independently
simulated portfolios, matching inputs/costs and supported boundaries. Disclose
all losing replacements, reduced winners, data exclusions and profile differences.
No promise of a positive result is a substitute for evidence.

## First falsifiable hypothesis: early premium protection cuts recoveries

Use the permanent offline replay policy-composition tool, never live settings:

1. `Baseline`: exact existing policy object, not an approximate reimplementation.
2. `NoProfitTrail`: suppress protective-stop updates and the additional Bank
   confirmed-trail exit. Retain entry logic, partials, target extension, failed
   setup/reversal exits and mandatory original hard stop/deadline. This also
   removes break-even/reversal stop increases, explicitly not just one fraction.
3. `FixedTargets`: original hard stop, original target and deadline only; no
   discretionary exit, partial, add-on or target extension. The existing replay
   engine enforces those mandatory bounds and prices later fills.
4. `TrailAfterOneR`: original management, but stop increases and Bank confirmed
   trail cannot arm until the already observed premium peak reaches original 1R.
   No future peak/candle is used. Other exits, partials and targets are unchanged.

All profiles run all 57 existing dated attempts. Bank also uses the separately
labeled longer recorded-price/paper-quantity profile so a short strict prefix
cannot disguise replacement losses. Compare daily and per-trade results, not
removed losers alone. Verify the diagnostic decorator preserves entry/deferred
admission, original stop/target, and baseline identity with unit tests.

## Broader historical validation

Reuse checksum-verified official minute history 2022–2026 for all three rather
than downloading it again. Keep historical chart/R screening separate from
recorded-option-price rupee results. All earlier inspected periods remain
previously inspected; do not rename them untouched. A chronological walk-forward
rule must fit/select exclusively from earlier dates, be frozen before its next
test block, and expose every block, costs/delay stress, replacements and winners.
Record the full trial ledger. Previously rejected tree/ridge/pullback variants
are not silently rerun and rebranded as new evidence.

The substantial-improvement release screen will not pass on one winning date,
a shorter supported prefix, increased quantities, fabricated option/depth
observations or normalized-R gains presented as rupees. Before conditional
deployment, require a material per-index improvement over complete comparable
option windows and no material aggregate destruction of existing winners, plus
stable positive cross-period evidence. If not met, continue independent research;
do not deploy a modest or losing candidate merely because it was implemented.

Method references: [Upstox historical-candle documentation](https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/),
[expired option history](https://upstox.com/developer/api-documentation/get-expired-historical-candle-data/),
[backtest-selection risk](https://www.davidhbailey.com/dhbpapers/backtest-prob.pdf).

## Evidence ledger

No new strategy candidate has met the conditional deployment screen yet.

Final state: the substantial all-three performance objective remains UNMET.
All research jobs and collectors finished. No overnight strategy was promoted,
no CI/push/deployment was started, and production trading/capture was untouched.
Earlier accepted local entry/engineering work remains preserved separately.

Seven direct/contextual profit-management comparisons completed 57 dated strict
attempts plus 19 longer Bank attempts each. Blanket no-trail gains ₹39,285.09 in
the longer Bank profile, but cuts/replaces many original winning moves. Fixed
targets lose ₹25,640.90 there; structure-confirmed targets lose ₹23,968.77. Their
larger positive strict-prefix totals are not release evidence. Every replacement
and reduced winner is retained in the ignored result files.

Annual and monthly nonlinear chart-context models have not qualified across all
periods/markets. No such model is imported by the application. Older event files
lacked the current known-invalid-next-open marker; the research importer now
derives that rejection only from an exact observed next-open clock/price, not
from a later candle. Four causal integrity tests pass; original data is unchanged.

## New information hypothesis, frozen before held-out option outcomes

The isolated read-only Groww exporter returned real expired option candles,
volume and OI for Nifty/Bank in2022 and all3 in2023/2024. A bounded calendar sample
now requests the next complete session on/after calendar days5 and20 each month,
Jan2022–Nov2026:118 dates, at most708 contracts. Reference strike selection uses
the strictly previous session's observed close. No profitable-day selection.
Earlier illiquid/unlisted Sensex contracts remain unsupported, not zero-P&L days.

Test actual option-specific information: own/opposite premium strength, relative
volume, OI changes, paired time-value/undiscounted-IV proxies, empirical price
sensitivity, remaining expiry time and premium risk versus observed volatility.
Reuse existing causal pattern events and native context rather than another
index-only indicator stack. These derived proxies are not provider-certified
historical Greeks or bid/ask depth.

Freeze six management actions: full targets0.5/1/2/3 initial-risk units; a
reference1R target with70% peak trail armed at0.75R; and40% partial at0.5R with a
3R runner. Original catastrophic stop is frozen10% below the admission quote;
adverse fill slippage cannot widen that absolute stop. New stops
become effective only after the observed candle; stop/target ambiguity is
adverse-first. No future peak or retrospective full-day regime is a predictor.
All six actions can run until15:15; there is no arbitrary one-hour exit clipping
large sustained moves. This rule is frozen before any2026 option-outcome summary.

Train separate small action-value models on dates through2024, select only on
2025, freeze before opening2026 option-outcome summaries. Primary modeling uses
0.05% adverse fill slippage per side plus the exact current application's
brokerage, STT, exchange, IPFT, SEBI, GST and stamp-duty arithmetic. The current
tariff is applied uniformly with reference650N/150Bank/100Sensex units; historical
lot execution is not certified. Stress uses0.25% slippage and1.5xfees, with
0/1additional-minute delays. These
are normalized premium-risk research results, NOT actual current-engine rupee
P&L. Any candidate must then pass native recorded-option-price engine replay,
unchanged capital/risk controls, replacement/winner accounting and required CI
before conditional deployment.

The same frozen model family also runs a native-index-features-only ablation,
selected on2025 independently. All six market/view model identities are written
before either view's2026 portfolio summaries. Compare both cash-weighted and
risk-normalized outcomes, with3,000paired-day bootstrap samples; a positive mean
alone is not a passing research screen. Historical reference-unit cash estimates
remain distinct from native engine rupee proof. No research screen automatically
authorizes release: winners/replacements and native unchanged-risk replay remain
mandatory.

Historical timestamps without timezone are explicitly Indian local;15:30
closing points are excluded. Zero-price/unobserved minutes remain unavailable.
Only completed helper attempts are ingested. The helper halts on auth/quota
boundaries and by08:30IST; it never renews a token, places orders or starts host
services. No authentication policy was weakened: Azure's existing bearer session
accesses the isolated helper while SCM password publishing stays disabled.

## Calendar cohort1 result and new, independently dated contract cohort

First118attempts complete; raw sample-snapshot-final.zip retained. Its isolated
server helper has been verified stopped and REMOVED. Conflicting provider-minute
revisions are not resolved by choosing the more profitable price. The reusable
reader now retains other observations and explicitly quarantines only conflicted
minutes; the first benchmark froze its earlier whole-contract quarantine source.

First benchmark option-action-values-final-v2 did NOT qualify. The prior-close
contract universe supported only15Bank selection dates and10Sensex training dates
as whole paired windows. Nifty's option model improves the generic-reference
21-date2026 cash estimate263709.87, but only28076.92 with one-minute delay;143
reference winner identities are missing in that delayed scenario and its paired
gain CI crosses zero. The2025-selected index-only view loses110147.01 against the
delayed reference. These are reference-unit historical candle estimates, NOT
actual-engine rupee benefits. No model/candidate was deployed or wired into app.

The next bounded cohort tests actual contract representativeness rather than
retuning2026 losses: calendar thresholds10/25, excluding cohort1 dates,118dates
Jan2022–Nov2026. Contract reference is the close available at the FIRST existing
causal detector signal, independently for each market. Source reference clocks
and checksums saved in asof-sample-plans/manifest.json; no later daily range,
future peak or P&L selects a contract/date. Years are interleaved for balanced
coverage if the existing-token/deadline boundary interrupts collection.

Same six actions, features, models, threshold grid, cost/delay stress and passing
rules stay frozen. Old cohort<=2025 may augment training/selection. Old2026 dates
are EXCLUDED from new test metrics; --test-plan pins the new calendar-date
manifest before model selection. View/threshold chosen using2025 only. Any new
positive screen still requires native quote-policy replay and winner accounting.
This is not permission to deploy a generic research recipe as the current engine.

Before cohort2 outcomes: correct the offline research's whole-date-only discard
to include paired completed-position prefixes on partial dates, consistent with
the existing native comparison. Train only genuinely observed action labels;
censors stay unknown, never zero. After the first unsupported entry, only the
common last FLAT prefix is comparable; no forced exit, fabricated fill or resumed
inventory. A candidate that shortens the control-supported prefix CANNOT pass.
Full completed-date subset is ALSO reported and must not worsen to pass. This
is a data-support correction, not a new trading-time restriction or altered
target/stop. All date exclusions/boundaries and absent financial prefixes remain
explicit. Candidate view/threshold still selected using2025 only before the new
calendar-cohort2026 tests; old2026 outcomes remain excluded.

Winner identity losses and overlapping same-contract/side intervals are both
reported. One runner's profit is never allocated repeatedly to several old
winners; avoided losing entries cannot conceal reduced winning cash. Overlap is
descriptive, not proof of the same causal setup. Native risk/parity and individual
winner/replacement validation remain required for release.

Cohort2 helper /home/data/research-export-20261208-asof-a64120cb completed all118
attempts, final raw ZIP was retained, and the verified inactive helper was REMOVED.

## Native entry-budget consistency candidate: rejected and removed

While collection runs, tested pre-trigger ATR rather than trigger-inclusive ATR
for the main/body/held early-route extension allowance. No option stops,
protection, size or original stop/target arithmetic changed.48focused tests pass;
all57strict attempts and19longerBank attempts complete. Strict aggregate gains
1370.63375; longerBank30689.91225→34178.82325(+3488.911). This is NOT enough:
Nov20 avoids a loser(+6467.97 in the longer profile) but Nov30 loses a winning
entry and replaces it later at a worse price(−2979.06375).N/S unchanged.

REJECTED source/constants/test REMOVED, exact before-source SHA restored.
Frozen candidateD1DFF68602041EEA5BDB713FB8B8C6B47C6E87189596CD725CC526D4FF5D35E5,
results and source only .local/overnight-engine-20261208/pretrigger-budget/.
This reinforces that mechanically tightening extension can create a later entry;
it is not presented as a profitable fix. No deployment.

## Second distinct hypothesis, registered before new-cohort test results

An adaptive EARLIER profit-booking decision estimates baseline continuation
advantage over next-open liquidation, using ONLY the current known position
state, recorded option/spot features and original entry context. It cannot
cancel, loosen or delay the original hard stop, target or70%trail. Otherwise it
holds the baseline policy. No future peak is a predictor. Activation requires
current estimated NET profit>=0.1original-risk units; choose negative expected
continuation margins0/0.1/0.2R using2025 only.100trees/7leaves/depth3/minleaf500,
date-and-entry-balanced labels, clipped training reward[-3,3].

Targets are future BASELINE payoff minus next-open liquidation, learned only
from<=2024dates, refit<=2025. This is a baseline-continuation policy-improvement
experiment, NOT an oracle or claimed mathematically optimal exit. All3final
models/margins freeze before the new2026tests. Test ONLY the margin selected
beforehand; no heldout margin search. Deferred entries AND bookings get the
extra-minute latency stress; higher fees/slippage remain. Actual next-open prices
can turn a proposed positive booking negative: such outcomes remain losses.
Mandatory protection wins races. Bar fill availability is conservatively at the
interval end, not certified tick execution time. Replacements after earlier
exits, costs, missing/reduced winners and support regressions are all included.

Method inspiration: the separation of current exercise value and learned
continuation value in [regression-based stopping research](https://www.iro.umontreal.ca/~lecuyer/myftp/papers/wsc10lsm.pdf).
Independent chronological tests remain essential; no in-sample fitted value is
reported as an achieved trading return. Native engine/fill proof remains needed.

Both study CLIs now default to FIT ONLY. A separate read-only selector waits for
both all-three model freezes, reads ONLY2025selection results and verifies the
same control windows. It chooses the qualified algorithm/view/margin with best
worst-stress2025cash result per exact market; otherwise baseline remains selected.
It writes asof-algorithms-before-test.json BEFORE either new2026return file can
exist. Only the selected, development-qualified algorithm is then tested using
its SHA-verified saved model; there is no refit or margin switch on2026 results.
Unqualified alternatives leave the new holdout unopened. A model-name suffix
cannot confuse Nifty with Bank Nifty; exact declared market identity is tested.

## Pooled-data result and a distinct recent/cross-index hypothesis

The pooled-data entry and earlier-booking studies finished. None passed the
original development screen. A separately frozen positive-but-uncertain Nifty
nomination was tested on20independent complete2026dates: reference
−176755.88→candidate−113671.15; delayed−456956.60→−130817.35;
high-cost−205004.30→−143716.25; delayed/high-cost−542241.93→−158535.79.
These reduce reference losses but ALL remain negative: REJECTED, not a profitable
engine improvement. Bank/Sensex new-cohort returns were not opened for a failed
nomination. Early-booking models also failed development; no production model.

Next hypothesis freezes fit2025H1/select2025H2/refit2025, then tests a THIRD
untouched calendar2026cohort. This tests domain shift and cross-index context,
not another threshold chosen after2026returns. The cross view uses only exact
same completed-minute prices from existing Nifty/Bank/Sensex streams: relative
3/15minute progress, directional agreement, trend efficiency, EMA separation,
session progress and relative volatility. Missing current observations remain
missing. It is not a hard requirement that all markets agree. Own-only views
serve as ablations; all four cost/delay portfolios and every winner/replacement
remain visible. A positive nomination is not native-engine deployment proof.

The third exporter is /home/data/research-export-20261208-recent-b57f8d2c,
same approved read-only package,44newcalendar dates/132market plans, first-known
signal reference, all prior cohortdates excluded. No renewal/orders/settings or
production restart/deployment. Deadline08:30IST; retain final raw ZIP and REMOVE
this exact helper after verifying process termination. No duplicate collector.

Recent subset fitting initially exposed an empty-column binning error in the
installed research library. Training-only variance selection now excludes truly
unobserved/constant columns; no fabricated OI/Greeks and no test-data feature
selection.3regression tests and4cross-context causality/identity tests pass.
Frozen model/source/input hashes still gate the independent test.

## Baseline-relative management hypothesis, registered before cohort3 outcomes

Keep the reference entry direction and never suppress an entry because a model
is uncertain. Estimate each alternative management action's advantage over the
reference70%trail recipe, using only dated known features. Both a model trained
through2024 and a separate2025H1model must predict positive advantage above the
chosen margin; otherwise keep reference management. Equal estimates/ties also
keep the reference. Original absolute hard stop remains mandatory. Select only
the0/0.1/0.2/0.3Rmargin on2025H2; refit the recent component through2025 and freeze
all3before evaluating cohort3. This is a distinct policy-improvement hypothesis,
not permission to remove protection globally or claim a guaranteed advantage.

Research source/evidence stay entirely in ignored .local/overnight-engine-20261208/
baseline-relative-study.py and baseline-relative-results/.3fallback, tie and
direction-ownership tests pass. The first fit was interrupted before selection
to fix an exact-zero argmax tie; its protocol is retained separately, not a
financial trial or promoted model. The reference and candidate include all
subsequent replacement inventory/costs and every reduced/missed winner. Any
positive result still needs native current-engine validation before release.

The relative-management study finished: all3failed2025H2 nomination (worst-case
Nifty−211875.45, Bank−135024.82, Sensex−73685.84). No new test return was evaluated
for this failed alternative. The recent/cross model's Sensex nomination FAILED
cohort3: complete primary36dates95084.09→−130547.39, delayed38dates14073.23→
−92643.37, high-cost36dates−159626.50→−191228.83, delayed/high37dates−103853.16→
−145434.18. Every case worsens. This is not a production improvement or release.

All44third-cohort attempts finished. Raw ZIP retained with SHA
483CC9EFF6142E4D190EA3D5BC955BD3311C6F4ABB8B3956828E0DAB78EE2252; exact stopped
third server helper verified and REMOVED. All three temporary server helpers
are now removed; production services, authentication and trading untouched.

## Direct causal auction/entry design, frozen before its later-period validation

The separate ignored-local auction-entry-study.py tests a materially different
signal generator instead of another fitted filter on the same legacy events:
an accepted break ARMS a level, then only its first held retest may enter;
a failed auction can reverse on completed structural rejection before lagged
EMA alignment; low-efficiency ranging-edge rejection has a separate playbook.
It uses only completed prefixes and the original selected contract's known-at
clock. No arbitrary session cutoff or direction from a retrospective day label.
Original absolute10% option stop, fixed reference units and current tariff stay.

Three fixed family sets and the same six management recipes are selected using
2025H1 ONLY. All3market choices freeze BEFORE2025H2validation; no switching to
the next alternative after validation fails. Earlier/current inspected periods
stay described as inspected, not unseen. Every comparison includes replacement
inventory, original winners missed/reduced, missing execution intervals and four
delay/cost cases.4causality/first-held-trigger/symmetry/gap-reset tests pass.
No source rule has been integrated into the application. This first screen is
not native-engine proof; native-risk/admission and independent later outcomes
would be necessary before conditional release.

Direct-auction generation/selection FINISHED. All three failed2025H1: best
worst-stress cash Nifty−43980.32, Bank−41456.43, Sensex−134849.37. The frozen
choices did not advance toH2. No application rule was retained from this test.

## Different information: constituent-leader participation

The next hypothesis tests information not present in the own-index/option
pattern inputs: whether major constituent stocks support or contradict the
move. Fixed five-bank basket for Bank; those five plus Reliance, Infosys, TCS,
L&T and Bharti for Nifty/Sensex. This is NOT full historical market breadth or
dated index weighting. Current catalog identifiers are explicitly verified;
the basket was not selected by any backtest return. No stock orders are planned.

Downloaded230public official monthly historical-candle pages Jan2025–Nov2026,
without credentials, broker authentication renewal or any production helper.
Raw bytes/checksum receipts/catalog are local under leaders/. Use only2025data
for fit2025H1/select2025H2/refit2025. Features: exact-known-minute stock progress,
EMA/VWAP position, intraday participation/volume pressure and cross-stock
agreement/dispersion. Missing current observations remain missing;4causality,
direction, basket and missing-value tests pass. New43calendar option-test dates
exclude ALL three earlier cohorts and freeze before model selection. No new
option requests until a development nomination warrants them.

The current system does NOT yet ingest/journal these stock-leader inputs. A
successful offline screen would require that integration, exact input identity,
native current-policy/risk/quote tests and explicit winner/replacement proof
before conditional release. This dependency is identified now, not presented as
an implemented strategy. See official [instrument files](https://upstox.com/developer/api-documentation/instruments/)
and [historical-candle API](https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/).

## Final new-information results and cleanup

The constituent-leader study failed development for ALL3. Its best worst-stress
candidate cash was Nifty−259833.21, Bank−26006.20, Sensex−41748.36. Adding actual
IndiaVIX level, known prior-session anchor, intraday changes and price/volatility
coupling also failed: Nifty−198168.49, Bank−21663.88, Sensex−37175.78. These are
reference-unit historical research portfolios, NOT actual account losses or
current-engine counterfactual cash. A smaller modeled loss is not a profitable
system. No new43date option cohort was downloaded for failed nominations.

No live constituent/VIX integration is retained or proposed as implemented.
230stock+24VIX public historical pages and original instrument catalog remain
locally reproducible, without credentials, subscriptions or production writes.
The latest standalone code/models are ignored-local evidence only.13rejected
model/selector/tool/test sources and12generated caches were REMOVED from the
release tree; exact23source snapshot is retained under research-tools-final-source/.
No dormant candidate flag/class/model is wired into application startup.
Reusable validated historical I/O/fees, bounded plans, interval/winner accounting
and the read-only export utility remain.18generic tests pass AFTER cleanup;
72focused integrity tests passed across the research runs, not profitability tests.

Independent review byte-compared all raw archive members against extraction,
verified118+118+44completed receipts, disjoint118/118/44/43date calendar cohorts,
three compiled dataset hashes and unchanged retained application4B53. It passed;
git diff--check also passes with line-ending warnings only. Every temporary server
helper was verified inactive and removed; original raw files are retained.

A separate co-movement clock audit covered1497option-contract days. The strongest
signed spot/option return correlation was the coincident minute on556/556Nifty,
556/556Bank and382/385Sensex series; medians .880/.870/.762. This does not suggest
a common one-minute/timezone offset. Three thin Sensex anomalies do not justify
shifting original clocks or claiming perfect source/fill data. Timestamps stayed
unchanged. See source-alignment-audit.json and final-integrity-review.log locally.

Bottom line: no new tested approach met the requested all-three, independently
validated improvement/winner-preservation requirement. Conditional deployment
therefore did not proceed. This is NOT a completed financial-improvement goal,
and no background work or future monitoring is claimed. All failed-trial evidence
is retained to prevent repeating these experiments as if they were new findings.
