# Independent entry qualification — 8 December 2026

Deployment held. No order, risk, stop, sizing, protection or recorder changes.
The previous2024Dec–2026 history has been inspected and is NOT a fresh holdout.

Acquire official minute index history Jan2022–Nov2024 for all three. Reuse the
existing discovery study with its corrected per-market warmups and next-open
execution. Inputs are verified by unchanged response hashes. No invented volume,
OI, option prices, depth or lot metadata.

New hypothesis: nonlinear setup/location interactions can discriminate timely
entries better than a universal EMA/extension/chop predicate. Use a separate,
transparent, small tree per market on the already-defined causal features.
No whole-day regime or future peak is a predictor.

Freeze phase: train on2022 ONLY, balance by distinct dates, depths2/3,
minimum500/1000 events perleaf, minimum30 distinct days perleaf, development-only
10/30/50/70/90th-percentile cuts,1% minimum squared-error improvement. Predictions
are shrunk by1/sqrt(distinct training days). Fit target is30minute outcome after
one extra minute's entry delay and .2R normalized friction, clipped[-3,2] only
inside training. Threshold candidates0/.1 netR; select solely on2023 chronological
portfolios with first3 trades, nonoverlap and unchanged study exits. Qualification
requires100 trades,50 active dates, no censored selected inventory, and positive
lower95% five-session-block interval. Save all eight trials and ONE frozen
candidate per market BEFORE evaluating2024. A failed selection is recorded as
failed, not forced into production.

Evaluation phase: read the immutable frozen artifact, then report Jan–Nov2024
without changing model/thresholds. Include all15/30/60minute horizons,0/1extra
minute delay,0/.1/.2R friction. Save every paired daily result, missed winner and
replacement. Separate index-R screening from actual after-cost option replay.
Never translate R to rupees or call a model qualified because it took no trades.

Before opening2024 outcomes, add a separate direct-entry-timing hypothesis rather
than relaxing the failed learned selector. Use a limit at25/50/75% retracement of
the completed signal candle's directional body, or wait for a completed pullback
and subsequent body reclaim. Lifetime is the existing two-minute opportunity
deadline, never rolled forward. Both arms keep the SAME original structural stop,
original absolute target and original horizon; delayed entries do not secretly
widen stops or extend holding time. Intrabar limit fill/target ambiguity is
conservative; unknown pending inventory censors rather than vanishes. Pending
orders reserve inventory until fill, invalidation, expiry or unknown data.
Select ONE of six timing variants per market on2023 only, using the same100trade/
50date/positive lower day-block interval requirements. Freeze before2024. Retain
every missed/reduced winner and replacement; this is still underlying-R screening,
not an actual option-after-cost profit claim.

Timing integrity correction before any2024 evaluation: seed a completed pullback
observed during the explicit one-minute submission delay; a reclaim cannot use
an as-yet-unclosed candle. A known regular-session close cancels an unfilled order,
not an invented position. Apply the existing15:00 entry cutoff identically to
both timing arms. Earlier freeze output produced by the pre-correction research
code is INVALID, retained for audit only, and must not be promoted or evaluated.

Final pre-holdout timing hypothesis: do not replace good entries universally.
Apply pending entry only to stretched (existing1.25ATR pre-trigger EMA budget)
Nifty breakout/early patterns; Bank EMA-aligned early continuations; Sensex
EMA-aligned breakouts. Leave range/reversal discovery untouched. Every other
entry uses the original label and chronological inventory path. Select six
timing variants on2023 only. Report paired daily difference and its five-session
block interval separately from absolute net profitability. Positive paired lower
interval over150 comparable days is a SCREENING improvement, not a qualified
profitable engine; production/rupee qualification still requires absolute
profitability and matched option replay. No2024 outcomes have been opened.

Second pre-holdout integrity correction: classify a next-open price already
beyond the stop as a KNOWN unfilled invalidation, not unknown open inventory.
Use verified raw next-open price at order time, never a later outcome. Both arms
skip that known rejection; actual missing paths still censor. This matches the
C# study's existing behavior. Earlier timing/model statistics without this
classification do not qualify a final comparison. Freeze corrected timing anew
before reading2024 outcomes. The original research artifacts remain unchanged.

Only a qualified independent result can advance to dated option-history and
normal production-policy replay. Contract data, replacement inventory, modeled
costs and the original stop/protection policies remain necessary for a rupee
benefit claim. Do not reuse this2024 period as unseen after reading its outcome.
