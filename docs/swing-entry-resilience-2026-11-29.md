# Bank Nifty and Sensex swing entry resilience

The separate swing scanner now waits for an affordable entry instead of buying a delayed premium spike. Bank Nifty and Sensex remain profitable in each tested 2x-target delay/cost scenario. Nifty's scanner results and the entire intraday engine are unchanged. The changes are local and have not been deployed.

## What changed

The original scanner bought the first available delayed price, even if the premium had already jumped. That raised both the entry and the 2x target, changed when stops were reached, and occupied the index while later opportunities passed.

The new plan fixes the first traded next-session premium as its reference and allows no more than 2% additional quoted premium. Slippage and fees are still charged separately. If the price is too high, the same contract remains pending for up to three supplied sessions, with entries considered through 15:00 IST. The reference cannot move upward with the price. A completed daily close through the original underlying invalidation cancels the plan.

The existing timely-quote requirement remains mandatory: the requested decision window must contain a traded quote, and the opening reference must be observed by 09:45. Pending admission requires five-minute-or-finer evidence. An unavailable window does not become a late forced entry. No alternate strike is substituted after seeing its outcome.

Bank Nifty additionally preserves the stop floor calculated from the first timely decision quote. Its effective stop is the higher of that floor and its actual-entry 30% research stop. Waiting for a cheaper fill therefore cannot lower its protection or prolong the tested losing trades. A breach cancels an unfilled Bank Nifty plan. Sensex keeps its actual-entry 30% research stop. These are separate swing-study rules, not changes to intraday exits or risk controls.

## Coverage and unchanged paths

Every supplied index session from 3 August through 27 November 2026 was replayed: 81 dates per market, 243 market-date classifications per run, including 20 warm-up dates per market. Twelve runs compare the original and revised scanner under six scenarios. Input hashes match the prior study exactly. The sampled universe contains 263 contracts; this is not an exhaustive expired-options chain.

Signal detection, expiry and liquidity eligibility, contract ranking, quantities and target calculations are unchanged. All Nifty trade arrays match the benchmark exactly in all six comparisons. Normal-entry 2x and 3x results for all three markets are unchanged, including individual winners and losers. Every selected final path uses five-minute or finer option candles, with zero daily fallback sessions.

## Results after costs

Amounts are modeled closed P&L, one lot per position, using existing NSE/BSE charges plus the stated friction on both entry and exit. Unresolved and open positions are excluded. These figures are not actual account profits or a complete portfolio result including unresolved positions.

| Scenario | Bank before | Bank after | Bank change | Sensex before | Sensex after | Sensex change |
|---|---:|---:|---:|---:|---:|---:|
| 2x, normal entry, 0.5% friction | ₹83,773.87 | ₹83,773.87 | ₹0.00 | ₹17,289.57 | ₹17,289.57 | ₹0.00 |
| 2x, 5-minute delay, 1% friction | −₹6,852.91 | ₹73,661.54 | **+₹80,514.45** | −₹14,767.13 | ₹15,523.80 | **+₹30,290.93** |
| 2x, 15-minute delay, 1% friction | −₹5,463.40 | ₹32,449.54 | +₹37,912.94 | −₹14,347.12 | ₹15,523.80 | +₹29,870.92 |
| 2x, 30-minute delay, 1% friction | ₹26,280.82 | ₹26,670.50 | +₹389.69 | −₹15,770.50 | ₹15,523.80 | +₹31,294.30 |
| 2x, 5-minute delay, 2% friction | −₹9,930.94 | ₹69,773.93 | +₹79,704.87 | −₹15,326.62 | ₹15,005.96 | +₹30,332.58 |
| 3x, normal entry, 0.5% friction | ₹45,297.39 | ₹45,297.39 | ₹0.00 | −₹5,688.17 | −₹5,688.17 | ₹0.00 |

🟢 Both markets improve under every tested 2x stress scenario. Bank Nifty's gain at a 30-minute delay is only ₹389.69; the refinement is not equally valuable at every delay. The unchanged 3x Sensex result remains negative, so this does not establish a general 3x strategy.

In the five-minute/1% comparison, combined Bank Nifty and Sensex closed net changes from −₹21,620.04 to +₹89,185.34: **+₹110,805.39**. Including unchanged Nifty, total closed net changes from ₹92,209.37 to ₹203,014.76. The revised run has 18 closed trades, nine winners and nine losers, plus two open positions and one missing-session outcome. Combined closed-equity drawdown changes from ₹68,554.24 to ₹65,760.83, and peak committed premium from ₹136,741.63 to ₹113,739.89. These are not intratrade drawdown or full unresolved-portfolio metrics.

## Every affected trade in the five minute stress comparison

The entry dates below identify actual simulated purchases; a pending entry may occur later than the original signal. Other matched closed trades are unchanged. Added positions reflect the complete chronological position sequence, not independent profitable trades pasted into the result.

| Market and opportunity | Before after costs | After after costs | What changed |
|---|---:|---:|---|
| Bank, 29 Sep 54000PE | −₹8,929.39 | −₹8,115.46 | Cheaper 12:00 entry; same 7 Oct 11:00 exit, with original decision stop preserved |
| Bank, 26 Oct 54500PE | −₹12,210.10 | −₹10,230.61 | Wait until 09:45; same 29 Oct 13:55 exit |
| Bank, 4 Nov 55500CE | +₹46,649.46 | +₹43,119.37 | Wait until 11:50; still reaches 2x, but earns ₹3,530.08 less |
| Bank, 6 Nov 57800CE | No entry in this benchmark sequence | +₹37,154.61 | Earlier position has closed, freeing this valid signal |
| Bank, 12 Nov signal for 60800CE | No entry in this benchmark sequence | +₹44,096.51 | Original contract retained; affordable entry 13 Nov 12:05, target 19 Nov |
| Sensex, 12 Nov 83000CE | −₹6,598.01 | −₹5,914.96 | Wait until 11:25; still loses, but the cheaper entry reduces the same gap-stop loss |
| Sensex, 17 Nov opportunity for 82000CE | −₹8,169.12 | +₹21,438.76 | Do not buy the opening spike; purchase 18 Nov 09:45 at modeled ₹1,100.90 and reach 2x on 20 Nov |

The former unresolved Bank Nifty 11 November position is displaced by the changed sequence. The revised Sensex 23 November position stops at the missing 25 November option session. Neither missing outcome is assigned a fabricated zero-value exit. Consequently, the closed-net difference is a resolved-trade comparison, not proof of that exact additional account profit.

## Winners we give up or reduce

**No existing winning opportunity becomes a loss, disappears or becomes unresolved in any of the six matched comparisons.** This does not mean every winner earns the same amount.

🔴 The 4 November Bank Nifty winner earns less in every delayed test:

| Stress case | Before | After | Reduction |
|---|---:|---:|---:|
| 5 minutes, 1% | ₹46,649.46 | ₹43,119.37 | ₹3,530.08 |
| 15 minutes, 1% | ₹48,308.06 | ₹43,119.37 | ₹5,188.69 |
| 30 minutes, 1% | ₹47,122.50 | ₹43,119.37 | ₹4,003.13 |
| 5 minutes, 2% | ₹46,147.03 | ₹42,654.94 | ₹3,492.09 |

At a 30-minute delay, Bank Nifty's 7 September winner also falls from ₹27,093.59 to ₹25,822.30, a reduction of ₹1,271.29. The entry is cheaper, so a target defined as 2x the entry is also lower. This releases capital earlier but gives up some profit on that individual position.

⚪ All normal-entry winners and losers are identical. Across matched comparisons, no retained losing trade is enlarged or exits later after the final Bank Nifty stop-floor correction. A profitable aggregate result is not a claim of strict improvement in every winning trade: the reductions above remain explicit trade-offs.

## Where the gains are concentrated

For the five-minute/1% test, combined Bank Nifty and Sensex closed results grouped by entry month are:

| Entry month | Before | After | Change |
|---|---:|---:|---:|
| September | −₹14,426.87 | −₹13,612.94 | +₹813.93 |
| October | −₹39,075.50 | −₹37,096.01 | +₹1,979.49 |
| November | +₹31,882.33 | +₹139,894.30 | +₹108,011.97 |

September and October still lose. The main benefit is preserving access to November's large directional moves, not solving every market regime. This is the same historical sample used to develop the rule, not an untouched holdout. No larger profitability or probability-of-doubling claim follows from these totals.

## Rejected approaches and retained scope

Opening-hour-only waits failed to preserve the Sensex recovery. Broad liquidity-first contract re-ranking introduced replacement losses and reduced normal-entry results. A shared all-in cost ceiling also rejected too many Bank Nifty opportunities at higher friction. These variants were not retained as disabled flags or alternate production strategies. The final cap limits the observed market premium; costs remain explicit in the simulation.

The unprotected waiting variant prolonged Bank Nifty losses, so it was replaced by the decision-stop floor. The original immediate-entry path remains only as a named historical benchmark for reproducible comparisons. No intraday policy, broker execution, live switches, recording or position database changes are included.

## Checks and reproducible evidence

The backend regression run passed 1,082 unit, 479 contract, four architecture and four focused endpoint tests before the final stop-floor addition. The final focused run passed 29 scanner unit tests, one separation test and four endpoint tests, including the added floor and cancellation cases. The CLI Release build and all twelve final historical runs passed. Nifty trade arrays are identical across every comparison; input hash receipts match the original study; no final run uses daily fallback. Final input load took 2.561 seconds and all twelve studies plus reports took 3.919 seconds.

- [All scenarios, matched winners, replacement trades and every date's after-cost comparison](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-bounded-protected-final/comparison.md)
- [Machine-readable comparison](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-bounded-protected-final/comparison.json)
- [Every simulated trade and session classification](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-bounded-protected-final/report.md)
- [Input hashes and timing receipts](D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/scanner-results-bounded-protected-final/inputs.json)

Bottom line: keep the tested scanner refinement local. It improves delayed-entry resilience for both markets while preserving the normal-entry paths, with the disclosed reductions in a few stressed winners. It remains an advisory swing scanner, not an enabled trading engine.
