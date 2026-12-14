import importlib.util
import io
from pathlib import Path
import unittest
from unittest.mock import mock_open, patch

spec = importlib.util.spec_from_file_location("schema", Path(__file__).with_name("check-website-schema-ready.py"))
schema = importlib.util.module_from_spec(spec)
spec.loader.exec_module(schema)


class SchemaReadinessTests(unittest.TestCase):
    def test_workflow_outputs_through_both_paths(self):
        def stage(phase, response):
            out = mock_open()
            with patch("builtins.open", out), patch.object(schema, "probe", return_value=response):
                schema.main(phase)
            return dict(line.args[0].split("=", 1) for line in out().write.call_args_list if "=" in line.args[0])

        for pending in (True, False):
            env = dict(APP="example", RESOURCE_GROUP="group", GITHUB_SHA="a"*40, GITHUB_OUTPUT="out")
            with self.subTest(pending=pending), patch.dict(schema.os.environ, env, clear=True), \
                    patch.object(schema, "safety_settings_are_off", return_value=True), \
                    patch.object(schema.time, "sleep"):
                schema.os.environ["BEFORE_BOOT"] = stage("before", ("old", "normal", "ready"))["boot"]
                inspected = stage("inspect", ("new", "normal", "pending" if pending else "ready"))
                self.assertEqual(str(pending).lower(), inspected["required"])
                schema.os.environ.update(INSPECT_BOOT=inspected["boot"], MIGRATION_REQUIRED=inspected["required"])
                if pending:
                    with self.assertRaises(ValueError):
                        stage("final", ("new", "normal", "ready"))
                    schema.os.environ["MIGRATION_BOOT"] = stage("migrate", ("m", "migrating", "ready"))["boot"]
                final = "replacement" if pending else "new"
                self.assertEqual(final, stage("final", (final, "normal", "ready"))["boot"])

    def wait(self, samples, phase="inspect", excluded=()):
        readings = iter(samples)
        self.elapsed = 0
        def advance(seconds):
            self.elapsed += seconds
        return schema.wait_for_worker(lambda: next(readings, None), phase, excluded,
                                      sleep=advance, clock=lambda: self.elapsed)

    def test_slow_restart_at_254_seconds_is_not_a_schema_change(self):
        ready = ("new", "normal", "ready")
        self.assertEqual(ready, self.wait([None] * 51 + [ready] * 3))
        self.assertGreaterEqual(self.elapsed, 255)

    def test_timeout_or_intermittent_response_never_authorizes_migration(self):
        pending = ("new", "normal", "pending")
        for readings in ([], [pending, pending, None, pending], [pending, ("other", "normal", "pending"), pending]):
            with self.assertRaises(TimeoutError):
                self.wait(readings)
            self.assertEqual(480, self.elapsed)

    def test_only_positive_evidence_of_pending_schema_allows_migration(self):
        pending = ("new", "normal", "pending")
        self.assertEqual(pending, self.wait([pending] * 3))
        migrated = ("migrating", "migrating", "ready")
        self.assertEqual(migrated, self.wait([pending] * 4 + [migrated] * 3, "migrate", ["new"]))

    def test_green_old_worker_is_not_the_restart_that_follows_migration(self):
        old = ("old", "normal", "ready")
        migrating = ("during", "migrating", "ready")
        new = ("new", "normal", "ready")
        with self.assertRaises(TimeoutError):
            self.wait([old] * 40 + [migrating] * 56, "final", ["old", "during"])
        self.assertEqual(new, self.wait([old] * 40 + [migrating] * 5 + [new] * 7, "final", ["old", "during"]))
        self.assertEqual(255, self.elapsed)

    def test_worker_change_or_failure_resets_stability_window(self):
        ready = ("new", "normal", "ready")
        for change in (None, ("second", "normal", "ready"), ("new", "normal", "pending")):
            with self.assertRaises(TimeoutError):
                self.wait([ready] * 6 + [change] + [ready] * 6, "final")

    def test_http_errors_wrong_build_and_incomplete_headers_fail_closed(self):
        sha = "a" * 40
        boot = "b" * 32
        for status, version, stamp, marker, outcome in (
            (200, sha, boot, None, "ready"),
            (200, sha + "." + sha, boot, None, "ready"),
            (503, sha, boot, "pending", "pending"),
            (503, sha, boot, None, None),
            (503, "e" * 40, boot, "pending", None),
            (503, sha, "", "pending", None),
            (200, sha + ".old", boot, None, None),
            (502, sha, boot, "pending", None),
        ):
            with self.subTest(status=status, version=version, boot=stamp, marker=marker):
                response = io.BytesIO(b"Healthy")
                response.status = status
                response.headers = {"X-Release-Build": "1.0.0+" + version,
                                    "X-Release-Boot": stamp, "X-Release-Mode": "normal"}
                if marker:
                    response.headers["X-Release-Schema"] = marker
                with patch.object(schema.urllib.request, "urlopen", return_value=response) as read:
                    if status != 200:
                        read.side_effect = schema.urllib.error.HTTPError(
                            "https://example", status, "Error", response.headers, response)
                    self.assertEqual((boot, "normal", outcome) if outcome else None, schema.probe("example", sha))
        with patch.object(schema.urllib.request, "urlopen", side_effect=TimeoutError):
            self.assertIsNone(schema.probe("example", sha))

    def test_reset_and_migration_flags_must_be_checked(self):
        for flag, count in (("", 1), ("true", 1), ("false", 0), ("false", 1)):
            with self.subTest(flag=flag, count=count), patch.object(schema.subprocess, "run") as run:
                run.return_value.stdout = schema.json.dumps({"diagnostics": count, "flags": [
                    {"key": "DatabaseInitialization__ApplyMigrations", "setting": flag},
                    {"key": "PaperTradeReset__Enabled", "setting": "false"}]})
                self.assertEqual(flag == "false" and count == 1, schema.safety_settings_are_off("group", "app"))


if __name__ == "__main__":
    unittest.main()
