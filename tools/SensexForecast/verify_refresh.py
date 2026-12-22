"""Rebuild the latest block from the same frozen input snapshot in isolation."""
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
import refresh


def verify():
    original = refresh.PACKAGE.read_bytes()
    spec = json.loads(original)
    baseline = dict(spec, blocks=spec["blocks"][:-3])
    start = refresh.next_period(baseline)
    scratch = refresh.HERE.parents[1] / ".local"
    scratch.mkdir(exist_ok=True)
    with TemporaryDirectory(dir=scratch) as tmp:
        package = Path(tmp) / "baseline.json"
        candidate = Path(tmp) / "candidate.json"
        prior = json.dumps(baseline).encode()
        package.write_bytes(prior)
        for bad in [dict(spec, blocks=spec["blocks"][:-1]), dict(spec, columns=[]),
                    dict(spec, blocks=spec["blocks"][::-1])]:
            candidate.write_text(json.dumps(bad))
            try:
                refresh.install(package, prior, candidate, start)
            except ValueError:
                pass
            else:
                raise ValueError("Invalid package was accepted")
            if package.read_bytes() != prior:
                raise ValueError("Failed refresh changed the baseline")
        with patch.object(refresh, "PACKAGE", package):
            refresh.main()
            if json.loads(package.read_bytes()) != spec:
                raise ValueError("Retraining did not reproduce the published forecast")
            # A repeated check with valid coverage must be a no-op.
            with patch.object(refresh.subprocess, "run", side_effect=AssertionError):
                refresh.main()
        if refresh.PACKAGE.read_bytes() != original:
            raise ValueError("Verification modified the real package")
    print("Reproduced package and verified failure isolation and idempotence.")


if __name__ == "__main__":
    verify()
