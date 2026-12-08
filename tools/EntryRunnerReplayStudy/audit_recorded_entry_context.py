"""Actual closed ledgers against known-at-entry historical chart context.

Associations only: not counterfactual savings or an unchanged-policy replay.
Final historical bars can differ from original as-observed native revisions.
"""
import argparse
import datetime as dt
import hashlib
from decimal import Decimal
import json
from pathlib import Path
import numpy as np
import long_history_feature_evidence as context

ALIASES = {"NIFTY": "nifty", "BANKNIFTY": "bank-nifty", "SENSEX": "sensex"}
IST = dt.timezone(dt.timedelta(hours=5, minutes=30))


def ema(values, period):
    size = min(period, len(values))
    result = float(np.mean(values[:size]))
    for value in values[size:]:
        result += 2 / (period + 1) * (value - result)
    return result


def run(ledger_directory, today_ledger, raw, today_raw, output):
    if output.exists():
        raise ValueError("Refusing to overwrite recorded-entry evidence")
    prices = {market: {} for market in ALIASES.values()}
    for root in [raw, today_raw]:
        for market in prices:
            for path in (root / market).glob("*.json"):
                if path.name.endswith(".receipt.json"):
                    continue
                raw_bytes = path.read_bytes()
                receipt = json.loads(path.with_suffix(".receipt.json").read_text())
                if hashlib.sha256(raw_bytes).hexdigest() != receipt["sha256"]:
                    raise ValueError("Recorded-entry chart source checksum mismatch")
                for bar in json.loads(raw_bytes)["data"]["candles"]:
                    at = dt.datetime.fromisoformat(bar[0])
                    if 555 <= at.hour * 60 + at.minute < 930:
                        day = prices[market].setdefault(str(at.date()), {})
                        row = [at.timestamp(), *bar[1:5]]
                        if at.timestamp() in day and day[at.timestamp()] != row:
                            raise ValueError("Conflicting recorded-entry chart prices")
                        day[at.timestamp()] = row
    prices = {market: {day: np.asarray([bars[at] for at in sorted(bars)], dtype=float) for day, bars in days.items()}
              for market, days in prices.items()}
    rows, seen, source_days = [], set(), []
    files = sorted(ledger_directory.glob("*.json")) + [today_ledger]
    for path in files:
        payload = json.loads(path.read_text())
        payload = payload.get("report", payload)
        if not isinstance(payload, dict) or "trades" not in payload:
            continue
        source_days.append(payload.get("tradingDate", payload.get("date")))
        for trade in payload["trades"]:
            market = ALIASES.get(str(trade.get("market", "")).upper().replace("-", "").replace(" ", ""))
            if market is None or not trade.get("closedAtUtc") or trade.get("tradeId") in seen:
                continue
            seen.add(trade.get("tradeId"))
            at = dt.datetime.fromisoformat(trade["openedAtUtc"].replace("Z", "+00:00")).astimezone(IST)
            day = str(at.date())
            kind_text = (str(trade.get("source", "")) + str(trade.get("strategy", ""))).lower()
            kind = "HeroZero" if "hero" in kind_text else "Swing" if "swing" in kind_text else "Regular"
            net, gross, cost = (Decimal(str(trade.get(name, 0))) for name in ["netRealisedPnl", "grossPnl", "costs"])
            row = {"market": market, "date": day, "tradeId": trade["tradeId"], "kind": kind,
                   "strategy": trade.get("strategy"), "symbol": trade.get("symbol"), "openedAt": at.isoformat(),
                   "closedAt": trade["closedAtUtc"], "actualNetPnl": str(net), "actualGross": str(gross),
                   "actualCosts": str(cost), "grossMinusCostsMatches": abs(gross - cost - net) <= Decimal(".01"),
                   "session": "Morning" if at.hour * 60 + at.minute < 690 else "Midday" if at.hour * 60 + at.minute < 810 else "Afternoon"}
            bars = prices[market].get(day)
            side = 1 if str(trade.get("symbol", "")).endswith("CE") else -1
            if bars is None:
                row["chartStatus"] = "NoDatedChart"
            else:
                count = int(np.searchsorted(bars[:, 0] + 60, at.timestamp(), side="right"))
                if count < 23 or not np.all(np.diff(bars[count - 23:count, 0]) == 60):
                    row["chartStatus"] = "InsufficientContinuousCompletedBars"
                else:
                    prefix = bars[:count]
                    before = prefix[:-1]
                    latest = prefix[-1]
                    tr = np.maximum(before[1:, 2] - before[1:, 3], np.maximum(abs(before[1:, 2] - before[:-1, 4]), abs(before[1:, 3] - before[:-1, 4])))
                    atr = float(tr[-14:].mean())
                    if atr <= 0:
                        row["chartStatus"] = "NoPositiveAtr"
                    else:
                        fast, slow = ema(before[:, 4], 9), ema(before[:, 4], 21)
                        recent = prefix[-20:]
                        changes = np.diff(recent[:, 4]); distance = abs(changes).sum()
                        signs = np.sign(changes[changes != 0])
                        efficiency = abs(recent[-1, 4] - recent[0, 4]) / distance if distance else 0.
                        flips = float(np.mean(signs[1:] != signs[:-1])) if len(signs) > 1 else 0.
                        features = {"emaAligned": bool(side * (fast - slow) > 0), "emaExtensionAtr": float(abs(latest[4] - fast) / atr),
                                    "efficiency": float(efficiency), "flips": flips,
                                    "progressFiveAtr": float(side * (latest[4] - prefix[-6, 4]) / atr),
                                    "sourceCandle": dt.datetime.fromtimestamp(latest[0], IST).isoformat(),
                                    "secondsSinceCompletedCandle": float(at.timestamp() - latest[0] - 60)}
                        row.update(chartStatus="CompletedHistoricalChartContext", features=features)
            rows.append(row)
    grouped = []
    for market in prices:
        eligible = [row for row in rows if row["market"] == market and row["kind"] == "Regular"]
        for feature in ["all", "ema_aligned", "ema_opposed", "extended_over_1_25atr", "within_1_25atr", "range_like", "not_range_like", "Morning", "Midday", "Afternoon"]:
            def keep(row):
                f = row.get("features", {})
                return (feature == "all" or row["session"] == feature or
                    feature == "ema_aligned" and f.get("emaAligned") == True or
                    feature == "ema_opposed" and f.get("emaAligned") == False or
                    feature == "extended_over_1_25atr" and f.get("emaExtensionAtr", -1) > 1.25 or
                    feature == "within_1_25atr" and 0 <= f.get("emaExtensionAtr", -1) <= 1.25 or
                    feature == "range_like" and f.get("efficiency", 1) < .38 and f.get("flips", 0) >= .4 or
                    feature == "not_range_like" and bool(f) and not (f["efficiency"] < .38 and f["flips"] >= .4))
            selected = [row for row in eligible if keep(row)]
            values = [Decimal(row["actualNetPnl"]) for row in selected]
            grouped.append({"market": market, "cohort": feature, "count": len(values),
                "wins": sum(value > 0 for value in values), "losses": sum(value < 0 for value in values),
                "actualNetPnl": str(sum(values, Decimal(0))), "actualCosts": str(sum((Decimal(row["actualCosts"]) for row in selected), Decimal(0)))})
    output.write_text(json.dumps({"scope": "Actual database-backed closed ledger vs retrospective completed historical chart features. Association, NOT savings, replacement replay or original-input parity. Strategy versions/quantities changed over time; no feature cohort promoted.",
        "sourceDates": sorted(set(source_days)), "closedTrades": len(rows), "accountingMismatches": sum(not row["grossMinusCostsMatches"] for row in rows),
        "featureStatus": {status: sum(row.get("chartStatus") == status for row in rows) for status in sorted({row["chartStatus"] for row in rows})},
        "groups": grouped, "trades": rows}, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ["ledger_directory", "today_ledger", "raw", "today_raw", "output"]:
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    run(args.ledger_directory, args.today_ledger, args.raw, args.today_raw, args.output)
