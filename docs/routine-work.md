# Routine commands

Run from the repository root in PowerShell. Commands fail on a nonzero tool exit code.

```powershell
./scripts/tasks.ps1 status
./scripts/tasks.ps1 check -Scope backend
./scripts/tasks.ps1 check -Scope backend -Filter 'FullyQualifiedName~NameOfChangedArea'
./scripts/tasks.ps1 check -Scope frontend
./scripts/tasks.ps1 check -Scope all
```

Backend checks build and test in Release. Frontend checks run the production build
and non-watching tests. Add `-Install` to install frontend dependencies on first use
or after the lockfile changes. The helper uses the pinned Node and .NET runtimes
in `.tools` when present; otherwise they must be on PATH. .NET follows `global.json`.
PostgreSQL integration tests require Docker and `RUN_POSTGRES_TESTS=true`.
CI retains its full checks and dependency audits; the helper does not replace CI.

### As-observed replay inputs

The regular engines now have a separate input-journal implementation using the
existing durable analysis spool and idempotent SystemEvents storage. Its event
types are `ReplayInput.<market>.regular`, `.positions` and `.market-data`, with `ReplayInputFrame` details. It is not
returned by the existing EngineEvidence endpoint; do not infer it is absent or
complete from that endpoint. The existing diagnostics-key boundary protects
`/api/internal/diagnostics/observed-inputs?date=yyyy-MM-dd&market=all`; it returns
per-market integrity summaries, not credentials or raw inputs.

Each market/engine/series/day starts a new explicit checkpoint epoch. Subsequent
frames store native candle revisions/removals and source changes as deltas,
with observed clocks, sequence numbers and preceding/state/frame hashes. Replay
uses `ReplayInputTape.Apply` to reconstruct the exact observed values. Missing,
reordered or modified frames reject; never silently bridge epochs. Unchanged
input polls have minute heartbeats; these are NOT decision/execution clocks.
Only allowlisted market-data fields and paper configuration are captured; never
serialize application configuration, connection strings or broker credentials.

Capture covers exact queried spot/prior-session rows, Nifty/Sensex futures,
safe paper options/lots, OI, quote and underlying/exit inputs. Async-isolated
cycle IDs link decisions and paper fill observations to exact input heads.
Native candle ingestion is also journaled while entry evaluation is occupied;
both providers retain separate identities. No competing subscription is opened.
Recording ends at15:35; after15:40 the worker seals stable heads, drains bounded
200-row/16MB batches and audits all three sequentially. Changed late heads cause
a new seal/audit rather than a stale success receipt. New private gzip archives
under `inputs/` are mirrored/checksummed by the existing uploader; originals are
evicted only after verified upload, under the existing older-day policy. Missing
database frames can be recovered from this private copy within a1GB input cache.

Use export source `Observed` for bounded streaming NDJSON, then
`EntryRunnerReplayStudy --observed-input-audit <ndjson-or-gzip-directory> <new-output>`.
It reports load/audit timings, exact-version integrity and missing intervals.
Input integrity is NOT strategy/fill parity. The normal comparison's existing
paper fidelity now checks per-trade gross, charges and net as well as actions;
`VerifiedFinancialParity`/`VerifiedActualBaseline` remain false for missing or
different financial evidence. Never seed outcomes into an independent policy.
The normal shared comparison now loads available observed journals, reconstructs
native revisions/provider identity on recorded evaluation clocks, and fingerprints
the delta frames in frozen inputs. Mixed observed/final-bar markets and archived
policy builds without clock support reject explicitly. Unchanged polls share
immutable candle arrays. Normal research retains its strict liquidity model;
Verify against paper selects a separately labelled zero-slippage, same-observation
paper model when all three journals exist. Nifty paper sells use bid; Sensex/Bank
paper sells use LTP except the existing Bank confirmed-trail bid exit. No accepted
trades, quantities or recorded outcomes seed either simulation. Per-trade action
and financial mismatches still prevent a verified actual baseline.

The existing website replay worker queues one all-index paper-verification job
after16:05 on trading weekdays for a valid same-build pre-open receipt. The stable
date/receipt job ID prevents duplicate submissions across restarts. An after-hours
release does not substitute new code for an older receipt. This is system-owned,
not a Codex schedule. Full new-session ledger parity remains an operational check,
not something established by fixture tests or a deployment dispatch.

The phase-clock adapter keeps separate per-contract management, completed-candle
and entry observations, even at the same timestamp. It preserves the queried
bar revisions, explicit empty/unavailable reads, source receipt/freshness clocks,
and raw Bank trail book/structure/spot observations across process instances.
Original-policy audits distinguish an intact sealed input tape from continuous
engine cadence. Recorded engine pauses stay visible; they do not erase the
captured decisions. This exception cannot certify changed-policy universe
coverage or financial parity. Entry discovery uses the final acquired input
bundle in each cycle (including legacy final phases), exact queried entry bars,
and the actual quote-check clock, separately from order submission. Unfilled
synchronous paper attempts end with their cycle, not a carried synthetic order.
Observed Sensex/Bank partial fees follow their ledger's per-tranche roundtrips;
Nifty retains its allocated entry-cost convention.

For an offline, all-three day reconciliation use `EntryRunnerReplayStudy
--observed-session <journal.ndjson> <capture-manifest.json> <actual-ledger.json>
<policy-root> <approved-build-id> baseline <new-result.json>`. Approved policy
hashes and the dated receipt are mandatory; outcomes are read only after the
independent simulation. Nifty execution clocks are compared with paper-fill
receipts, retaining the later database result-write timestamps separately.
An optional final quote-directory argument enables anchored replacement-contract
runs. Run BOTH the approved old module and `current` against that same directory.
`current:SENSEX` (or comma-separated uppercase market symbols) isolates a market
while loading the approved original module for the others. Raw alternate quotes
remain hidden until independently evaluated old/new actionable entry decisions
diverge in that market. Rejected requests with no original submission clock do
not unlock unrelated earlier trades. Require the old arm to match the actual
ledger; then report every replacement and missed winner. The optional
`--audit-observed-fills <result.json> <manifest.json> <ledger.json> <quote-directory>
<new-audit.json>` checks replacement prices against recorded sides/LTP inside
the dated freshness budget. This does not model the new independent one-second
protection worker or invent books.
Native journals isolate provider AND candle interval. Frozen journals are lazy,
content-addressed `.inputs.gz` paths with checksum, size and tail/count checks;
month comparisons do not embed all raw journals in saved report metadata.

Newly frozen journals use format2 manifests and SHA256-verified gzip chunks,
bounded to2048 frames/16MiB expanded per chunk. Only two decoded chunks are cached
for indexed reconstruction; legacy format1 `.inputs.gz` paths remain readable.
Each reconstructed stream retains at most4 reducer checkpoints64 frames apart,
so nearby older-head reads do not replay the entire stream from its beginning.
The per-market/day admission limit is500000 frames/1GiB expanded, not unbounded.
DB reads use1000-row keyset pages, including equal-timestamp UUID ordering;
provider retry buffers cannot load an entire day. Archive recovery scans have a
separate8GiB all-market budget and256MiB per batch, not a shared256MiB session
allowance. Frozen chunk writes preserve1GiB of free disk for recording.

Normal comparison jobs checkpoint each validated market/date input privately,
with frozen quote/journal references bound to the job/request/execution build.
Restarts reuse those inputs; checkpoints are NOT published partial reports.
Corrupt checkpoints fail explicitly. Comparisons retain at most128 completed
stage timings, reset a10-minute input/30-minute simulation/3-minute ledger-save
stage budget, and retain the existing2-hour total/work-window deadline. Per-date
timeline/baseline/proposal progress identifies the slow step. Transient I/O and
timeout failures retry at most3 times; invalid provenance/configuration does not.
Completed gap-market/baseline checkpoints continue to be reused. In-progress
simulation itself restarts from its immutable inputs, not an unverified fill state.

Verify against paper may use complete sealed journals plus the valid same-build
pre-open receipt when the separate recorder manifest contains interruptions.
This is ORIGINAL-policy verification only: both code/settings must match the
receipt and the dated contract universe must exist. It does not grant general
candidate coverage for changed strategies or bypass per-trade/action/cost/P&L
reconciliation. Management-only evidence cannot certify a full regular session.

Clock protocol v4 keeps policy-evaluation and raw pre-execution clocks separate
from journal availability. Original-policy paper fills wait for an explicit
execution clock and entry-quote provenance; recorded prices/quantities/outcomes
never instruct the policy. Availability and source-age checks remain mandatory.
Nifty's final revalidation clock/rows are retained separately from entry bars.
Nested invalidation/failed-setup checks retain their own sampled clocks too;
they do not reuse the earlier entry clock. Quotes keep explicit read receipts
and scope the original freshness check to that phase, never to later polls.
Entry snapshots never overlay invalidation, failed-setup or continuation arrays.

Website journal tails persist in `analysis-evidence/input-tails/`, one atomic
receipt per dated stream epoch, BEFORE its frame append. A restart can seal all
surviving epoch tails; a receipt pointing at an unpersisted frame fails validation
instead of certifying an earlier tail. Frame `PolicyBuildId` binds original-policy
verification to the selected approved module MVID. Mixed builds reject completeness;
legacy unbound frames are not retroactively certified by new metadata.

### Recorded-source inputs for offline entry comparisons

`tools/ReplayInputExport` is an operator-only, bounded database export, not a
web endpoint or scheduler. Run its built DLL with `<yyyy-MM-dd> Groww|Upstox|Observed
<new-output-file>` through the authorized secure operations environment. It reads
the existing connection configuration in memory (or `REPLAY_EXPORT_DATABASE`),
uses a repeatable-read **read-only** transaction with statement/lock timeouts,
and refuses to overwrite output. Never print or save the connection string.
It exports seven days of one-minute index candles and the selected dated
confirmation future's volume separately for all three indexes, with provider,
future identity and export provenance. It does not certify complete coverage,
freeze strategy settings, or reconstruct intraday provider switches.
The export excludes pre-open/after-close candles (regular session 09:15–15:30
IST) and includes the dated `PaperPositionOpened` evidence, bounded to 1,000
receipts. Use the receipt's reasons/entry route, not the generic position strategy
label, to distinguish primary and supplemental entries. The offline study loaders
apply the same regular-session restriction to older native exports.

Use this rather than display-fallback chart candles when the engine used a
different provider. Existing chronological study tools reuse the production
`HistoricalQuoteProjection`, preserving real Groww quote receipts and valid
Upstox index observations; old quote caches have a distinct version. Neither
quotes nor missing depth are synthesized. Compare both policy binaries against
identical inputs and costs; report unsupported fills separately from completed
windows, and do not equate reconstructed-policy P&L with the actual ledger.
Before calling a scenario an actual-trade improvement, run the original policy
against the same session and compare independent output to the closed ledger:
`EntryRunnerReplayStudy --actual-parity <daily-diagnostics.json> <market>
<baseline-replay.json> <new-audit.json>`. It compares individual entry/exit times,
prices, quantity, gross, charges and net, and rejects omitted/phantom trades or
unsupported execution. Aggregate proximity is not parity. A mismatch leaves
verified improvement unavailable; never add a modeled difference to actual P&L
or mix unchanged actual markets into a claimed full-replay result. Native final
bars are not an as-of input tape: retain provider switches and candle/futures
revisions as separate unresolved requirements where those versions are absent.

For a separately labelled Bank paper-quantity sensitivity study use
`EntryRunnerReplayStudy --bank-paper-quantity-window <directory> <date>
<start-IST> <end-IST> <new-result.json>`. This retains recorded prices, modeled
slippage/costs and ordinary bid/offer-or-LTP pricing, but does not require the
displayed book to cover the whole configured quantity. It is NOT observed-paper
parity or evidence of executable live fills. Compare both arms in this SAME
profile; never mix its totals with the default displayed-size study. The default
`--bank-window` remains unchanged. Missing prices still prevent a supported result.
For a deployment whose successful CI run is visible by URL but not yet in GitHub's
workflow-list index, pass its run number with `deploy -Ref main -RunId <number>`.
The helper verifies the run's branch, event, commit, result and checked package
before dispatch; a run for another commit is rejected.

## Upstox replay and paper-data backup

The website's paper-data adapter uses the existing read-only analytics credential;
HDFC remains pending and live broker execution remains Groww-only. Nifty, Sensex
and Bank Nifty each persist their own preferred provider. Index/futures native
minute histories are kept warm separately by provider, never spliced into fake
candles. Quotes retain the 30-second source-age rule; derivative books require
positive, uncrossed bid/ask prices and quantities.

Groww failure switches paper inputs to valid Upstox data. The continuity worker
checks streams every trading day and restores Groww after two successful readiness
checks at least 15 seconds apart; if backup fails, a verified primary can resume
immediately. Recovery checks current native candles, index/futures quotes and open
option contracts, including Nifty's original paper ledger. Source changes retain
order IDs, partial fills, position/risk state and entry idempotency. Both feeds
unavailable means fail closed, not stale simulated fills.

Market data and live execution are independent. A fresh valid Groww OR Upstox
option quote can support an armed live entry at the selected execution broker.
The old global backup-day marker is ignored and no longer written. Before
submission, verify the exact option's price and positive uncrossed bid/ask depth
within 30 seconds; recheck paper-entry age/open state and selected arm/broker
after the bounded quote request. Never revive old paper trades or retry an
uncertain broker submission blindly. Existing-position protection, reconciliation,
sizing and broker ownership remain unchanged. Controls show ON/OFF separately
from per-market/per-broker Blocked/Monitoring/Unverified receipts and reasons,
refreshed every five seconds while open. Display receipts are not risk permissions.

Chart previous-close lookup excludes exchange-confirmed holidays through the
cached public Upstox market-holidays calendar, independently of the active feed.
No broker credentials are needed. It retains the strict completed closing-minute
requirement on real trading dates; it never labels an arbitrary intraday price
as a close. Cached verified holidays survive refresh failures in-process; unknown
days do not get silently skipped. This display-only calendar does not gate trading
or recording. Calendar reference: https://upstox.com/developer/api-documentation/get-market-holidays/

With `ReplayBackup:Host=Website`, the website continuously records read-only
Upstox snapshots independently from the Groww recorder. It uses the shared
contract planner and private archive, with a renewable blob lease preventing
duplicate backup owners during worker overlap. Each index has its own request/retry loop;
one slow index cannot delay the other two. Independent mode archives every fresh
backup snapshot without depending on Groww or the recorder heartbeat. The legacy
recorder-only mode retains its bounded 45-second warm buffer and flushes it when
primary data is missing/stale. Coverage health explicitly lists unmapped contracts
and per-market request/storage failures. A fresh observation with unchanged
depth is retained without treating its displayed quantity as replenished.

It never connects Upstox to order execution. The private quote archive tags the
broker, trade time, receipt time and unchanged-liquidity identity. Since the
Upstox snapshot timestamp is not an exchange book timestamp, only separate
**Upstox-assisted replay/strategy-comparison** results use these quotes. Both
comparison arms use the same observations, costs and execution settings; their
checkpoint survives a worker restart. Strict replay and its evidence requirements
remain unchanged. A monitored gap is bridged only with a continuous
per-contract path, not just a healthy sample from another contract.

Maximum supported plan: 500 instruments across the three indexes; at most three
quote requests every four seconds with the paper quote cache (1,350 per 30
minutes before latency/backoff). On-demand paper quotes batch up to 500 contracts
at most once every three seconds (600 per 30 minutes), reusing warm collector
quotes first. Combined quote budget is at most 1,950 per 30 minutes. History and
chain endpoints have short shared caches. Limits are per API/user, so additional
external consumers require a budget review. HTTP 429 honors the broker's retry
delay; authentication errors back off for a minute. Pre-open calls check authorization
and contract availability without treating yesterday's quotes as fresh. Credential
expiry metadata generates a seven-day warning; actual broker responses remain
the authentication check. Official limits:
[full quotes](https://upstox.com/developer/api-documentation/get-full-market-quote-v3/),
[rate limits](https://upstox.com/developer/api-documentation/rate-limiting/).

An authorized website-and-recorder rollout must use the checked main package.
To configure the recorder's credential from the current user's encrypted Windows
store, first dry-run, then activate only when capture is idle:

```powershell
./scripts/set-upstox-replay-backup.ps1 -Activate -WhatIf
./scripts/set-upstox-replay-backup.ps1 -Activate
```

After BOTH hosts have deployed the new checked package, transfer backup ownership
outside capture, using its exact Infrastructure DLL SHA256:

```powershell
./scripts/set-upstox-replay-backup.ps1 -Activate -IndependentWebsite -ExpectedInfrastructureHash <checked-package-sha256>
```

This verifies both package identities, disables the recorder's Upstox polling,
then configures the read-only token on the website. Groww capture and trading
settings are unchanged. The token remains on the recorder for after-hours
missing-minute candle repair. Do not activate this mode on older binaries.
Independent mode archives all fresh Upstox option samples; only the assisted
replay path reads website backup shards. Strict fills cannot use these books.
Health includes separate primary/backup storage and per-market missing-contract,
authorization, persistence and expiry warnings. Private `upstox-backup-health.json`
is separate from `recorder-health.json`; neither heartbeat alone proves depth.

After-hours candle repair tries Groww first, then Upstox for still-missing index
and confirmation-futures minutes. Exact catalog identity, expiry and lot checks
are required. Upstox research candles have separate provenance and never overwrite
recorded trading candles. Current-IST-date repair uses Upstox intraday candles,
including after close; prior dates use its historical endpoint. Replay prefers
Groww repairs and labels backup minutes.
Official [historical API](https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/)
and [read-only Analytics Token](https://upstox.com/developer/api-documentation/analytics-token/).

The recorder-only command updates only the recorder application settings; App Service
may restart it. The token must never go into Git, command-line arguments, the
unapproved hosts, or diagnostic output. During a live session, validate
the recorder's persisted `lastUpstoxOptionWrittenAtByMarket` on a real Groww
gap. An empty backup dictionary on a healthy primary stream is expected only in
the legacy recorder-only warm-buffer mode. In independent website mode, every
planned market should persist fresh backup snapshots during the session even
while Groww is healthy; inspect website backup storage separately from recorder storage.

## Backup/restore verification

See [the recovery runbook](backup-restore.md) for current Azure backup evidence,
isolation requirements and the no-cost synthetic database/key-ring drill.
It must never target a production database or start trading hosted services.

## Daily production analysis

Start with [the operational baseline, sizing checks and promotion criteria](strategy-review.md).

After the diagnostics-capable build has been deployed, query production directly
without opening the UI or exposing PostgreSQL:

```powershell
./scripts/tasks.ps1 analysis -Date 2026-10-22 -Market all
./scripts/tasks.ps1 analysis -Date 2026-10-22 -Market nifty
./scripts/tasks.ps1 analysis -Date 2026-10-22 -Market bank-nifty
./scripts/tasks.ps1 analysis -Date 2026-10-22 -Market sensex
./scripts/tasks.ps1 ops -Date 2026-10-22 -Market all
./scripts/tasks.ps1 replay -Days 30
```

Read `engineHealth` for **each index first**, even on profitable or zero-trade
days. Report failures by step, count and IST time range; distinguish engine
events from decision candles. Retries, slow-cycle warnings and data gaps
can overlap; they are not lost trades. Missing health evidence is unverified,
not a clean session. Do not use today's provider snapshot to explain old dates.

The command obtains the dedicated diagnostics key from the Azure App Service settings
without printing it, calls the bounded read-only endpoint, and emits JSON. It requires
authenticated `gh` and `az` sessions with access to the existing application. The API
does not accept SQL and returns 404 when the key has not been configured. Do not copy
the key into source control, command history, logs, or chat.

`ops` returns the persisted 09:05 readiness check, 10:30/12:00/14:00 no-trade
explanations, 16:00 daily result and 16:05 telemetry audit. `replay` returns the
existing bounded strategy replay without browser navigation. Operational automation
is evidence-only: it cannot change strategy settings or place orders.

The 16:20 replay-input audit keeps the primary eligibility gate and separately
checks per-planned-contract price/book coverage across Groww and Upstox. Metrics
report backup-covered and remaining uncovered **contract-seconds**, not market
downtime, fills or P&L. An unavailable executable book can reflect illiquidity,
not just recording loss. Failed/attention audits retry after 30 minutes, at most
three runs per market/day; successful audits are not repeated.

For a compact new-chat handover without reading the full history:

```powershell
./scripts/tasks.ps1 context
```

This combines the stable `docs/project-state.json` manifest with the current branch,
commit and working-tree state. It never reads credentials.

## Replay contract coverage

Normal Nifty, Sensex and Bank Nifty contract discovery uses
`RegularOptionContractSelector` in trading, recording and replay. Same-day
expiry is excluded for these regular paths; Hero Zero/pair selectors are not
changed and pairs remain outside the normal replay feature.

The independent recorder saves a pre-09:15 IST contract preflight with the
website policy fingerprint, selector version, per-market expiry/strike bounds,
guarded underlying-price intervals and actual price/depth subscription cost.
This is a bounded recording plan, not unlimited coverage of future strategies.
Capture health exposes the preflight and flags missing verification or a
session moving beyond contract coverage. Existing freshness and genuine gap
checks still apply independently. A successful preflight is not proof of
complete quote recording or a completed session.

Historical Replay submits durable after-hours jobs. Use **Verify replay against
paper** for the original pre-open policy and recorded ledger, or **Compare
strategies** for a strict shared-clock range. The **Compare with gaps** button
uses the selected market and the “To” date; it compares only common, supported
windows and shows independent flat-start windows separately. Reopening the
panel reconnects to the last saved request. Never use a partial-window result
as a verified full-day or cross-market P&L result.

Before comparison, both frozen configurations must have every possible selected
contract across the observed session price range in the saved manifest, with
matching dated expiry, strike, lot and tick metadata. Unsupported dates are
excluded for both versions with contract-specific reasons shown in Historical
Replay. Unknown/legacy selector protocols or missing manifests are not certified.
A compiled strategy emitting an out-of-manifest candidate rejects the replay
with HTTP409; it cannot silently omit that candidate or invent an execution.
Coverage checks never restrict live entries to the recorded band, and never
backfill missing historical depth or change trading risk controls.

## Deployment

For entry-module edits submit the [decision-impact review](strategy-review.md) alongside the existing entry-path evidence, including for engineering-only changes. CI requires a technical review, not a financial backtest. The optional financial assessment is separate from publication and deployment.

Routine main releases automatically choose app-only or full provisioning. App-only requires a verified baseline from the previous successful deployment, identical infrastructure inputs, and matching Azure resources. A missing, expired, changed or unreadable baseline takes the full path. Set `force_infrastructure` in the workflow dispatch form for a deliberate reprovision. The workflow summary records the path. The first release containing this optimization performs a full deployment.

Before removing or replacing a regular entry path, run the database-backed
entry-path impact check over recent completed sessions. Supply the strategy
labels that the proposed change would remove, using PowerShell `-like` patterns:

```powershell
./scripts/check-entry-path-impact.ps1 -Market sensex -From 2026-10-26 -To 2026-10-30 -RemoveStrategy 'Research|*','PaperOnly|persistent-directional-thesis-v1|*'
```

For an entry-code PR, add `-ReviewId <unique-lowercase-name>` to save a
secret-free JSON review under `docs/entry-path-reviews/` and commit that file
with the code change. Use a nonmatching removal pattern (for example,
`'__no_removed_path__'`) when modifying or adding a setup without removing an
existing one. CI checks the changed entry-decision modules and fails if a new
review is missing, inconsistent, or has no historical regular entries to
compare. The deployment preflight requires successful push CI, so this also
blocks deployment of a known failing review. CI validates the saved evidence;
it does not have production diagnostics access to independently re-query it.

It excludes Hero Zero, Expansion Pair, and pyramid add-on legs so these cannot
mask loss of regular entries. If all observed regular paths are replaced,
report zero retained entries and the actual removal patterns. This is a
valid impact report, not proof of replacement trades or profitability.
Never substitute a nonmatching removal pattern for a full replacement.
The separate strategy review and deployment checks still apply.
Record the path counts and limitations in the task handover. This check is
read-only and requires the existing Azure diagnostics access.

The live execution worker uses persisted paper fills and position lifecycle events
for quantities and exits. It does not apply a separate research-promotion gate or
five-lot size. The deployment workflow sets and verifies
`LiveExecution__PaperParityMode=PaperFillAndLifecycle`; server startup rejects a
different mode. Live entry still requires daily arming, and broker reconciliation
and duplicate-order protections remain. Closed paper trades are not replayed.
Expansion-pair legs remain explicitly blocked from live execution because their
₹0.05 floor stop cannot be protected by the current Groww stop-limit order. Do
not present local tests or broker acceptance as guaranteed live parity.

After the desired commit has been pushed and deployment authorized:

```powershell
./scripts/tasks.ps1 deploy -Ref main -DryRun
./scripts/tasks.ps1 deploy -Ref main
```

`deploy` now resolves the remote ref to its exact commit and requires a completed,
successful push CI run for that commit before either the dry run or dispatch can
proceed. If CI is pending, missing, or failed, it stops without sending a deployment.
Fix the reported CI issue, push a new commit, and retry only after that commit's
full backend, frontend, and dependency-audit checks pass. This preflight prevents
known build/test failures from consuming a deployment run. Main CI runs the protected-session
and remaining tests as disjoint sets, then packages the checked Angular and .NET outputs.
Deployment accepts only an unexpired package from that successful main push run. Before
Azure sign-in it verifies the workflow, repository, commit, attempt and package checksum;
it never rebuilds or reruns tests. All Azure safety and post-deployment checks still run.
If the package has expired (30-day retention), rerun the entire CI workflow on that commit.

Requires an authenticated GitHub CLI with workflow dispatch access. This invokes
the existing `azure-deploy.yml` with its required `deploy=DEPLOY-LIVE` input.
It deploys only the checked remote main commit, not uncommitted or unpushed local work.
It neither commits nor pushes changes. The current workflow enables the controlled-live
build while setting trading mode to Paper; older paper-only deployment descriptions
do not describe all current capabilities. Consult the workflow before changing it.

Dispatch returns a workflow progress page and stops. It does not poll for a run ID
or wait for completion. The workflow itself checks health and deployed commit identity.
Report dispatch acceptance separately from deployment success.

Only when status or troubleshooting is requested:

```powershell
./scripts/tasks.ps1 runs
./scripts/tasks.ps1 failed-logs -RunId 123456789
```

`runs` takes one snapshot. Failed logs print to the terminal; review for sensitive
information before sharing. Neither command schedules monitoring.

## Chat handover

Keep `docs/handover.md` short and current. Update it when a major task finishes or
before moving chats: outcome, relevant files, checks actually run, outstanding work,
and links. A new chat can start with: "Read AGENTS.md and docs/handover.md, then
work on <specific task>." Record facts, not assumptions about production state.
