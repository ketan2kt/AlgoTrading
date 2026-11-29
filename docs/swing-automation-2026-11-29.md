# Automatic swing engine — 29 November 2026

## Release state

Implemented and checked locally. User subsequently authorized a website-only release after CI passes, keeping intraday strategies, live switches and the recorder unchanged. Release dispatch/completion status is maintained in `docs/handover.md`; no real-order verification has been performed. Paper and live support uses existing index lot settings and live controls.

## Operation

1. Website-hosted discovery runs independently of the browser during 09:15–15:45 IST on weekdays. It reuses the existing bounded scanner and 15-minute cache, configured analytics credential, instrument catalog and completed-session history.
2. A qualified setup freezes one selected contract and the original setup date. Bank Nifty/Sensex retain the established bounded pending-entry plan; refreshing does not reset the reference or silently replace the strike.
3. Entries require an open exchange, a timely opening reference, fresh price/depth, exact contract mapping and intact setup. New entries end at 15:00. Missing/stale data does not become an assumed fill. Holiday closures are also constrained by fresh executable data; the weekday window is not an exchange holiday calendar.
4. Existing index lots set requested quantity. Existing capital/concurrency/daily-loss policy values apply to the separate swing portfolio and may reduce quantity in whole lots. The existing kill switch blocks new paper entries, not management of existing positions. No new user exposure amount was invented.
5. Paper entry uses executable ask plus the existing study's modeled friction. The swing stop is 30% below actual modeled entry, or the higher Bank Nifty original-decision floor; target is 2× entry. These are swing rules, not changes to intraday stops or its profit trail.
6. Every five seconds, eligible open-market quotes update the position and test stop/target. Expiry or maximum 15 observed held sessions triggers an exit from 15:20. Scanning/status work continues after the exchange closes; the engine does not pretend orders can fill until 15:45.
7. Positions carry overnight. Pending state, original reference, consumed signal, held-session count and exit trigger survive restart. Once an exit triggers it stays scheduled; thin bid depth produces whole-lot partial fills, with remaining quantity retained even if price recovers. Identical source timestamps cannot be consumed repeatedly as new liquidity.
8. Live entries mirror newly admitted swing paper positions only when the existing market live switch and selected broker permit them. Existing broker/account reconciliation, signal-age, contract, quote, risk and duplicate-order controls remain. No retrospective entry into a carried paper position simply because live is switched on later.
9. Live overnight management verifies actual broker holdings/orders before renewing an expired DAY protective stop under a new persisted reference. A gap through the stop uses the exit path. Confirmed terminal partial exits retry only the remaining quantity. An unknown broker response is recovered using the same reference, not submitted twice. Verified prior-day manual exits remain in reconciliation evidence across day-book resets.
10. The separate Swing Scanner screen polls persisted engine status, showing pending/holding/exit state, paper entry/stop/target/remaining quantity/net/costs and live broker intent status. It distinguishes actual paper fills from discovery references and broker status from paper P&L. Closing the screen does not stop the worker.

## Isolation and recovery

- Paper positions use `swing-nifty`, `swing-bank-nifty`, `swing-sensex`; no intraday signal/position mutation. Existing intraday research reports explicitly omit this namespace; exact-market Daily Analysis/replay queries already exclude it.
- PostgreSQL session locks serialize each swing book and shared premium-capital admission. Position/audit/state persist before execution wake-up.
- Live intent migration adds `IsSwing` (default false), `RenewedProtectionReference` and `SwingExitReference`. Existing intents retain their old behavior; new references also participate in broker ownership and external-exit classification.
- The recorder host does not schedule the new worker. Existing data gateways are reused; no independent broker subscription was created.
- Uncertain holdings, conflicting working orders or unverified partial protective-stop outcomes remain blocked for reconciliation. Tests verify no duplicate submission, not guaranteed broker acceptance or a guaranteed stop fill price.

## Checks completed

| Check | Result |
|---|---|
| Broad backend | 1,108 unit, 484 contract, 4 architecture, 14 selected integration tests passed |
| Final report isolation | All 6 swing persistence tests passed again against local PostgreSQL |
| Entry/protection regression | 2 integration scenarios passed: ordinary and swing entries across all three, stale/depth rejection, live disarming during verification, unknown-order no-duplicate recovery |
| PostgreSQL lifecycle cases | Existing lots, separate book, shared capital cap, concurrent admission, restart, thin-depth partial exits/costs, overnight DAY-stop renewal, opening gap partial remainder, unknown sell recovery |
| Frontend | Production build and all 151 tests passed; existing bundle/style warnings remain, thresholds unchanged |
| Browser | 8 fixture-only checks passed, including all three markets, details, errors/retry, desktop/mobile overflow and Escape; no page errors |
| Historical scanner regression | 12/12 study JSON outputs byte-identical to accepted prior evidence across 243 market/session classifications; approximately 9.882 seconds total |
| Patch hygiene | `git diff --check` passed; unrelated work preserved |

Local database tests used a private loopback PostgreSQL instance, never production. Broker tests use simulated gateways. Browser screenshots use fixtures, never presented as live opportunities: `D:/AlgoTrading/.tools/swing-automation-ui-20261129/`.

Historical rerun output: `D:/AlgoTrading/.tools/monthly-multiplier-research-20261129/automation-regression/`. Baseline: `scanner-results-bounded-protected-final/` in the same evidence root.

## Evidence boundary and remaining release work

The unchanged historical normal 2× study totals ₹209,697.30 after modeled costs; its bounded five-minute/1%-each-way stress totals ₹203,014.76. These remain **historical candle-model results, not automatic execution or live profit**. The runtime uses executable bid/ask quantities, actual configured lots/capital, the first observed realtime opening reference, conservative missing-pending-path handling and 15:20 expiry/time exits. The hash comparison establishes unchanged research logic; it does not establish runtime fill equivalence or future profitability.

The website-only release is now authorized subject to CI/migration checks. Production connectivity and paper/broker lifecycle verification remain separate from these local tests. No real-order success is claimed from local checks. Follow the repository dispatch-once boundary and report rollout completion as unverified unless the user requests post-deployment verification.
