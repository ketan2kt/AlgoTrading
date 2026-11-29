# Multiday option multiplier research

## Decision

Keep Sarthico's existing intraday engine unchanged. A separate directional opportunity book is worth developing: the historical option data contains identifiable setups that doubled or tripled over one to thirteen observed sessions, including December monthly contracts. The strongest research leads are recovery from a multi-day base, continuation after a countertrend pullback, and a sustained daily range breakout or breakdown.

These are historical opportunity examples with causal signals and modeled execution, not actual account profits or a proven forward win rate. A standalone automated strategy has not been implemented or approved. Do not reinterpret this research as permission to widen existing stops, remove profit protection, re-enable expansion pairs, or carry current intraday positions overnight.

## Scope and evidence

Research completed on 29 November 2026 using data through 27 November. Official Upstox historical requests returned 81 daily index candles per market from August through November, 1,308 daily candles for 34 selected December monthly call/put contracts, and detailed intraday histories. The highlighted examples were checked against one-minute candles, not just daily maximum prices. The initial minute dataset plus Sensex validation contained 29,640 candles; the Bank Nifty delayed-entry test was subsequently extended through November 27.

The universe is a sampled strike grid from the current contract master, not every expired contract. Of 74 daily setup signals after the indicator warm-up, 41 had a sampled December contract within 2.5% of the signal close and an entry-date price. The other 33 are uncovered, not losing or rejected trades. Signals overlap and share market moves; they must not be added into a portfolio profit or treated as independent observations. A nearer-expiry Sensex comparison was added separately.

Raw responses, instrument metadata, hashes and calculated results are retained in `D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/`. `results.json` records the research assumptions and individual scenarios. No source code, trading configuration, orders or deployment changed.

## Signals tested

All setup inputs come from a completed daily candle. Entry is modeled at the first traded candle of the following observed session, never at the same close that establishes the signal.

- **Range escape:** daily close above the preceding ten daily highs for calls, or below the preceding ten lows for puts.
- **Recovery or reversal:** close crosses the 20-day EMA and clears the preceding five-day high or low in the new direction.
- **Pullback continuation:** price and the three-day slope of the 20-day EMA agree; the preceding five sessions contain a countertrend close; the signal closes beyond the previous day's directional extreme without qualifying as a ten-day range escape.

The EMA is seeded with the August 3 close; the first 20 observations are excluded. These are transparent first-pass research definitions, not optimized production rules. In particular, the pullback definition is broad and does not yet establish an orderly multi-candle retracement in every case.

For the monthly screen, select the sampled strike nearest the signal close, within 2.5%, and keep that exact December contract throughout the trade. This is not proof that the selected expiry or strike is optimal. The September examples use a December expiry more than three months away; they demonstrate that longer-dated options can multiply, not that every setup should use that duration.

## Concrete historical opportunities

The table uses one lot: Nifty 65 units, Bank Nifty 30, Sensex 20, as specified for these contracts in the downloaded master. Prices in the entry column include 0.5% adverse entry friction. Targets are 2x or 3x that modeled entry price; exits subtract another 0.5%, followed by the existing NSE/BSE `PaperTradingCostModel` fees. A 30% premium stop and maximum 15 observed sessions are research controls only. An opening gap through a stop uses the first observed open. Target-crossing gaps receive no favorable price improvement.

| Historical entry | Contract and expiry | Modeled entry premium | Capital for one lot | 2x target reached | Net at 2x after costs | 3x target reached | Net at 3x after costs |
|---|---|---:|---:|---|---:|---|---:|
| Sep 3 | Nifty 24000 PE, Dec 29 | 402.40 | 26,156 | Sep 15, 14:47 | +25,736 | Not within 15 sessions | Not a 3x exit |
| Sep 7 | Bank Nifty 57000 PE, Dec 29 | 863.14 | 25,894 | Sep 24, 13:58 | +25,478 | Not within 15 sessions | Not a 3x exit |
| Oct 30 | Nifty 23500 CE, Dec 29 | 360.59 | 23,439 | Nov 3, 11:57 | +23,057 | Nov 5, 09:15 | +46,334 |
| Nov 4 | Bank Nifty 55000 CE, Dec 29 | 1,758.75 | 52,763 | Nov 5, 13:43 | +51,962 | Nov 11, 09:17 | +104,360 |
| Nov 12 | Bank Nifty 61000 CE, Dec 29 | 1,457.30 | 43,719 | Nov 19, 15:15 | +43,048 | Nov 23, 09:15 | +86,465 |
| Nov 20 | Sensex 83000 CE, Dec 3 | 763.80 | 15,276 | Nov 20, 13:41 | +15,012 | Not by Nov 27 | Still open in 3x scenario |

All amounts are rupees and times IST. The 2x and 3x columns are mutually exclusive exit scenarios, not profits to combine. These are candle-based estimates with explicit friction; historical bid/ask queue position and executable size were not reconstructed. A target of 2x premium means approximately 100% gross return on premium capital, not 200% profit.

### What was visible before entry

**Nifty September put:** September 2 closed at 23,914.45, below the prior ten-day low of 23,952.55 and below a falling EMA20 of 24,262.66. The contract had substantial preceding-day activity: volume 690,495 and OI 2,520,870 in the broker's returned units. Maximum observed adverse premium movement before the 2x exit was approximately 8.0%. This is a bearish continuation example, not a bullish-only discovery.

**Bank Nifty September put:** September 4 closed at 57,369.65, beneath the prior day's 57,380.60 low and a falling EMA20 of 57,584.33, after countertrend movement. The option doubled over thirteen observed sessions. It shows the value of allowing a longer holding period rather than requiring the entire move within a day.

**Nifty October recovery:** October 29 closed at 22,936.75, above EMA20 22,825.49 and the previous five-day high 22,829.75. The 23,500 call's raw October 30 opening price was 358.80. It reached the modeled 3x target in five observed sessions, with approximately 6.8% adverse premium movement before exit. This is the closest match to the requested early recovery from lower levels. The prior ten-day high at 23,175.25 was still overhead at signal time, so it was not a risk-free break into open space.

**Bank Nifty November recovery:** November 3 closed at 55,540.05, above a rising EMA20 of 55,026.88 and the previous day's high of 55,046.35. It had not yet closed beyond the ten-day high of 55,883.70. The December 55,000 call tripled across six observed sessions. Its first entry candle traded only one lot, so the later-entry sensitivity below is particularly important.

**Bank Nifty November continuation:** November 11 closed at 60,792.40, above the prior ten-day high of 59,741.25. The December 61,000 call doubled after six observed sessions and tripled after eight. It first suffered approximately 12.9% adverse premium movement. This is evidence that some already-extended trends continue strongly, not a reason to chase every extended candle.

**Sensex nearer expiry:** November 19's completed close qualified as a ten-day upside escape. The December 3 83,000 call had a raw November 20 open of 760, doubled the same day, and experienced approximately 13.0% adverse premium movement first. The December-end series was much less actively traded in the sampled data; for example, the December 31 82,000 call traded only 280 units on November 18. Longer expiry must therefore pass an actual liquidity check, not win selection by calendar alone.

## Stress tests and failed examples

### Later entry and larger friction

Retest the five minute-validated monthly opportunities at the first traded minute at or after 09:20, with 1% adverse friction each way instead of 0.5%.

- Nifty October recovery still reaches 3x: modeled net **+45,077**, versus +46,334 in the opening-entry case.
- Bank Nifty November 4 still reaches 3x: **+113,130**, on higher capital of 57,631. The larger rupee profit is not a better entry: its target also rises with the more expensive entry.
- Bank Nifty November 12 still reaches 2x: **+45,927**, but does **not** reach 3x through November 27. That 3x scenario remains open, marked at +34,025 after estimated liquidation costs. The exact early entry matters.
- Both September put examples still reach 2x. Bank Nifty takes fifteen observed sessions instead of thirteen.
- Sensex still reaches 2x with the later entry, but on November 23 instead of November 20: modeled net **+18,679**, using 19,190 capital. This requires overnight exposure rather than an intraday exit.

### Losses from the same definitions

| Entry | Contract | Result with the research 30% stop, after costs |
|---|---|---:|
| Oct 16 | Nifty December 23500 CE, recovery signal | -8,655 |
| Oct 14 | Bank Nifty December 55000 CE, recovery signal | -18,916 |
| Nov 23 | Nifty December 26000 CE, range escape | -9,022 |
| Nov 23 | Bank Nifty December 65000 CE, range escape | -12,501 |

October failures show why a reclaim is not sufficient by itself. November 23 shows why continuing to buy each new high after a large run is not a complete strategy. A contract eventually doubling later does not rescue an earlier stopped trade.

### Do not solve this by widening every stop

At the same opening entries, the Bank Nifty November 12 example changes from **-4,711** with a 10% research stop to **+43,048** at the 2x target with either a 20% or 30% stop. Sensex November 20 changes from **-1,676** with 10% to **+15,012** with 20%.

But the failed Nifty October 16 recovery loses **3,073 / 5,891 / 8,655** with 10% / 20% / 30% stops. Wider risk enlarges genuine failures. Four other highlighted monthly winners reached 2x even with the 10% control. Therefore the evidence supports a separately sized swing book with thesis-based invalidation, not a universal wider-stop change to the current engine. A thesis-based exit has not yet been validated in this study.

## What OI and expiry selection contribute

OI is available in these option candle responses, but a rise in option OI is not proof of directional buying: every outstanding contract has a long and a short. CME discusses OI as supporting trend analysis, not a standalone direction signal. [CME open interest](https://www.cmegroup.com/education/lessons/open-interest)

The actual preceding-day evidence rejects a simplistic rising-OI requirement. Bank Nifty's successful November 4 call had OI **down 4.98%**, while the failed Nifty October 16 call had OI **up 3.00%**. The successful November 12 Bank Nifty call had OI up 32.99%. Use OI with price, futures participation and strike-by-strike changes; do not label an OI wall as certain resistance. This study did not reconstruct a complete historical option chain, so it does not establish a validated PCR or OI-wall entry filter.

Longer expiry provides more time, but normally carries more time premium and different gamma/volatility exposure. It does not automatically produce a larger percentage return. Theta accelerates towards expiry; near-expiry ATM options have greater gamma sensitivity. Those mechanics support choosing the expiry for the expected move and holding period. [OIC theta](https://www.optionseducation.org/advancedconcepts/theta), [OIC gamma](https://www.optionseducation.org/advancedconcepts/gamma)

## Proposed separate opportunity capability

Build an **opportunity scanner first**, outside the existing intraday decision chain. Its initial priority should be base recovery and pullback continuation; retain sustained breakouts as a separate category rather than banning stretched trends. These are research priorities supported by examples, not a measured ranking of future expectancy.

Each candidate should explain:

1. The daily or multi-day thesis, hourly confirmation, support, resistance and the exact invalidation level, all timestamped before entry.
2. The expected holding window and two or more liquid expiry choices. Compare ATM/slightly OTM options; do not select a far-OTM lottery ticket merely because its premium is cheap.
3. The underlying move required for 2x and 3x under unchanged and lower implied volatility, after several elapsed days. Reject a candidate whose multiplier depends on an implausible move beyond nearby resistance or unsupported IV expansion.
4. Fresh executable bid/ask, spread, size, contract-specific volume and OI. Rank participation and liquidity independently from directional conviction.
5. Capital at risk, adverse overnight-gap scenarios, correlation with other index positions, and a separate whole-lot risk budget. Never count Nifty, Bank Nifty and Sensex calls as three independent bullish bets.
6. A planned exit and time stop. For two or more lots, separately test a 2x partial and a remaining runner; a single lot cannot be partially sold. Do not assume the intraday 70% trail is the correct swing exit.

This is not a recommendation to buy the highlighted contracts now. As of the November 27 close, the indexes remained above their daily EMA20s but none produced a fresh signal under these daily definitions. The opportunities above were identified at their historical decision points.

## Reuse and implementation boundary

The existing `SharedMarketContextPolicy` explicitly operates on completed 60/300-second session bars and resets at session boundaries. It is not a daily swing context. `RegularOptionContractSelector` selects the nearest eligible expiry, with limited market-specific horizons; simply expanding it would change the current engine and is outside this request.

Reuse the existing broker adapters, instrument identity, cost model, source timestamps, market-structure primitives and replay gap labeling. A future independent swing book needs its own persistent cross-session thesis, original-contract ownership, expiry policy, overnight risk and session-spanning replay state. Historical replay's intraday results must not be presented as proof of overnight execution parity.

Upstox's historical API supplied the actual premium histories used here. Its expired-instrument endpoint returned HTTP 401 with the available analytics credential; no subscription was purchased or authentication changed. The currently listed December contracts provided a viable read-only research path. [Upstox historical API](https://upstox.com/developer/api-documentation/v3/get-historical-candle-data/), [Groww historical research endpoints](https://groww.in/trade-api/docs/curl/backtesting)

## Evidence checks and remaining validation

The inspected daily/index/monthly and initial minute datasets had no duplicate timestamps or invalid OHLC bounds. Highlighted paths had no same-candle stop-and-target ambiguity under the tested 30% control. One-minute responses included bars stamped after 15:30; those were excluded from detailed opportunity results. A 30-minute closing bar can span that boundary, so the broad screen is exploratory and the highlighted minute results take precedence.

The concrete outcome is **six historical multiplier opportunities across all three indexes, with early signals, holding paths, costs and losing counterexamples**. It establishes that this separate research direction has substance. Before any automated trading implementation, validate a broader expiry universe, non-overlapping portfolio behavior, executable spread/depth and overnight gaps, and hold-out sessions. Missing historical chain/depth is not synthesized or counted as verified fills. No production change or deployment is pending from this research.
