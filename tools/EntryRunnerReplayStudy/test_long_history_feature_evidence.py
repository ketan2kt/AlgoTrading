"""Offline study integrity tests; no network or production access."""
import copy
import datetime as dt
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import numpy as np
import long_history_feature_evidence as study


def event(index, gross=-1., period="Development", date="2025-01-02"):
    at = dt.datetime.fromisoformat(date + "T10:00:00+05:30") + dt.timedelta(minutes=index * 2)
    trade = None if gross is None else {"Family": "AcceptedBreak", "SignalAt": at.isoformat(), "Direction": 0,
        "EntryAt": at.isoformat(), "ExitAt": (at + dt.timedelta(minutes=1)).isoformat(), "GrossR": gross}
    return {"date": date, "period": period, "signalAt": at.isoformat(),
        "signal": {"Family": "AcceptedBreak"}, "features": {name: .5 for name in study.FEATURES},
        "labels": [{"horizon": 30, "delay": 0, "trade": trade}]}


class IntegrityTests(unittest.TestCase):
    def test_first_three_are_not_best_three(self):
        events = [event(0), event(1), event(2), event(3, 2.)]
        selected, censored = study.select(events, np.ones(4), 30, 0, True)
        trades = selected["2025-01-02"]
        self.assertEqual(3, len(trades))
        self.assertTrue(all(t["GrossR"] == -1 for t in trades))
        self.assertFalse(censored)

    def test_unknown_inventory_blocks_later_winner(self):
        selected, censored = study.select([event(0, None), event(1, 2.)], np.ones(2), 30, 0, True)
        self.assertFalse(selected["2025-01-02"])
        self.assertIn("2025-01-02", censored)

    def test_known_pre_fill_invalidation_is_not_unknown_open_inventory(self):
        invalid = event(0, None)
        invalid["labels"][0]["knownInvalidatedBeforeFill"] = True
        selected, censored = study.select([invalid, event(1, 2.)], np.ones(2), 30, 0, True)
        self.assertEqual(1, len(selected["2025-01-02"]))
        self.assertFalse(censored)

    def test_future_period_labels_and_features_never_fit_the_model(self):
        development = []
        for i in range(600):
            date = str(dt.date(2025, 1, 1) + dt.timedelta(days=i % 360))
            row = event(i % 30, (-1 if i % 3 else 2), date=date)
            row["features"]["Efficiency"] = (i % 25) / 25
            development.append(row)
        future = event(0, 2., period="HistoricalTest", date="2026-09-01")
        original = study.train(development + [future])
        future["labels"][0]["trade"]["GrossR"] = -999
        future["features"]["Efficiency"] = 999
        changed = study.train(development + [future])
        np.testing.assert_array_equal(original[1], changed[1])
        for left, right in zip(original[0], changed[0]):
            np.testing.assert_array_equal(left, right)
        self.assertEqual(original[2], changed[2])

    def test_context_never_reads_later_current_day_levels(self):
        with tempfile.TemporaryDirectory(prefix="sarthi-history-context-") as directory:
            root = Path(directory)
            market = root / "nifty"
            market.mkdir()
            start = dt.datetime.fromisoformat("2025-01-02T09:15:00+05:30")
            rows = [[(start + dt.timedelta(minutes=i)).isoformat(), 100, 102, 99, 101, 0, 0] for i in range(35)]
            record = {"date": "2025-01-02", "signalAt": (start + dt.timedelta(minutes=25)).isoformat(),
                      "signal": {"Index": 24, "Atr": 2., "Direction": 0, "Invalidation": 98.}, "features": {}}
            path = market / "2025-01-02_2025-01-02.json"
            def save():
                raw = json.dumps({"data": {"candles": rows}}).encode()
                path.write_bytes(raw)
                path.with_suffix(".receipt.json").write_text(json.dumps({"sha256": hashlib.sha256(raw).hexdigest()}))
            save()
            before = copy.deepcopy(record)
            study.augment_known_context([before], root, "nifty")
            for row in rows[25:]:
                row[2:5] = [20000, 1, 15000]
            save()
            after = copy.deepcopy(record)
            study.augment_known_context([after], root, "nifty")
            self.assertEqual(before["features"], after["features"])


if __name__ == "__main__":
    unittest.main()
