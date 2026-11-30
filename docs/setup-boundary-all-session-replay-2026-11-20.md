# Setup-boundary replay — all available comparison sessions

20 November 2026. Analysis only: no trading, recorder, settings or deployment changes.

## Result

🟢 Supported same-entry exit comparisons improve by **₹13,486.22 after costs**: ₹91,867.68 → ₹1,05,353.89. **2 trades improve, 2 worsen, 111 stay unchanged; 10 are unresolved and excluded.**

🔴 Additional inputs expose a previously unreported 13 November Nifty regression: **₹5,511.64 extra loss**. The earlier report omitted this unresolved trade and omitted 19 November.

⚪ 19 November is now tested: all 16 regular trades are supported and unchanged. Two Hero Zero trades are outside this regular-exit change.

## What was compared

- Before: production-shared regular failed-setup exit before the 20 November correction.
- After: Nifty/Sensex opposing closes and fresh quote must invalidate the frozen three-completed-pre-entry-candle setup boundary, not just the signal candle. Nifty's existing decisive-break branch stays intact.
- Bank Nifty is an unchanged control. Entries, hard stops, sizing, reversal exits, partial booking and profit protection are unchanged.
- Both versions use identical recorded entry time, premium, contract and units; chronological chart candles and recorded quotes. Same offline tool, different application assembly.
- **These are modeled exits of recorded entries, not historical account P&L, entry-selection replay or a rerun of portfolio admission.** The adapter reconstructs 10% initial protection and strategy/regime/confidence inputs. Fills require observed sized books, permit recorded backup books, and include 0.05% exit slippage and modeled exchange costs.
- Unsupported executions are excluded from both sides, never counted as unchanged. No invented fills.

## Daily combined comparison

Money columns sum supported modeled trade exits. Partial-day subtotals are not full-day P&L.

| Session | Supported / regular | Before net | After net | Difference |
|---|---:|---:|---:|---:|
| 2026-11-11 | 19 / 19 | ₹17,330.94 | ₹17,330.94 | ⚪ ₹0.00 |
| 2026-11-12 | 12 / 17 | ₹1,651.06 | ₹1,651.06 | ⚪ ₹0.00 |
| 2026-11-13 | 7 / 11 | ₹-15,277.92 | ₹-20,789.56 | 🔴 ₹-5,511.64 |
| 2026-11-17 | 21 / 22 | ₹40,180.19 | ₹40,180.19 | ⚪ ₹0.00 |
| 2026-11-18 | 16 / 16 | ₹-3,681.32 | ₹-3,681.32 | ⚪ ₹0.00 |
| 2026-11-19 | 16 / 16 | ₹46,001.22 | ₹46,001.22 | ⚪ ₹0.00 |
| 2026-11-20 | 24 / 24 | ₹5,663.50 | ₹24,661.36 | 🟢 ₹18,997.86 |

## Every index, every day

| Session | Index | Supported / regular | Before net | After net | Difference |
|---|---|---:|---:|---:|---:|
| 2026-11-11 | Nifty | 2 / 2 | ₹5,616.91 | ₹5,616.91 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 7 / 7 | ₹14,677.53 | ₹14,677.53 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 10 / 10 | ₹-2,963.49 | ₹-2,963.49 | ⚪ ₹0.00 |
| 2026-11-12 | Nifty | 1 / 1 | ₹6,743.87 | ₹6,743.87 | ⚪ ₹0.00 |
| 2026-11-12 | Sensex | 1 / 6 | ₹-6,166.18 | ₹-6,166.18 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 10 / 10 | ₹1,073.38 | ₹1,073.38 | ⚪ ₹0.00 |
| 2026-11-13 | Nifty | 2 / 2 | ₹-3,061.87 | ₹-8,573.50 | 🔴 ₹-5,511.64 |
| 2026-11-13 | Sensex | 1 / 4 | ₹-5,547.38 | ₹-5,547.38 | ⚪ ₹0.00 |
| 2026-11-13 | Bank Nifty | 4 / 5 | ₹-6,668.67 | ₹-6,668.67 | ⚪ ₹0.00 |
| 2026-11-17 | Nifty | 4 / 4 | ₹18,231.16 | ₹18,231.16 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 10 / 10 | ₹4,456.36 | ₹4,456.36 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 7 / 8 | ₹17,492.66 | ₹17,492.66 | ⚪ ₹0.00 |
| 2026-11-18 | Nifty | 5 / 5 | ₹-14,653.12 | ₹-14,653.12 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 7 / 7 | ₹3,345.37 | ₹3,345.37 | ⚪ ₹0.00 |
| 2026-11-18 | Bank Nifty | 4 / 4 | ₹7,626.43 | ₹7,626.43 | ⚪ ₹0.00 |
| 2026-11-19 | Nifty | 4 / 4 | ₹22,689.53 | ₹22,689.53 | ⚪ ₹0.00 |
| 2026-11-19 | Sensex | 5 / 5 | ₹12,837.05 | ₹12,837.05 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 7 / 7 | ₹10,474.64 | ₹10,474.64 | ⚪ ₹0.00 |
| 2026-11-20 | Nifty | 6 / 6 | ₹-11,097.64 | ₹4,667.96 | 🟢 ₹15,765.60 |
| 2026-11-20 | Sensex | 7 / 7 | ₹-8,098.99 | ₹-4,866.73 | 🟢 ₹3,232.26 |
| 2026-11-20 | Bank Nifty | 11 / 11 | ₹24,860.13 | ₹24,860.13 | ⚪ ₹0.00 |

## Trades that changed

| Session / entry IST | Index / contract | Before net | After net | Difference |
|---|---|---:|---:|---:|
| 2026-11-13 10:46:11 | Nifty / NIFTY26N1725200CE | ₹-7,207.32 | ₹-12,718.96 | 🔴 ₹-5,511.64 |
| 2026-11-20 12:17:05 | Nifty / NIFTY26NOV25600CE | ₹-2,909.91 | ₹12,855.69 | 🟢 ₹15,765.60 |
| 2026-11-20 14:00:10 | Sensex / SENSEX26NOV83700CE | ₹-3,009.55 | ₹2,222.92 | 🟢 ₹5,232.47 |
| 2026-11-20 14:19:33 | Sensex / SENSEX26NOV83800CE | ₹-1,638.32 | ₹-3,638.53 | 🔴 ₹-2,000.21 |

- **13 Nov Nifty 10:46:** old failed-setup exit closes at 10:54:02; the wider boundary holds until the unchanged hard stop at 10:57:52. Extra room hurts here.
- **20 Nov Nifty 12:17:** survives the old 12:20:18 exit, takes a partial at 12:22:22 and closes the runner at 12:25:58. Converts a modeled loss to profit.
- **20 Nov Sensex 14:00:** survives the old 14:06:19 exit, then closes with protected profit at 14:19:15, before the next recorded 14:19:33 entry.
- **20 Nov Sensex 14:19:** delays the failed-setup exit from 14:27:53 to 14:32:00, adding ₹2,000.21 to the loss.

## Winners preserved and losses avoided

- Two improved paths add **₹20,998.06**.
- Two worsened paths cost **₹7,511.85**.
- Net difference **+₹13,486.22**, calculated before rounding rows.
- All **71 profitable baseline paths** retain their modeled net profit. No supported baseline winner is cut short.
- Nifty: 24/24 supported, **+₹10,253.96**. Sensex: 38/46 supported, **+₹3,232.26**. Bank Nifty: 53/55 supported, **₹0 change**.
- Improvement is concentrated on 20 November. This does not establish a broad cure for choppy sessions: 13 November worsens; 18 November's Nifty loss remains unchanged.

## Unresolved trades — excluded, not unchanged

| Session | Index | Entry IST / contract | Why no priced result |
|---|---|---|---|
| 2026-11-12 | Sensex | 09:58:02 / SENSEX26N1982200CE | The held contract stopped providing fresh quotes. |
| 2026-11-12 | Sensex | 11:19:03 / SENSEX26N1982200PE | The held contract stopped providing fresh quotes. |
| 2026-11-12 | Sensex | 12:15:04 / SENSEX26N1981900PE | No executable bid for all 100 units within 90 seconds of FailedSetupExit at 2026-11-12T07:00:03.1868229+00:00. |
| 2026-11-12 | Sensex | 12:41:06 / SENSEX26N1981900PE | The held contract stopped providing fresh quotes. |
| 2026-11-12 | Sensex | 13:24:05 / SENSEX26N1981900PE | The held contract stopped providing fresh quotes. |
| 2026-11-13 | Bank Nifty | 13:55:04 / BANKNIFTY26NOV60900PE | The held contract stopped providing fresh quotes. |
| 2026-11-13 | Sensex | 09:40:12 / SENSEX26N1981600PE | No executable bid for all 100 units within 90 seconds of UnderlyingTrendInvalidated at 2026-11-13T09:47:00.0000000+05:30. |
| 2026-11-13 | Sensex | 11:04:06 / SENSEX26N1981700PE | No executable bid for all 100 units within 90 seconds of ObservedStop at 2026-11-13T06:21:22.9271716+00:00. |
| 2026-11-13 | Sensex | 14:09:05 / SENSEX26N1981400PE | The held contract stopped providing fresh quotes. |
| 2026-11-17 | Bank Nifty | 14:06:07 / BANKNIFTY26NOV62400CE | No executable bid for all 150 units within 90 seconds of BankNiftyConfirmedTrail at 2026-11-17T08:48:15.0095842+00:00. |

Coverage exclusions: 12 Nov Sensex 5; 13 Nov Sensex 3 and Bank Nifty 1; 17 Nov Bank Nifty 1. All Nifty regular entries in these seven sessions are supported.

## Session inventory

- Compared **11, 12, 13, 17, 18, 19 and 20 November**, including every regular ledger entry.
- 10 and 16 November: saved daily diagnostic responses returned zero trades, so no recorded-entry exit comparison. This is not a new-entry strategy replay for those days.
- 14–15 November: weekend.
- 9 November: only a four-Bank-trade partial holdout and ten quote shards were present locally, without the required candle input for this policy. Not counted as a tested session.
- Six Hero Zero rows across 12, 17 and 19 November are outside this regular-exit correction.
- Quote shard inventory: 11Nov376, 12Nov375, 13Nov301, 17Nov375, 18Nov375, 19Nov395, 20Nov400. Shard counts do not establish contract-level completeness; execution-level exclusions above take precedence.

## Full supported trade ledger

Actual net is the saved historical outcome. Modeled before/after are counterfactual exits, not replacements for that actual ledger.

| Session | Index | Entry IST | Contract | Actual net | Modeled before | Modeled after | Difference |
|---|---|---|---|---:|---:|---:|---:|
| 2026-11-11 | Bank Nifty | 09:41:07 | BANKNIFTY26NOV60800CE | ₹3,101.07 | ₹3,449.15 | ₹3,449.15 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 10:26:01 | BANKNIFTY26NOV60800CE | ₹3,718.32 | ₹4,743.36 | ₹4,743.36 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 10:45:03 | BANKNIFTY26NOV61000CE | ₹10,006.30 | ₹6,787.02 | ₹6,787.02 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 11:12:07 | BANKNIFTY26NOV61100PE | ₹-5,297.55 | ₹-7,130.35 | ₹-7,130.35 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 11:40:06 | BANKNIFTY26NOV61400CE | ₹-9,814.05 | ₹-6,978.06 | ₹-6,978.06 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 12:10:00 | BANKNIFTY26NOV61200PE | ₹4,796.12 | ₹5,190.29 | ₹5,190.29 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 13:33:02 | BANKNIFTY26NOV60700PE | ₹-6,684.75 | ₹5,595.34 | ₹5,595.34 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 13:53:02 | BANKNIFTY26NOV60700PE | ₹-4,881.92 | ₹-11,341.03 | ₹-11,341.03 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 14:20:02 | BANKNIFTY26NOV60700PE | ₹-5,214.78 | ₹-8,781.74 | ₹-8,781.74 | ⚪ ₹0.00 |
| 2026-11-11 | Bank Nifty | 14:55:03 | BANKNIFTY26NOV60700PE | ₹4,114.46 | ₹5,502.52 | ₹5,502.52 | ⚪ ₹0.00 |
| 2026-11-11 | Nifty | 13:12:20 | NIFTY26N1725300PE | ₹-9,244.62 | ₹-9,740.50 | ₹-9,740.50 | ⚪ ₹0.00 |
| 2026-11-11 | Nifty | 14:55:04 | NIFTY26N1725250PE | ₹14,255.06 | ₹15,357.41 | ₹15,357.41 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 09:41:05 | SENSEX26N1282400CE | ₹1,211.71 | ₹1,190.43 | ₹1,190.43 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 11:03:04 | SENSEX26N1282300CE | ₹-2,380.10 | ₹908.87 | ₹908.87 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 12:26:06 | SENSEX26N1282100PE | ₹4,137.75 | ₹3,279.82 | ₹3,279.82 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 12:34:06 | SENSEX26N1282200PE | ₹3,661.18 | ₹2,968.78 | ₹2,968.78 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 13:31:04 | SENSEX26N1282100PE | ₹1,264.54 | ₹1,032.20 | ₹1,032.20 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 13:39:04 | SENSEX26N1281900PE | ₹1,566.82 | ₹1,454.66 | ₹1,454.66 | ⚪ ₹0.00 |
| 2026-11-11 | Sensex | 14:54:06 | SENSEX26N1281800PE | ₹1,004.26 | ₹3,842.78 | ₹3,842.78 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 09:31:05 | BANKNIFTY26NOV61200CE | ₹3,322.99 | ₹2,164.97 | ₹2,164.97 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 10:01:02 | BANKNIFTY26NOV61400CE | ₹-4,959.47 | ₹-9,178.47 | ₹-9,178.47 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 10:27:04 | BANKNIFTY26NOV61200PE | ₹-5,135.86 | ₹-7,740.00 | ₹-7,740.00 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 11:14:03 | BANKNIFTY26NOV61200PE | ₹-5,289.27 | ₹5,056.98 | ₹5,056.98 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 12:05:06 | BANKNIFTY26NOV61200PE | ₹6,463.10 | ₹6,561.56 | ₹6,561.56 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 12:45:04 | BANKNIFTY26NOV61200CE | ₹5,695.68 | ₹5,218.41 | ₹5,218.41 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 12:59:02 | BANKNIFTY26NOV61300CE | ₹8,306.66 | ₹7,450.45 | ₹7,450.45 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 13:37:05 | BANKNIFTY26NOV61400CE | ₹5,323.41 | ₹3,707.70 | ₹3,707.70 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 14:35:02 | BANKNIFTY26NOV61400PE | ₹-6,503.71 | ₹-9,841.54 | ₹-9,841.54 | ⚪ ₹0.00 |
| 2026-11-12 | Bank Nifty | 14:52:04 | BANKNIFTY26NOV61400CE | ₹-4,339.48 | ₹-2,326.69 | ₹-2,326.69 | ⚪ ₹0.00 |
| 2026-11-12 | Nifty | 12:07:10 | NIFTY26N1725300PE | ₹3,379.76 | ₹6,743.87 | ₹6,743.87 | ⚪ ₹0.00 |
| 2026-11-12 | Sensex | 09:43:05 | SENSEX26N1982100CE | ₹-3,770.97 | ₹-6,166.18 | ₹-6,166.18 | ⚪ ₹0.00 |
| 2026-11-13 | Bank Nifty | 10:35:04 | BANKNIFTY26NOV61100CE | ₹-4,450.04 | ₹8,784.79 | ₹8,784.79 | ⚪ ₹0.00 |
| 2026-11-13 | Bank Nifty | 11:16:08 | BANKNIFTY26NOV61000PE | ₹-4,266.26 | ₹-3,593.10 | ₹-3,593.10 | ⚪ ₹0.00 |
| 2026-11-13 | Bank Nifty | 11:49:03 | BANKNIFTY26NOV61000PE | ₹-4,257.09 | ₹-2,296.69 | ₹-2,296.69 | ⚪ ₹0.00 |
| 2026-11-13 | Bank Nifty | 12:18:04 | BANKNIFTY26NOV60800PE | ₹-7,314.25 | ₹-9,563.67 | ₹-9,563.67 | ⚪ ₹0.00 |
| 2026-11-13 | Nifty | 10:46:11 | NIFTY26N1725200CE | ₹-4,781.64 | ₹-7,207.32 | ₹-12,718.96 | 🔴 ₹-5,511.64 |
| 2026-11-13 | Nifty | 11:59:05 | NIFTY26N1725150PE | ₹3,580.33 | ₹4,145.46 | ₹4,145.46 | ⚪ ₹0.00 |
| 2026-11-13 | Sensex | 12:15:06 | SENSEX26N1981500PE | ₹-2,958.84 | ₹-5,547.38 | ₹-5,547.38 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 09:45:06 | BANKNIFTY26NOV61900CE | ₹-724.49 | ₹4,374.73 | ₹4,374.73 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 10:09:04 | BANKNIFTY26NOV62200CE | ₹8,578.52 | ₹7,445.66 | ₹7,445.66 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 10:41:02 | BANKNIFTY26NOV62200PE | ₹-5,829.45 | ₹-5,786.04 | ₹-5,786.04 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 12:27:07 | BANKNIFTY26NOV62400CE | ₹-973.18 | ₹-3,256.29 | ₹-3,256.29 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 13:06:09 | BANKNIFTY26NOV62200PE | ₹5,007.64 | ₹4,955.31 | ₹4,955.31 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 13:30:17 | BANKNIFTY26NOV62200CE | ₹5,759.21 | ₹5,748.41 | ₹5,748.41 | ⚪ ₹0.00 |
| 2026-11-17 | Bank Nifty | 14:48:20 | BANKNIFTY26NOV62300PE | ₹-748.24 | ₹4,010.88 | ₹4,010.88 | ⚪ ₹0.00 |
| 2026-11-17 | Nifty | 09:37:37 | NIFTY26NOV25350PE | ₹-7,063.06 | ₹-7,350.07 | ₹-7,350.07 | ⚪ ₹0.00 |
| 2026-11-17 | Nifty | 09:49:03 | NIFTY26NOV25300CE | ₹17,895.06 | ₹13,827.22 | ₹13,827.22 | ⚪ ₹0.00 |
| 2026-11-17 | Nifty | 11:04:06 | NIFTY26NOV25350CE | ₹11,855.75 | ₹12,550.55 | ₹12,550.55 | ⚪ ₹0.00 |
| 2026-11-17 | Nifty | 11:56:15 | NIFTY26NOV25450CE | ₹4,142.85 | ₹-796.55 | ₹-796.55 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 09:35:10 | SENSEX26N1982300PE | ₹1,271.41 | ₹1,970.50 | ₹1,970.50 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 10:28:12 | SENSEX26N1982500CE | ₹-5,056.13 | ₹-5,492.13 | ₹-5,492.13 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 10:53:05 | SENSEX26N1982500CE | ₹1,465.96 | ₹1,431.69 | ₹1,431.69 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 11:04:02 | SENSEX26N1982500CE | ₹2,585.53 | ₹2,320.53 | ₹2,320.53 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 11:23:25 | SENSEX26N1982600CE | ₹-239.08 | ₹114.78 | ₹114.78 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 12:03:03 | SENSEX26N1982800CE | ₹-5,283.37 | ₹-5,151.20 | ₹-5,151.20 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 12:44:08 | SENSEX26N1982900PE | ₹937.58 | ₹669.27 | ₹669.27 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 13:42:44 | SENSEX26N1982500CE | ₹5,135.53 | ₹5,150.81 | ₹5,150.81 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 14:03:03 | SENSEX26N1982700CE | ₹1,299.69 | ₹2,268.84 | ₹2,268.84 | ⚪ ₹0.00 |
| 2026-11-17 | Sensex | 14:45:32 | SENSEX26N1982800PE | ₹1,318.81 | ₹1,173.27 | ₹1,173.27 | ⚪ ₹0.00 |
| 2026-11-18 | Bank Nifty | 09:27:50 | BANKNIFTY26NOV62200PE | ₹15,099.06 | ₹14,342.89 | ₹14,342.89 | ⚪ ₹0.00 |
| 2026-11-18 | Bank Nifty | 11:50:09 | BANKNIFTY26NOV62200CE | ₹4,780.63 | ₹6,358.01 | ₹6,358.01 | ⚪ ₹0.00 |
| 2026-11-18 | Bank Nifty | 12:46:08 | BANKNIFTY26NOV62000PE | ₹-7,099.34 | ₹-7,021.64 | ₹-7,021.64 | ⚪ ₹0.00 |
| 2026-11-18 | Bank Nifty | 13:13:05 | BANKNIFTY26NOV61900PE | ₹-7,020.16 | ₹-6,052.83 | ₹-6,052.83 | ⚪ ₹0.00 |
| 2026-11-18 | Nifty | 10:04:17 | NIFTY26NOV25300CE | ₹-9,566.84 | ₹-8,161.12 | ₹-8,161.12 | ⚪ ₹0.00 |
| 2026-11-18 | Nifty | 10:23:02 | NIFTY26NOV25300PE | ₹-5,844.30 | ₹4,985.68 | ₹4,985.68 | ⚪ ₹0.00 |
| 2026-11-18 | Nifty | 10:37:04 | NIFTY26NOV25300PE | ₹-7,179.87 | ₹-986.65 | ₹-986.65 | ⚪ ₹0.00 |
| 2026-11-18 | Nifty | 13:38:10 | NIFTY26NOV25200PE | ₹-5,860.25 | ₹-7,800.79 | ₹-7,800.79 | ⚪ ₹0.00 |
| 2026-11-18 | Nifty | 14:39:05 | NIFTY26NOV25200PE | ₹-4,719.38 | ₹-2,690.24 | ₹-2,690.24 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 09:34:13 | SENSEX26N1982400PE | ₹1,455.26 | ₹1,142.58 | ₹1,142.58 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 10:24:56 | SENSEX26N1982200PE | ₹-4,590.15 | ₹-4,389.26 | ₹-4,389.26 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 12:27:37 | SENSEX26N1982200PE | ₹4,639.75 | ₹5,556.07 | ₹5,556.07 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 12:39:25 | SENSEX26N1981900PE | ₹1,078.11 | ₹1,330.15 | ₹1,330.15 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 13:07:47 | SENSEX26N1982000PE | ₹2,209.34 | ₹2,350.31 | ₹2,350.31 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 13:13:01 | SENSEX26N1981900PE | ₹-4,352.56 | ₹-3,353.04 | ₹-3,353.04 | ⚪ ₹0.00 |
| 2026-11-18 | Sensex | 13:35:06 | SENSEX26N1981900PE | ₹917.67 | ₹708.57 | ₹708.57 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 09:46:13 | BANKNIFTY26NOV62300CE | ₹4,140.05 | ₹4,193.01 | ₹4,193.01 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 10:01:03 | BANKNIFTY26NOV62400CE | ₹-5,159.94 | ₹-4,080.10 | ₹-4,080.10 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 11:28:06 | BANKNIFTY26NOV62400CE | ₹1,166.95 | ₹1,672.19 | ₹1,672.19 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 11:48:05 | BANKNIFTY26NOV62500CE | ₹3,001.10 | ₹1,270.68 | ₹1,270.68 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 12:34:01 | BANKNIFTY26NOV62700CE | ₹2,571.22 | ₹2,809.45 | ₹2,809.45 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 13:38:09 | BANKNIFTY26NOV62700CE | ₹6,955.39 | ₹7,032.05 | ₹7,032.05 | ⚪ ₹0.00 |
| 2026-11-19 | Bank Nifty | 13:49:04 | BANKNIFTY26NOV62900CE | ₹-2,259.74 | ₹-2,422.65 | ₹-2,422.65 | ⚪ ₹0.00 |
| 2026-11-19 | Nifty | 11:56:27 | NIFTY26NOV25300CE | ₹7,614.62 | ₹7,244.12 | ₹7,244.12 | ⚪ ₹0.00 |
| 2026-11-19 | Nifty | 13:33:05 | NIFTY26NOV25350CE | ₹6,489.67 | ₹4,122.60 | ₹4,122.60 | ⚪ ₹0.00 |
| 2026-11-19 | Nifty | 14:10:07 | NIFTY26NOV25400CE | ₹4,263.90 | ₹2,844.64 | ₹2,844.64 | ⚪ ₹0.00 |
| 2026-11-19 | Nifty | 14:25:11 | NIFTY26NOV25400CE | ₹7,554.25 | ₹8,478.17 | ₹8,478.17 | ⚪ ₹0.00 |
| 2026-11-19 | Sensex | 09:50:14 | SENSEX26NOV82000CE | ₹4,364.33 | ₹4,229.53 | ₹4,229.53 | ⚪ ₹0.00 |
| 2026-11-19 | Sensex | 11:36:03 | SENSEX26NOV82300CE | ₹8,523.85 | ₹6,039.24 | ₹6,039.24 | ⚪ ₹0.00 |
| 2026-11-19 | Sensex | 13:37:47 | SENSEX26NOV82400CE | ₹1,981.53 | ₹978.41 | ₹978.41 | ⚪ ₹0.00 |
| 2026-11-19 | Sensex | 14:07:07 | SENSEX26NOV82700CE | ₹6,774.46 | ₹6,312.41 | ₹6,312.41 | ⚪ ₹0.00 |
| 2026-11-19 | Sensex | 14:40:06 | SENSEX26NOV82800CE | ₹-5,234.48 | ₹-4,722.54 | ₹-4,722.54 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 09:52:15 | BANKNIFTY26NOV63300CE | ₹-5,637.06 | ₹-4,194.28 | ₹-4,194.28 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 10:09:03 | BANKNIFTY26NOV63200CE | ₹-2,464.63 | ₹-6,778.87 | ₹-6,778.87 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 10:37:07 | BANKNIFTY26NOV63200CE | ₹1,556.84 | ₹1,153.97 | ₹1,153.97 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 10:48:04 | BANKNIFTY26NOV63300CE | ₹4,967.63 | ₹4,106.53 | ₹4,106.53 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 11:21:07 | BANKNIFTY26NOV63400CE | ₹921.48 | ₹810.90 | ₹810.90 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 11:40:12 | BANKNIFTY26NOV63500CE | ₹1,062.01 | ₹1,201.08 | ₹1,201.08 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 11:52:07 | BANKNIFTY26NOV63500CE | ₹29,875.73 | ₹26,209.50 | ₹26,209.50 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 12:23:04 | BANKNIFTY26NOV64000CE | ₹1,256.41 | ₹2,915.30 | ₹2,915.30 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 12:29:05 | BANKNIFTY26NOV64100CE | ₹3,430.99 | ₹4,374.04 | ₹4,374.04 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 12:35:06 | BANKNIFTY26NOV64300CE | ₹1,346.30 | ₹2,318.41 | ₹2,318.41 | ⚪ ₹0.00 |
| 2026-11-20 | Bank Nifty | 12:51:04 | BANKNIFTY26NOV64400CE | ₹-7,632.23 | ₹-7,256.46 | ₹-7,256.46 | ⚪ ₹0.00 |
| 2026-11-20 | Nifty | 09:53:15 | NIFTY26NOV25500CE | ₹-10,925.82 | ₹-10,737.04 | ₹-10,737.04 | ⚪ ₹0.00 |
| 2026-11-20 | Nifty | 10:51:03 | NIFTY26NOV25500CE | ₹-10,763.56 | ₹-10,678.94 | ₹-10,678.94 | ⚪ ₹0.00 |
| 2026-11-20 | Nifty | 11:55:11 | NIFTY26NOV25550CE | ₹10,003.20 | ₹8,424.82 | ₹8,424.82 | ⚪ ₹0.00 |
| 2026-11-20 | Nifty | 12:17:05 | NIFTY26NOV25600CE | ₹-3,740.24 | ₹-2,909.91 | ₹12,855.69 | 🟢 ₹15,765.60 |
| 2026-11-20 | Nifty | 14:15:09 | NIFTY26NOV25700CE | ₹-1,495.73 | ₹-1,579.83 | ₹-1,579.83 | ⚪ ₹0.00 |
| 2026-11-20 | Nifty | 14:54:12 | NIFTY26NOV25750CE | ₹6,364.90 | ₹6,383.26 | ₹6,383.26 | ⚪ ₹0.00 |
| 2026-11-20 | Sensex | 09:55:21 | SENSEX26NOV83000CE | ₹-7,311.72 | ₹-5,052.77 | ₹-5,052.77 | ⚪ ₹0.00 |
| 2026-11-20 | Sensex | 10:33:21 | SENSEX26NOV83000CE | ₹7,213.59 | ₹5,905.51 | ₹5,905.51 | ⚪ ₹0.00 |
| 2026-11-20 | Sensex | 10:55:08 | SENSEX26NOV83100CE | ₹-6,101.95 | ₹-5,680.92 | ₹-5,680.92 | ⚪ ₹0.00 |
| 2026-11-20 | Sensex | 12:35:05 | SENSEX26NOV83600CE | ₹1,769.14 | ₹3,766.59 | ₹3,766.59 | ⚪ ₹0.00 |
| 2026-11-20 | Sensex | 13:05:04 | SENSEX26NOV83700CE | ₹-3,103.23 | ₹-2,389.54 | ₹-2,389.54 | ⚪ ₹0.00 |
| 2026-11-20 | Sensex | 14:00:10 | SENSEX26NOV83700CE | ₹-2,942.99 | ₹-3,009.55 | ₹2,222.92 | 🟢 ₹5,232.47 |
| 2026-11-20 | Sensex | 14:19:33 | SENSEX26NOV83800CE | ₹-2,760.52 | ₹-1,638.32 | ₹-3,638.53 | 🔴 ₹-2,000.21 |

## Reproducibility and checks

- **42 completed artifacts**: 7 sessions × 3 indexes × 2 versions. No replay process error or timeout.
- Every supported position net reconciles to its partial/final fill net amounts: zero failures.
- Before application SHA256: `7CD298CA0A261FC31EF5B68AC01B274F160D5383AF36FB3F5BCCE0F3FEF90BC9`.
- After application SHA256: `E5CA48EFFC6CB2C8443C222C63F4812A23B7D16F2E03E890A84AAC4E0DF68CF2`, built from unchanged production source at `e419efc50a9c6af92b629c0234fc6559e948543a`.
- Raw inputs, paired runs and receipts: `D:/AlgoTrading/.tools/all-session-boundary-20261120/`.
- [Machine-readable comparison](D:/AlgoTrading/.tools/all-session-boundary-20261120/comparison.json).

## Bottom line

**Positive aggregate evidence, not a universal improvement.** It preserves all supported baseline winners and rescues two 20 November trades, while increasing two existing losses—including the newly established 13 November Nifty regression. No further strategy change or deployment was made in this analysis.
