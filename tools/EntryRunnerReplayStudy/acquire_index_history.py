"""Read-only official index history acquisition for reproducible offline research.

No credentials, broker sessions, orders, production settings or deployments.
Original response bytes and per-page checksums are retained; research never
silently combines a different response into an existing dated page.
"""
import argparse
import calendar
import datetime as dt
import hashlib
import json
from pathlib import Path
import time
import urllib.error
import urllib.parse
import urllib.request

MARKETS = {
    "nifty": "NSE_INDEX|Nifty 50",
    "bank-nifty": "NSE_INDEX|Nifty Bank",
    "sensex": "BSE_INDEX|SENSEX",
}
IST = dt.timezone(dt.timedelta(hours=5, minutes=30))


def pages(first, last):
    current = first
    while current <= last:
        end = min(last, current.replace(day=calendar.monthrange(current.year, current.month)[1]))
        yield current, end
        current = end + dt.timedelta(days=1)


def validate(raw, first, last):
    payload = json.loads(raw)
    if payload.get("status") != "success" or not isinstance(payload.get("data", {}).get("candles"), list):
        raise ValueError("Historical endpoint did not return a candle response")
    seen = {}
    for row in payload["data"]["candles"]:
        if not isinstance(row, list) or len(row) < 6:
            raise ValueError("Malformed historical candle")
        at = dt.datetime.fromisoformat(row[0]).astimezone(IST)
        if not first <= at.date() <= last:
            raise ValueError("Candle outside requested dated page")
        o, h, low, close = map(float, row[1:5])
        if low <= 0 or h < max(o, close) or low > min(o, close):
            raise ValueError("Invalid historical OHLC bounds")
        if at in seen and seen[at] != row:
            raise ValueError("Conflicting duplicate candle")
        seen[at] = row
    return seen


def fetch(output, first, last):
    output.mkdir(parents=True, exist_ok=True)
    failures = []
    for market, instrument in MARKETS.items():
        directory = output / market
        directory.mkdir(exist_ok=True)
        for lower, upper in pages(first, last):
            path = directory / f"{lower}_{upper}.json"
            receipt = path.with_suffix(".receipt.json")
            url = ("https://api.upstox.com/v3/historical-candle/" + urllib.parse.quote(instrument, safe="")
                   + f"/minutes/1/{upper}/{lower}")
            try:
                if path.exists():
                    raw = path.read_bytes()
                    saved = json.loads(receipt.read_text())
                    if saved["sha256"] != hashlib.sha256(raw).hexdigest() or saved["url"] != url:
                        raise ValueError("Existing evidence identity differs; refusing overwrite")
                    rows = validate(raw, lower, upper)
                    print(f"REUSED {market} {lower}: {len(rows)} candles", flush=True)
                    continue
                # The official edge rejects Python's default urllib agent even
                # for public candles; identify the offline research client.
                request = urllib.request.Request(url, headers={"Accept": "application/json",
                    "User-Agent": "Mozilla/5.0 (compatible; SarthicoHistoricalResearch/1.0)"})
                for attempt in range(3):
                    try:
                        with urllib.request.urlopen(request, timeout=25) as response:
                            raw = response.read(16 * 1024 * 1024 + 1)
                        if len(raw) > 16 * 1024 * 1024:
                            raise ValueError("Historical page exceeds bounded response allowance")
                        break
                    except urllib.error.HTTPError as error:
                        if error.code not in (429, 500, 502, 503, 504) or attempt == 2:
                            raise
                        time.sleep(min(15, 2 ** (attempt + 1)))
                rows = validate(raw, lower, upper)
                with path.open("xb") as stream:
                    stream.write(raw)
                receipt.write_text(json.dumps({"url": url, "market": market,
                    "instrument": instrument, "from": str(lower), "through": str(upper),
                    "retrievedAtUtc": dt.datetime.now(dt.timezone.utc).isoformat(),
                    "sha256": hashlib.sha256(raw).hexdigest(), "candles": len(rows)}, indent=2))
                print(f"SAVED {market} {lower}: {len(rows)} candles", flush=True)
                time.sleep(0.5)
            except (OSError, ValueError) as error:
                failures.append({"market": market, "from": str(lower), "through": str(upper),
                                 "error": type(error).__name__, "message": str(error)[:250]})
                print(f"FAILED {market} {lower}: {type(error).__name__}", flush=True)
    return failures


def inventory(output):
    markets = {}
    for market in MARKETS:
        by_day = {}
        count = 0
        for path in sorted((output / market).glob("*.json")):
            if path.name.endswith(".receipt.json"):
                continue
            lower, upper = (dt.date.fromisoformat(x) for x in path.stem.split("_"))
            raw = path.read_bytes()
            receipt = json.loads(path.with_suffix(".receipt.json").read_text())
            if hashlib.sha256(raw).hexdigest() != receipt["sha256"]:
                raise ValueError("Downloaded response checksum mismatch")
            for at, row in validate(raw, lower, upper).items():
                if at.second or not dt.time(9, 15) <= at.time().replace(tzinfo=None) < dt.time(15, 30):
                    continue
                day = by_day.setdefault(str(at.date()), {})
                key = at.hour * 60 + at.minute
                if key in day and day[key] != row:
                    raise ValueError("Conflicting cross-page candle")
                day[key] = row
                count += 1
        sessions = []
        for day, bars in sorted(by_day.items()):
            missing = [f"{minute // 60:02}:{minute % 60:02}" for minute in range(555, 930) if minute not in bars]
            sessions.append({"date": day, "candles": len(bars), "regularMinutesComplete": not missing,
                             "missingMinutes": missing})
        markets[market] = {"candles": count, "sessions": len(sessions),
                           "completeSessions": sum(x["regularMinutesComplete"] for x in sessions),
                           "firstDate": sessions[0]["date"] if sessions else None,
                           "lastDate": sessions[-1]["date"] if sessions else None,
                           "coverage": sessions}
    return markets


def fetch_intraday(output, day):
    """Dated separate current-session evidence; never overwrite historical pages."""
    failures = []
    for market, instrument in MARKETS.items():
        directory = output / market
        directory.mkdir(parents=True, exist_ok=True)
        path = directory / f"{day}_{day}.json"
        if path.exists():
            raise ValueError("Current-session evidence already exists; refusing overwrite")
        url = ("https://api.upstox.com/v3/historical-candle/intraday/" + urllib.parse.quote(instrument, safe="") + "/minutes/1")
        try:
            request = urllib.request.Request(url, headers={"Accept": "application/json",
                "User-Agent": "Mozilla/5.0 (compatible; SarthicoHistoricalResearch/1.0)"})
            with urllib.request.urlopen(request, timeout=25) as response:
                raw = response.read(16 * 1024 * 1024 + 1)
            if len(raw) > 16 * 1024 * 1024:
                raise ValueError("Current-session response exceeds bound")
            rows = validate(raw, day, day)
            with path.open("xb") as stream:
                stream.write(raw)
            path.with_suffix(".receipt.json").write_text(json.dumps({"url": url, "market": market,
                "instrument": instrument, "from": str(day), "through": str(day),
                "retrievedAtUtc": dt.datetime.now(dt.timezone.utc).isoformat(),
                "sha256": hashlib.sha256(raw).hexdigest(), "candles": len(rows)}, indent=2))
            print(f"SAVED {market} current dated session {day}: {len(rows)} candles", flush=True)
        except (OSError, ValueError) as error:
            failures.append({"market": market, "date": str(day), "error": type(error).__name__, "message": str(error)[:250]})
    return failures


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--from-date", default="2024-12-01")
    parser.add_argument("--through", default="2026-12-07")
    parser.add_argument("--inventory-only", action="store_true")
    parser.add_argument("--intraday-date", type=dt.date.fromisoformat)
    args = parser.parse_args()
    first, last = dt.date.fromisoformat(args.from_date), dt.date.fromisoformat(args.through)
    if last < first or (last - first).days > 1100:
        raise ValueError("Research acquisition must be a bounded chronological range")
    if args.intraday_date:
        first = last = args.intraday_date
        failures = fetch_intraday(args.output, args.intraday_date)
    else:
        failures = [] if args.inventory_only else fetch(args.output, first, last)
    report = {"scope": "Official one-minute index OHLC only; not option quotes or after-cost option replay.",
              "source": "Upstox historical candles V3; no token or authentication changes",
              "requestedFrom": str(first), "requestedThrough": str(last),
              "markets": inventory(args.output), "failedPages": failures}
    summary = args.output / "inventory.json"
    summary.write_text(json.dumps(report, indent=2))
    for market, data in report["markets"].items():
        print(f"{market}: {data['candles']} candles, {data['sessions']} dates, {data['completeSessions']} complete regular sessions", flush=True)
    if failures:
        raise SystemExit(2)


if __name__ == "__main__":
    main()
