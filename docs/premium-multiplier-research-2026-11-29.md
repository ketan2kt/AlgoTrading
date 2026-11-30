# Research on option premium doubles and triples

Research date: 29 November 2026 IST. Research only; no strategy, setting, risk-control, recorder or deployment changes.

## Decision

Concrete doubles and triples exist in our own recorded contracts. The strongest regular-trade examples are Bank Nifty and Nifty on 20 November. The strongest actual realised example is Nifty Hero Zero on 27 October. A blanket instruction to hold every trade for twice its entry premium is rejected: its apparent aggregate benefit depends heavily on one exceptional trend day and it worsens many ordinary sessions.

The recommended design direction is a separately evaluated, small directional runner, reusing existing entry/structure logic and keeping the original contract through a sustained move. Keep the ordinary protected strategy intact. For expiry trading, investigate directional HZ before adding another indicator: HZ already computes expansion direction, but buys both legs. Its opposing leg substantially diluted several observed winners. Neither proposal is a validated production replacement yet.

## Evidence scope

- Actual paper ledger: 402 closed records over 22 traded dates, 26 October through 27 November. Includes regular, HZ, expansion/pyramid and the legacy BANKEX record. Source and trade ID were used for deduplication. No live profitability claim.
- Detailed post-entry price study: all 12 available quote-cache dates: 9, 11, 12, 13, 17, 18, 19, 20, 23, 25, 26 and 27 November. Examined 36 cache files containing 20,280,265 input observations in aggregate, not claimed unique observations. Each compressed file passed its stored SHA256 checksum.
- These dates contained 181 regular entries: Nifty 31, Bank Nifty 80, Sensex 70, plus 12 HZ legs. The regular cache universes exclude HZ expiry legs; separate raw archives were inspected for those legs.
- Fresh current-engine baselines were also run for 20 November Nifty and Bank Nifty using the existing frozen EntryRunnerReplayStudy binary. Existing month-wide replay/entry-selection evidence was reused, not rebuilt into another engine.

## Actual and modeled examples

### A real realised multiple

On 27 October, Nifty HZ 22700CE entered at 24.15 and exited at 108.45, a 4.49x premium. The leg realised 27,279.08 net on 325 units. Its paired PE lost 6,095.85; the basket made 21,183.23 net on a 14,283.75 entry debit, a 148.30% return. The leg multiple and basket return are different quantities.

On 17 November, Nifty HZ 25400PE entered at 11.50 and exited at 24.60, a 2.14x premium. That leg made 8,433.73, but the opposing CE lost 7,009.19. The basket made only 1,424.54 net, or 8.87% of debit.

### Regular entries with observable target paths

These are independent one-lot quote-path counterfactuals anchored to actual entry timestamps, NOT actual profits, NOT a combined executable portfolio, and NOT a simulation of every current exit rule. Entry uses the first eligible observed ask at/after the actual entry within 30 seconds. Buy slippage is 0.05%; sell slippage is 0.05%; costs use the repository's current NSE/BSE option schedule. Hard stop is 10% of modeled entry. Bid/ask quantities must each cover one lot; crossed books and stale source/depth timestamps are rejected. A gap exceeding 30 seconds stops the scenario as unresolved. There is no interpolation through a gap.

All examples below are on 20 November. Premiums include modeled slippage; P&L is after costs. Bank lot is 30 units; Nifty lot is 65. These are correlated opportunities in the same directional move, not five independent successful sessions.

| Index and contract | Actual entry time IST | Modeled entry | 2x target exit time | 2x exit premium | One-lot net |
|---|---|---:|---|---:|---:|
| Bank Nifty 63200CE | 10:37:07 | 373.08645 | 11:58:32 | 748.47558 | +11,166.31 |
| Bank Nifty 63300CE | 10:48:04 | 367.38360 | 12:02:26 | 734.98233 | +10,933.45 |
| Bank Nifty 63500CE | 11:40:12 | 333.16650 | 12:09:40 | 668.96535 | +9,983.73 |
| Bank Nifty 63500CE | 11:52:07 | 360.73028 | 12:23:16 | 722.68848 | +10,765.04 |
| Nifty 25550CE | 11:55:11 | 129.41468 | 14:08:10 | 258.82053 | +8,328.08 |

The first three Bank opportunities also reached a 3x bid target before any qualifying observation gap or 10% stop. A separate diagnostic armed a 70% net-peak trail only after doubling, with a 3x target:

| Bank entry time | Exit time IST | Exit premium | One-lot net |
|---|---|---:|---:|
| 10:37:07 | 12:34:36 | 1,122.43850 | +22,363.65 |
| 10:48:04 | 12:39:26 | 1,102.59843 | +21,940.75 |
| 11:40:12 | 12:40:32 | 1,003.89780 | +20,012.40 |

The 11:52 Bank entry exited that diagnostic trail at approximately 2.31x, net +14,060.04. Nifty exited around 1.82x, net +6,830.21, after previously crossing 2x. Therefore a 3x objective gave Nifty back 1,497.87 versus its 2x exit. Tripling is not the universally better exit.

Raising assumed slippage to 0.25% per side left the three Bank 3x-target scenarios positive at +22,274.02, +21,988.55 and +19,932.27 respectively. Threshold crossing can move to a different quote under slippage stress; these are not identical-time fill comparisons.

### The stop-before-target distinction

Earlier entries in exactly the same day demonstrate why hindsight peaks mislead:

- Bank 63300CE at 09:52:15: the 10% stop threshold was observed at 09:59:02; 2x was not observed until 12:00:48.
- Nifty 25500CE at 09:53:15: stop threshold 10:03:04; 2x at 12:39:50.
- Bank 63200CE at 10:09:03: stop threshold 10:17:00; 2x at 11:58:36.
- Nifty 25500CE at 10:51:03: stop threshold 10:57:54; 2x at 14:14:46.

Those are not successful hard-stop-preserving runner examples. No stop was widened to count the later move.

Across the 181 regular entry anchors, later valid bids showed at least 2x the recorded entry in 15 cases: Bank 9, Nifty 3, Sensex 3. Nine had no earlier observed 10% stop, but gaps prevented certifying four paths through the target. The stricter ask-entry/size/cost walk completed five 2x exits and three 3x-target exits, all on 20 November. These are coverage-qualified counts, not an estimated population success rate. Sensex's observed 2x paths remain opportunity evidence, not verified target fills.

## Why changing every target fails

Three diagnostic exit policies were evaluated at the same actual entry anchors with one lot each:

1. Tight trail: 10% initial stop; 70% net-peak retention activates at net profit equal to 7.5% of entry debit; 2x ceiling.
2. Double: same 10% initial stop; 2x bid target; otherwise exit at the last fresh observation by 15:20.
3. Triple runner: same initial stop; arm 70% net-peak retention after 2x; 3x bid target; otherwise the same time exit.

These isolate the cost of giving a position more room. They deliberately do not reproduce the full production partial, reversal, failed-setup and runner rules. They are not proposed replacements for those controls.

Only 72 of 181 regular anchors had resolved results in both the first two policies before an observation gap. Others are unresolved/unavailable and are not assigned a zero return. The same 72 resolved under the triple diagnostic. Entries are independently seeded and can overlap; totals below are scenario sums, not an achievable account P&L.

| November date | Comparable anchors | Tight trail net | 2x target net | 3x runner net |
|---|---:|---:|---:|---:|
| 9 | 0 | — | — | — |
| 11 | 10 | -5,592.31 | -17,298.00 | -17,298.00 |
| 12 | 2 | -1,524.76 | -3,755.36 | -3,755.36 |
| 13 | 5 | -1,455.90 | -9,856.53 | -9,856.53 |
| 17 | 9 | -5,737.91 | -10,396.86 | -10,396.86 |
| 18 | 12 | -7,181.11 | -15,734.89 | -15,734.89 |
| 19 | 6 | +5,417.99 | +25,255.62 | +25,255.62 |
| 20 | 17 | +8,078.79 | +61,100.93 | +95,131.39 |
| 23 | 1 | -1,652.00 | -1,652.00 | -1,652.00 |
| 25 | 3 | -2,260.80 | -3,844.00 | -3,844.00 |
| 26 | 4 | -7,021.38 | -9,783.68 | -9,783.68 |
| 27 | 3 | -1,956.22 | +1,590.67 | +1,590.67 |
| Total | 72 | -20,885.62 | +15,625.90 | +49,656.35 |

The aggregate looks attractive, but excluding 20 November reverses the decision: tight trail -28,964.41 versus 2x target -45,475.04. The 2x policy worsened 18 anchors, improved 13 and left 41 unchanged in the comparable set. In the latest 23–27 November subset, it was 798.62 worse. These previously researched dates are a chronological sensitivity check, not a pristine holdout.

A stricter coverage check required uninterrupted qualifying observations from each entry all the way through 15:20, irrespective of which policy exited first. It retained 35 anchors. The 2x sum was +31,144.88 versus -271.11 for the tight trail; excluding 19–20 November gave -17,621.50 versus -7,001.47. The conclusion remains: concentrated trend-day benefit, not a general improvement.

An exploratory causal gate using existing-style thresholds—21-interval directional efficiency at least 0.35, aligned EMA9/21, and entry within 1.25 average one-minute ranges of EMA9—selected 14 anchors, only four with comparable resolved outcomes. Its one completed double was again 20 November. It also missed four of the five completed doubles. This is not retained as a new filter. Simply adding an ADX/efficiency threshold is not the discovered solution.

## What the current engine already does

The architecture already contains shared contract selection, causal entry selection, underlying invalidation, target extension, partial booking, profit protection and differentiated runners. Another generic runner flag would duplicate existing work.

- RegularOptionContractSelector excludes same-day expiry, selects the nearest eligible expiry and ordinarily chooses ATM/ITM rather than arbitrarily cheap far-OTM contracts. Bank can roll into a much higher-premium monthly contract after expiry. The same index move therefore cannot be expected to produce the same percentage return throughout the month.
- DifferentiatedRunnerPolicy can qualify after a partial or at 0.5R with intact current structure. It does not override every other protective exit. Target extension alone cannot produce a multibagger if a different stop exits the position first.
- The fresh 20 November current-engine run completed without missing entry/exit fills: Bank loaded in 7.52 seconds and replayed in 2.45 seconds; Nifty loaded in 4.54 seconds and replayed in 2.47 seconds. Explicit-setting modeled totals were Bank -9,130.15 and Nifty +11,414.56, not actual-ledger parity.
- In that run, Bank's 11:40 entry exited at 11:41:52 through ObservedStop; the 11:52 entry booked a partial at 11:54 and the rest through BankNiftyConfirmedTrail at 11:56:58. Nifty's 11:55 entry exited through ObservedStop at 11:56:35. Their contracts' later doubles are therefore not captured by merely increasing a target field.

## Directional HZ is the strongest separate research lead

HeroZeroExpansionPolicy already returns Buy/Sell direction from a completed candle that breaks nine prior candles, has at least 1.20x their average range, at least 0.60x average-range body, and closes in the outer quarter. The live paper entry path checks Permitted, then opens both CE and PE. Direction is not used to restrict the leg.

Reconstructing this exact expansion calculation from completed native one-minute candles at each historical HZ entry gave a direction for all eight recorded pairs. Keeping only that direction's historical leg, at its original quantity and original recorded exit, gives the attribution below. The other leg's quantity is NOT redirected into the selected leg.

| Date | Signal direction | Actual pair net | Signal-leg recorded net | Difference |
|---|---|---:|---:|---:|
| 27 Oct | CE | +21,183.23 | +27,279.08 | +6,095.85 |
| 3 Nov | CE | +1,102.05 | +5,848.31 | +4,746.26 |
| 9 Nov | PE | -10,377.66 | -3,820.44 | +6,557.22 |
| 12 Nov | PE | +31.65 | -900.02 | -931.67 |
| 17 Nov | PE | +1,424.54 | +8,433.73 | +7,009.19 |
| 19 Nov | PE | -1,318.68 | -329.71 | +988.97 |
| 23 Nov | PE | +5,101.31 | +13,021.68 | +7,920.37 |
| 26 Nov | CE | +944.63 | +1,877.90 | +933.27 |
| Total | | +18,091.07 | +51,410.53 | +33,319.46 |

This is a causal direction screen plus matched-exit accounting, NOT a standalone single-leg strategy replay. The old exit times were influenced by paired management and historical policy versions; an independent leg could exit differently. The comparison improves seven pairs and worsens one. It retains the actual 4.49x and 2.14x winning legs. Excluding the exceptional October winner, selected-leg attribution remains +24,131.45 versus -3,092.16 for the pairs.

Separate raw-archive inspection found HZ REST quote receipts with displayed books on 17, 19, 23 and 26 November, but no independent depth source timestamps for the selected legs. Those receipts are not promoted into exchange-timestamp-verified execution evidence. A receipt-qualified single-leg protection probe resolved only one example: 19 November PE, one 20-unit lot, +50.39 after costs using a 35% debit stop and existing-style 15%-activation/75%-retention protection. It does not establish the eight-session independent strategy return. Do not advertise the +33,319.46 attribution as deployable profit improvement.

## External research and its application

[OCC Options Industry Council on gamma](https://www.optionseducation.org/advancedconcepts/gamma) explains why near-the-money, near-expiry contracts have stronger delta sensitivity. This supports prioritising liquid near-expiry ATM/slightly-OTM opportunities, not buying the cheapest distant strike. It does not prove a particular Indian entry signal is profitable.

[OCC on theta](https://www.optionseducation.org/advancedconcepts/theta) explains accelerating time decay near expiry. A near-expiry directional runner needs prompt underlying follow-through; a correct eventual direction may still be a losing option trade.

[de Silva, So and Smith, Losing is Optional](https://ide.mit.edu/wp-content/uploads/2024/03/Retail_Options.pdf) documents retail losses associated with overpaying for anticipated volatility and large spreads around US equity earnings. Its practical implication here is to measure spread and premium richness, not assume a news event makes a cheap option a good purchase. Its returns are not evidence about our Indian index sample.

[Bailey and colleagues on backtest overfitting](https://www.davidhbailey.com/dhbpapers/backtest-prob.pdf) motivates rejecting thresholds fitted around the three attractive November examples. Even a nominal holdout can be compromised by repeated strategy searches. The next independently observed sessions must be evaluated without changing the candidate after each loss.

## Proposed design

1. **Keep the core protected strategy.** Do not convert every trade into a 2x/3x hold or copy one market's settings blindly to all three.
2. **Separate the small runner allocation from the core.** Reuse existing entry/continuation and risk infrastructure. Keep the original contract rather than repeatedly rolling up to a new ATM strike as the move matures. Any allocation comes from configured lots, not extra hidden leverage. Preserve the initial hard stop; model the cost of a different runner profit-exit policy explicitly. Calling it a runner must not silently bypass current protections.
3. **Use premium feasibility, not a fixed rupee price.** Compare expiry distance, moneyness, executable spread/depth, remaining-session movement and premium response. A high-priced far-month Bank contract and a low-priced expiry Nifty contract are different opportunities. Recorded IV/Greeks and quote-response evidence are needed before claiming a calibrated probability of doubling.
4. **Prioritise directional expiry research for Nifty.** Reuse HZ's existing confirmed direction and near-ATM selection. Keep the selected leg's original lot allocation; do not spend the saved opposite-leg debit on more lots. Sensex has a demonstrated wrong-direction case on 12 November, so its evidence must remain separate. Existing HZ basket behaviour and the expansion-entry hold are unchanged.
5. **Evaluate complete campaigns, not independent peak sums.** A retained runner occupies capital and may suppress or replace later entries. The production decision needs chronological replay with those portfolio effects, current exits, partial-fill costs and ordinary losing sessions included. The current result identifies real opportunities and a specific architecture to test, not a ready-to-deploy all-market edge.

## Reproducibility and retained evidence

- Actual ledgers: `.tools/morning-review-20261123/daily-*.json`, `.tools/bank-entry-sequence-20261125/trades-2026-11-25.json`, `.tools/session-analysis-20261126/daily.json`, `.tools/entry-fixes-20261127/daily.json` under D:/AlgoTrading.
- Native minute inputs: `.tools/entry-fixes-20261127/month/chart-inputs.json`. Only bars whose open time plus 60 seconds was no later than entry were used for entry-time features and HZ direction. Five-minute descriptive checks used only completed groups; no future high/low was used to choose direction.
- Immutable quote inputs: `.tools/entry-fixes-20261127/month/<date>/.replay-study-cache/*.json.gz` and paired `.sha256` files. Raw HZ archives are the dated `.ndjson.gz` files, inspected from 08:50 through 09:50 UTC where present.
- New existing-engine outputs: `.tools/entry-fixes-20261127/bank-multiplier-baseline-20261129.json` and `nifty-multiplier-baseline-20261129.json`. Frozen binary directory `sensex-base-impulse`; Application SHA256 `BCA8C2BB078DED7FCA40E6124C00FC294782C1195D86ECADEFF35883B40B817C`.
- Key Bank actual trade IDs: 10:37 `bd69e87d-f836-47e6-8d86-d9afa045807e`; 10:48 `8d9763e8-6532-45f4-b2ad-66ce53722377`; 11:40 `8ba9d145-ff2b-49f0-920b-661e9ad81a66`; 11:52 `b0ade80a-8d95-4415-8964-ef4a519b7dda`. Nifty 11:55 `0586fb95-e65c-4854-91a6-9efa32894dfb`.
- Price walks and attribution were read-only in-memory analysis. No experimental production source, flags or tests were added. Existing unrelated local replay tooling is preserved.

Bottom line: real doubles and triples are present; the best evidence supports selective sustained exposure and directional expiry research. It does not support removing protection globally or promising that a higher target alone produces a profitable system.
