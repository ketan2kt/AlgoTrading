"""Run on the local data PC, never in the trading worker or on Azure."""
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
import argparse
import json
import os
import subprocess
import sys

HERE = Path(__file__).resolve().parent
PACKAGE = HERE.parents[1] / 'src/TradingSystem.Application/Execution/SensexContinuation/study32-model.json'
DLL = HERE / 'bin/Release/net10.0/SensexForecast.dll'


def next_period(pack):
    ends = {max(b['end'] for b in pack['blocks'] if b['head'] == h) for h in range(3)}
    if len(ends) != 1:
        raise ValueError("Different end dates for forecast heads")
    period = ends.pop()
    return date(period // 100, period % 100, 1)


def install(path, original, candidate, start):
    old = json.loads(original)
    new = json.loads(candidate.read_bytes())
    n = len(old['blocks'])
    if (new['schema'] != old['schema'] or new['columns'] != old['columns']
            or new['blocks'][:n] != old['blocks'] or len(new['blocks']) != n + 3
            or next_period(old) != start or [b['head'] for b in new['blocks'][n:]] != [0, 1, 2]):
        raise ValueError("Unexpected changes to the model or its history")
    subprocess.run(['dotnet', DLL, 'validate', candidate, start.isoformat()], check=True)
    if path.read_bytes() != original:
        raise ValueError("Package changed during training")
    # Training can finish before the validator's build. Invalidate incremental
    # builds so the embedded resource cannot lag behind the validated file.
    os.utime(candidate)
    os.replace(candidate, path)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('data', type=Path, help='Verified data directory, with bars/ and sensex-contracts.parquet')
    args = parser.parse_args()
    original = PACKAGE.read_bytes()
    start = next_period(json.loads(original))
    today = datetime.now(timezone(timedelta(hours=5, minutes=30))).date()
    print('Current forecast through', start - timedelta(days=1), flush=True)
    if today < start - timedelta(days=21):
        return
    if today >= start:
        raise ValueError("Forecast already expired; review missed refresh before changing past dates")
    subprocess.run(['dotnet', 'build', HERE / 'SensexForecast.csproj', '-c', 'Release', '-m:1'], check=True)
    # Scratch data stays on the local volume. Never stage inputs, labels or training caches.
    scratch = HERE.parents[1] / '.local'
    scratch.mkdir(exist_ok=True)
    with TemporaryDirectory(prefix='forecast-', dir=scratch) as tmp:
        data = args.data.resolve(strict=True).as_posix()
        def run(*cmd):
            subprocess.run(cmd, cwd=tmp, check=True, timeout=1800)
        run(sys.executable, HERE / 'prepare.py', data, start.isoformat())
        run('dotnet', DLL)
        run(sys.executable, HERE / 'features.py')
        run(sys.executable, HERE / 'fit.py', PACKAGE, start.isoformat())
        install(PACKAGE, original, Path(tmp) / 'candidate.json', start)
    print('Extended forecast. Run technical checks before publishing.')


if __name__ == '__main__':
    main()
