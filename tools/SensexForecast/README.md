# Sensex continuation forecast

This is an offline release tool, not a worker in the trading process. It extends only
the dated Study 32 forecast; Nifty has no expiry, and Sensex recovery timing uses the
latest earlier calibration. No orders, broker writes or live settings.

The scheduled device check runs on 16, 23 and 28 June and December at 17:00 IST.
Use the current main checkout with .NET 10 (global.json), Python, DuckDB 1.4.3,
pandas 3.0.1, NumPy 2.5.5 and scikit-learn 1.9.1.
On this PC the pinned packages are in the local external-route-validation-1210/lib
and .tools/entry-research-deps folders. Use the latest complete verified snapshot
on the PC, not an expired snapshot or a server upload.

    python -B tools/SensexForecast/refresh.py PATH_TO_VERIFIED

The input layout is verified/sensex-contracts.parquet (day0 in epoch seconds,
k, w, dte, r, OHLC, v, oi, src), verified/bars/{nifty,sensex}.parquet and
the sibling bars directory with all ten constituents (day, ts, OHLC, v).
All data stays local. Use completed sessions only. Training requires complete
Sensex one-minute sessions and option coverage of at least 355 minutes.
The December 2026 build used the verified gapfill-20261214 snapshot.

The job exits without changes outside the final 21 days of coverage. It refuses
stale, partial, misaligned or already expired training inputs. The original
head labels and sklearn settings are preserved; output trees are compared to
sklearn and checked with the actual C# loader before replacing the package.
Run verify_refresh.py with the same argument and frozen inputs **in the refresh
window** to rebuild in isolation, check history preservation and test bad packages.
Do not republish the prior forecast under a later date.

Publish only the model, required reviews and handover after checks. An installed
model activates by IST session date. Local training alone never updates a running
site: release by authorized deployment after CI. If the PC or data is unavailable,
the trading host logs a warning in the last 21 days and never uses expired scores.
