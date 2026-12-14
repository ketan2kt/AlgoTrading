"""Fail closed on a slow/unreachable worker. Only explicit pending migrations authorize a restart."""
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
from http.client import HTTPException


def safety_settings_are_off(group, app):
    # Check the Azure flags too, without returning any secret values.
    check = ("{flags:[?name=='DatabaseInitialization__ApplyMigrations' || name=='PaperTradeReset__Enabled']"
             ".{key:name,setting:value},diagnostics:length([?name=='Diagnostics__ReadOnlyApiKey' && value])}")
    values = json.loads(subprocess.run(
        ["az", "webapp", "config", "appsettings", "list", "-g", group, "-n", app,
         "--query", check, "-o", "json"], capture_output=True, text=True, check=True, timeout=45).stdout)
    return values["diagnostics"] == 1 and {v["key"]: v["setting"] for v in values["flags"]} == {
        "DatabaseInitialization__ApplyMigrations": "false", "PaperTradeReset__Enabled": "false"}


def probe(app, sha):
    """A previous worker, generic Azure 503, DB outage and missing metadata are all inconclusive."""
    req = urllib.request.Request(f"https://{app}.azurewebsites.net/health/ready",
                                 headers={"Cache-Control": "no-cache"})
    try:
        try:
            response = urllib.request.urlopen(req, timeout=8)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            headers = response.headers
            build = headers.get("X-Release-Build")
            boot = headers.get("X-Release-Boot", "")
            mode = headers.get("X-Release-Mode")
            expected = f"1.0.0+{sha}"
            if build not in (expected, f"{expected}.{sha}") or not re.fullmatch("[a-f0-9]{32}", boot):
                return None
            schema = headers.get("X-Release-Schema")
            if response.status == 200 and schema is None and response.read(16) == b"Healthy":
                return (boot, mode, "ready")
            if response.status == 503 and schema == "pending":
                return (boot, mode, "pending")
    except (OSError, HTTPException):
        pass
    return None


def wait_for_worker(read, phase, excluded=(), *, sleep=time.sleep, clock=time.monotonic):
    mode = "migrating" if phase == "migrate" else "normal"
    deadline = clock() + (900 if phase == "migrate" else 480)
    # Require continuity even when Azure rotates HTTP requests across workers.
    previous, consecutive = None, 0
    while clock() < deadline:
        sample = read()
        valid = (sample and sample[0] not in excluded and sample[1] == mode
                 and (sample[2] == "ready" or (phase == "inspect" and sample[2] == "pending")))
        if not valid:
            previous, consecutive = None, 0
        else:
            consecutive = consecutive + 1 if sample == previous else 1
            previous = sample
            if consecutive >= (7 if phase == "final" else 3) and clock() < deadline:
                return sample
        sleep(5)
    raise TimeoutError(f"{phase} readiness not established")


def main(phase):
    app, group, sha = (os.environ.get(key, "") for key in ("APP", "RESOURCE_GROUP", "GITHUB_SHA"))
    if not re.fullmatch("[a-zA-Z0-9-]+", app) or not re.fullmatch("[a-f0-9]{40}", sha):
        raise ValueError("invalid release identifiers")
    if phase == "before":
        sample = probe(app, sha)
        if sample:
            with open(os.environ["GITHUB_OUTPUT"], "a") as out:
                print(f"boot={sample[0]}", file=out)
        return
    if phase not in ("inspect", "migrate", "final"):
        raise ValueError("invalid phase")
    if phase != "migrate" and not safety_settings_are_off(group, app):
        raise RuntimeError("unsafe deployment settings")
    if phase == "final":
        decision = os.environ.get("MIGRATION_REQUIRED")
        if decision not in ("true", "false") or not os.environ.get("INSPECT_BOOT"):
            raise ValueError("missing inspection result")
        if decision == "true" and not os.environ.get("MIGRATION_BOOT"):
            raise ValueError("missing migration result")
    excluded = [os.environ.get("BEFORE_BOOT")]
    if phase == "migrate" or (phase == "final" and os.environ.get("MIGRATION_REQUIRED") == "true"):
        if not os.environ.get("INSPECT_BOOT"):
            raise ValueError("missing initial process")
        excluded.extend([os.environ["INSPECT_BOOT"], os.environ.get("MIGRATION_BOOT")])
    boot, _, status = wait_for_worker(lambda: probe(app, sha), phase, excluded, sleep=time.sleep)
    with open(os.environ["GITHUB_OUTPUT"], "a") as out:
        print(f"boot={boot}", file=out)
        if phase == "inspect":
            print("required=" + ("true" if status == "pending" else "false"), file=out)
    print(f"{phase}: stable release, schema {status}.")


if __name__ == "__main__":
    try:
        main(sys.argv[1])
    except Exception as exc:
        print(f"Release verification failed ({type(exc).__name__}). No fallback restart.", file=sys.stderr)
        sys.exit(1)
