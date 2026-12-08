"""Frozen offline feature study. Outputs INDEX R evidence, never option rupee P&L.

Fit only the Development period, select ridge regularization on its own later
chronological partition, then report every separate test/stress period unchanged.
No fitted model is imported by the application or used for live/paper orders.
"""
import argparse
import datetime as dt
import hashlib
import json
from pathlib import Path
import numpy as np

FEATURES = ["aligned", "Efficiency", "Flips", "emaSpreadAtr", "emaDistanceAtr",
            "impulseBodyAtr", "triggerExtensionAtr", "progress3Atr", "recentRangeAtr",
            "rangePosition", "structuralRiskAtr", "confirmedFive", "freshFive",
            "hasPriorSession", "signedGapAtr", "priorDayRangePosition", "roomToKnownLevelR",
            "distanceToSessionExtremeAtr", "openingRangePosition", "recentCandleOverlapAtr"]
FAMILIES = ["BreakRetest", "FailedBreakReclaim", "AcceptedBreak", "ExistingEarlyPullback"]
PERIODS = ["Development", "Validation", "HistoricalTest", "PreviouslyExamined"]
THRESHOLD = .20


def augment_known_context(events, raw_directory, market):
    """Only completed prior sessions/current prefix; no full-day current levels."""
    sessions = {}
    for path in sorted((raw_directory / market).glob("*.json")):
        if path.name.endswith(".receipt.json"):
            continue
        raw = path.read_bytes()
        receipt = json.loads(path.with_suffix(".receipt.json").read_text())
        if hashlib.sha256(raw).hexdigest() != receipt["sha256"]:
            raise ValueError("Context source checksum mismatch")
        for row in json.loads(raw)["data"]["candles"]:
            at = dt.datetime.fromisoformat(row[0])
            if at.hour * 60 + at.minute not in range(555, 930):
                continue
            sessions.setdefault(str(at.date()), {})[at.timestamp()] = [at.timestamp(), *row[1:5]]
    sessions = {day: np.asarray([rows[key] for key in sorted(rows)], dtype=float) for day, rows in sessions.items()}
    dates = sorted(sessions)
    by_date = {day: index for index, day in enumerate(dates)}
    for event in events:
        index = event["signal"]["Index"]
        date = event["date"]
        bars = sessions[date]
        if bars[index, 0] + 60 != timestamp(event["signalAt"]):
            raise ValueError("Context and signal clocks differ")
        prefix = bars[:index + 1]
        price, atr = prefix[-1, 4], event["signal"]["Atr"]
        side = 1 if event["signal"]["Direction"] == 0 else -1
        risk = side * (price - event["signal"]["Invalidation"])
        prior_index = by_date[date]
        levels, has_prior, gap, prior_position = [], 0., 0., .5
        if prior_index:
            previous = sessions[dates[prior_index - 1]]
            high, low, close = previous[:, 2].max(), previous[:, 3].min(), previous[-1, 4]
            has_prior, gap = 1., side * (bars[0, 1] - close) / atr
            prior_position = ((price - low) if side == 1 else (high - price)) / max(high - low, 1e-9)
            prior_five = [sessions[day] for day in dates[max(0, prior_index - 5):prior_index]]
            levels += [high, low, close, max(day[:, 2].max() for day in prior_five), min(day[:, 3].min() for day in prior_five)]
        # Current-day opening range exists only after all its first15 minutes closed.
        opening_position = .5
        if len(prefix) >= 15 and prefix[0, 0] % 86400 == (9 * 60 + 15 - 330) * 60 and np.all(np.diff(prefix[:15, 0]) == 60):
            high, low = prefix[:15, 2].max(), prefix[:15, 3].min()
            levels += [high, low]
            opening_position = ((price - low) if side == 1 else (high - price)) / max(high - low, 1e-9)
        earlier = prefix[:-1]
        if len(earlier):
            levels += [earlier[:, 2].max(), earlier[:, 3].min()]
        ahead = [side * (value - price) / max(risk, 1e-9) for value in levels if side * (value - price) > 0]
        recent = prefix[-10:]
        overlaps = np.maximum(0, np.minimum(recent[1:, 2], recent[:-1, 2]) - np.maximum(recent[1:, 3], recent[:-1, 3]))
        extreme = prefix[:, 2].max() if side == 1 else prefix[:, 3].min()
        event["features"].update(hasPriorSession=has_prior, signedGapAtr=float(gap),
            priorDayRangePosition=float(prior_position), roomToKnownLevelR=float(min(ahead)) if ahead else 10.,
            distanceToSessionExtremeAtr=float(side * (extreme - price) / atr),
            openingRangePosition=float(opening_position), recentCandleOverlapAtr=float(overlaps.mean() / atr))


def period(date):
    return ("Development" if date < "2026-01-01" else "Validation" if date < "2026-07-01"
            else "HistoricalTest" if date < "2026-10-26" else "PreviouslyExamined")


def vector(event):
    f = event["features"]
    raw = [float(f[name]) for name in FEATURES]
    # A fixed small interaction basis; no rules/thresholds learned from test P&L.
    raw += [f["Efficiency"] * f["emaSpreadAtr"], f["Efficiency"] * f["progress3Atr"],
            f["Flips"] * f["confirmedFive"], f["emaDistanceAtr"] * f["progress3Atr"]]
    raw += [float(event["signal"]["Family"] == family) for family in FAMILIES]
    return raw


def label(event, horizon=30, delay=0):
    return next(row["trade"] for row in event["labels"] if row["horizon"] == horizon and row["delay"] == delay)


def known_invalid_before_fill(event, horizon, delay):
    return next(row for row in event["labels"] if row["horizon"] == horizon and row["delay"] == delay).get("knownInvalidatedBeforeFill", False)


def transformer(matrix):
    low, high = np.quantile(matrix, [.01, .99], axis=0)
    clipped = np.clip(matrix, low, high)
    mean, scale = clipped.mean(axis=0), clipped.std(axis=0)
    scale[scale < 1e-9] = 1
    return low, high, mean, scale


def transform(matrix, params):
    low, high, mean, scale = params
    return np.column_stack([np.ones(len(matrix)), (np.clip(matrix, low, high) - mean) / scale])


def ridge(matrix, target, alpha):
    penalty = np.eye(matrix.shape[1]) * alpha
    penalty[0, 0] = 0
    return np.linalg.solve(matrix.T @ matrix + penalty, matrix.T @ target)


def train(events):
    eligible = [event for event in events if event["period"] == "Development" and label(event) is not None]
    if len(eligible) < 500:
        raise ValueError("Insufficient independent development observations")
    matrix = np.asarray([vector(event) for event in eligible], dtype=float)
    target = np.clip(np.asarray([label(event)["GrossR"] for event in eligible]), -3, 2)
    earlier = np.asarray([event["date"] < "2025-10-01" for event in eligible])
    params = transformer(matrix[earlier])
    learning, validation = transform(matrix[earlier], params), transform(matrix[~earlier], params)
    errors = []
    for alpha in [1., 10., 100., 1000.]:
        weights = ridge(learning, target[earlier], alpha)
        errors.append((float(np.mean((validation @ weights - target[~earlier]) ** 2)), alpha))
    error, alpha = min(errors)
    params = transformer(matrix)
    weights = ridge(transform(matrix, params), target, alpha)
    return params, weights, {"trainingEvents": len(eligible), "trainingDates": len({e["date"] for e in eligible}),
                            "regularization": alpha, "innerChronologicalMse": error,
                            "selection": "MSE on Oct–Dec2025 inside Development only; no separate test-period outcomes used"}


def timestamp(text):
    return dt.datetime.fromisoformat(text.replace("Z", "+00:00")).timestamp()


def select(events, scores, horizon, delay, filtered):
    by_date = {}
    for index, event in enumerate(events):
        by_date.setdefault(event["date"], []).append((index, event))
    selected, censored = {}, set()
    for date, rows in sorted(by_date.items()):
        taken, busy = [], float("-inf")
        for index, event in sorted(rows, key=lambda pair: (pair[1]["signalAt"], FAMILIES.index(pair[1]["signal"]["Family"]))):
            if filtered and scores[index] < THRESHOLD:
                continue
            at = timestamp(event["signalAt"]) + delay * 60
            if len(taken) >= 3:
                break
            if at < busy:
                continue
            if known_invalid_before_fill(event, horizon, delay):
                continue
            trade = label(event, horizon, delay)
            if trade is None:
                censored.add(date)
                break
            taken.append({**trade, "score": float(scores[index])})
            busy = timestamp(trade["ExitAt"])
        selected[date] = taken
    return selected, censored


def metrics(selected, dates, friction, censored):
    ordered = [trade for date in dates for trade in selected.get(date, [])]
    values = np.asarray([trade["GrossR"] - friction for trade in ordered])
    daily = np.asarray([sum(t["GrossR"] - friction for t in selected.get(date, [])) for date in dates])
    counts = np.asarray([len(selected.get(date, [])) for date in dates])
    lower = upper = None
    if len(dates) >= 10 and counts.sum():
        # Five-consecutive-session moving blocks preserve within-day correlation
        # and some multi-day regime clustering; do not bootstrap individual ticks.
        rng = np.random.default_rng(20261207)
        starts = rng.integers(0, len(dates) - 4, size=(1000, (len(dates) + 4) // 5))
        indices = (starts[:, :, None] + np.arange(5)).reshape(1000, -1)[:, :len(dates)]
        denominators = counts[indices].sum(axis=1)
        valid = denominators > 0
        means = daily[indices].sum(axis=1)[valid] / denominators[valid]
        lower, upper = map(float, np.quantile(means, [.025, .975]))
    equity = np.cumsum(values)
    drawdown = float(np.max(np.maximum.accumulate(np.r_[0., equity])[1:] - equity)) if len(values) else 0.
    return {"trades": len(ordered), "tradingDates": len(dates), "activeDates": int((counts > 0).sum()),
            "censoredDates": len(set(dates) & censored), "netStressR": float(values.sum()),
            "meanNetR": float(values.mean()) if len(values) else None,
            "meanNetR95MovingDayBlockInterval": [lower, upper],
            "closedTradeDrawdownR": drawdown, "wins": int((values > 0).sum()),
            "losses": int((values < 0).sum()), "meanTradesPerDate": float(counts.mean()) if len(counts) else 0.}


def identity(trade):
    return trade["Family"], trade["SignalAt"], trade["Direction"]


def run(path, inventory_path, output):
    if output.exists():
        raise ValueError("Refusing to overwrite feature-study evidence")
    markets = {market: [] for market in ["nifty", "bank-nifty", "sensex"]}
    with path.open() as stream:
        for line in stream:
            event = json.loads(line)
            markets[event["market"]].append(event)
    inventory = json.loads(inventory_path.read_text())
    reports, models, comparisons = [], {}, []
    for market, events in markets.items():
        augment_known_context(events, inventory_path.parent, market)
        params, weights, training = train(events)
        scores = transform(np.asarray([vector(event) for event in events]), params) @ weights
        models[market] = {**training, "featureNames": FEATURES + ["Efficiency*emaSpreadAtr", "Efficiency*progress3Atr",
            "Flips*confirmedFive", "emaDistanceAtr*progress3Atr"] + FAMILIES,
            "boundsLow": params[0].tolist(), "boundsHigh": params[1].tolist(), "mean": params[2].tolist(),
            "scale": params[3].tolist(), "weightsWithIntercept": weights.tolist(), "threshold": THRESHOLD}
        calendar = [row["date"] for row in inventory["markets"][market]["coverage"]]
        for horizon in [15, 30, 60]:
            for delay in [0, 1]:
                portfolios = {name: select(events, scores, horizon, delay, name == "FeatureGate")
                              for name in ["AllSetups", "FeatureGate"]}
                for friction in [0., .1, .2]:
                    for name, (selected, censored) in portfolios.items():
                        for cohort in ["AllPeriods"] + PERIODS:
                            dates = [date for date in calendar if cohort == "AllPeriods" or period(date) == cohort]
                            reports.append({"market": market, "portfolio": name, "horizon": horizon, "delay": delay,
                                            "normalizedFrictionR": friction, "period": cohort,
                                            "metrics": metrics(selected, dates, friction, censored)})
                if horizon == 30 and delay == 0:
                    baseline, bad_baseline = portfolios["AllSetups"]
                    candidate, bad_candidate = portfolios["FeatureGate"]
                    for cohort in PERIODS:
                        dates = [date for date in calendar if period(date) == cohort and date not in bad_baseline | bad_candidate]
                        old = {identity(t): t for date in dates for t in baseline.get(date, [])}
                        new = {identity(t): t for date in dates for t in candidate.get(date, [])}
                        missed = [t for key, t in old.items() if key not in new and t["GrossR"] > .1]
                        replacements = [t for key, t in new.items() if key not in old]
                        comparisons.append({"market": market, "period": cohort, "supportedDates": len(dates),
                            "excludedCensoredDates": len([d for d in calendar if period(d) == cohort]) - len(dates),
                            "beforeNetStressR": sum(t["GrossR"] - .1 for t in old.values()),
                            "afterNetStressR": sum(t["GrossR"] - .1 for t in new.values()),
                            "missedWinningSetups": missed, "replacements": replacements})
        print(market, "development observations", training["trainingEvents"], "chosen alpha", training["regularization"], flush=True)
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    report = {"scope": "Secondary frozen causal-feature INDEX study, not deployed strategy, option fills or rupee P&L.",
              "protocol": "docs/long-history-entry-study-20261207.md", "eventSha256": digest.hexdigest(),
              "threshold": THRESHOLD, "selection": "first3 chronologically qualifying, nonoverlapping; unknown selected inventory censors the remaining session",
              "models": models, "reports": reports, "supportedComparisons": comparisons}
    output.write_text(json.dumps(report, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("events", type=Path)
    parser.add_argument("inventory", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    run(args.events, args.inventory, args.output)
