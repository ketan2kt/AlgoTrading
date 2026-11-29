# Swing opportunity scanner

A historical scanner/study tool for NIFTY, BANKNIFTY and SENSEX. This CLI and the stateless scan API do not place orders or change settings. The separate website swing automation worker now reuses the scanner for automatic paper/live execution; see `docs/swing-automation-2026-11-29.md`. Both remain local until an explicitly authorized release. Intraday strategies are unchanged.

## Historical runner

Run with the repository's pinned .NET SDK:

```powershell
dotnet run --project tools/SwingOpportunityScanner -c Release -- <manifest.json> <output-directory>
```

The manifest contains `markets` and `contracts`. Market entries have `market`, `dailyFile` and optional `hourlyFile`. Contract entries have `contract`, `dailyFile` and `priceFiles`. A contract specifies `key`, `market`, `exchange` (NSE or BSE), `right` (CE or PE), `strike`, ISO `expiry` and `lotSize`. Each price file has `file` and `minutes`.

Files must be within the manifest directory. History files are native Upstox successful JSON responses containing `data.candles` arrays of timestamp, open, high, low, close, volume and optional OI. No credentials are accepted or saved by the tool. If several resolutions exist for a date, the finest supplied resolution is used for that entire date. Conflicting observations at the same timestamp fail rather than silently overriding each other.

Outputs are twelve scenario JSON files, `report.md` with trade and session tables, `comparison.json` and `comparison.md` with matched trades/replacements and every supplied date's realized P&L, and `inputs.json` with file hashes and timings. The runner compares the original `ImmediateBenchmark` with `PriceBounded` admission at 2x/3x normal entry, 2x with 5/15/30-minute delays and 1% friction each way, and 2x with a five-minute delay and 2% friction each way. Benchmark mode is retained for reproducible comparisons, not as a disabled experimental strategy.

Each study uses one lot, a 30% research premium hard stop and a 15-session maximum hold from purchase. Bank Nifty additionally preserves the stop floor from the first timely decision quote, so buying cheaper cannot lower that protection. No intraday control is modified.

## Price bounded swing entry

Only Bank Nifty and Sensex receive the new plan. It anchors to the first traded next-session premium observed by 09:45 IST and accepts observed prices no more than 2% above that reference. Modeled slippage and fees remain additional costs. The original timely-quote requirement at the requested decision window is preserved; an illiquid window does not become permission to wait indefinitely.

An expensive quote leaves the same contract pending for at most three supplied sessions, with no stacking or reference reset. Entries are considered through 15:00 IST. A completed daily close through the original underlying invalidation cancels the plan. Bank Nifty also cancels a pending plan when its original decision stop is breached and cannot lower that stop after a cheaper fill. Sensex retains its actual-entry 30% research stop. Pending admission requires five-minute-or-finer observations; missing reference data is explicit, not a hindsight fill at a daily low. The research API exposes the plan on candidates; it is not an automated order service.

Open, missing, ambiguous and unavailable-entry outcomes do not enter closed net P&L. An uncertain open position prevents subsequent overlapping entries. Daily fallback is supported but counted per trade. Candles do not establish executable bid/ask depth: the report is explicitly modeled, not an actual-fill ledger.

## Stateless scan API

`POST /api/research/swing-opportunities/scan` accepts:

```json
{
  "market": "NIFTY",
  "asOf": "2026-11-27",
  "days": [],
  "contracts": [],
  "hourly": []
}
```

Supply `SwingDay`, `SwingContractSnapshot` and optional `SwingPriceBar` observations as defined in `TradingSystem.Application.Research.Swing`. At least 21 completed daily bars are needed. Each contract snapshot must match the scan date. At the API boundary, today's daily scan is rejected before 15:40 IST; future scan dates are rejected. Administrator authorization, anti-forgery and the existing diagnostics rate limiter apply, with a 2 MB request limit and no-store response.

The response includes setup classification, ranked contracts, rejected-contract reasons, hourly alignment and reference premium scenarios. `WatchOnly` is not order authorization. This endpoint does not retrieve broker data, persist scans, provide a frontend, schedule future work or participate in live execution.

## Separation and checks

The pure scanner depends on no broker gateway, infrastructure host, recorder or trading strategy. Historical costs reuse `PaperTradingCostModel`. Unit tests cover both directions, point-in-time inputs, liquidity, identity, costs and uncertain path handling; architecture tests enforce separation. Endpoint tests cover safety metadata and date/input restrictions. The automatic infrastructure adapter separately enforces executable depth, configured sizing/capital, session controls, durable ownership and broker protection; research candle P&L is not evidence of actual broker fills.

Initial evidence is in `docs/swing-opportunity-scanner-2026-11-29.md`; the current entry comparison is in `docs/swing-entry-resilience-2026-11-29.md`.
