import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("baseline", Path(__file__).with_name("deploy-infra-baseline.py"))
baseline = importlib.util.module_from_spec(spec)
spec.loader.exec_module(baseline)


class ReleasePathTests(unittest.TestCase):
    @patch.dict(os.environ, {"PG_HOST": "test", "PG_LOGIN": "login", "PG_DATABASE": "paper",
                             "PG_ADMIN_PASSWORD": "test-password"})
    @patch.object(baseline, "run")
    def test_redeployment_preserves_pool_cap_and_does_not_rewrite_unchanged_settings(self, run):
        run.return_value = "[]"
        baseline.configure("group", "app")
        call = run.call_args.args
        updates = dict(v.split("=", 1) for v in call[call.index("--settings") + 1:-2])
        self.assertTrue(updates["ConnectionStrings__TradingDatabase"].endswith(
            ";Maximum Pool Size=15;Connection Idle Lifetime=30"))
        self.assertEqual("false", updates["DatabaseInitialization__ApplyMigrations"])
        self.assertEqual("false", updates["PaperTradeReset__Enabled"])
        self.assertTrue(updates["Diagnostics__ReadOnlyApiKey"])
        run.reset_mock()
        run.return_value = json.dumps([{"name": k, "value": v} for k, v in updates.items()])
        baseline.configure("group", "app")
        self.assertEqual(1, run.call_count)
        self.assertIn("list", run.call_args.args)
        updates["DatabaseInitialization__ApplyMigrations"] = "true"
        run.return_value = json.dumps([{"name": k, "value": v} for k, v in updates.items()])
        baseline.configure("group", "app")
        changed = run.call_args.args
        self.assertEqual(("DatabaseInitialization__ApplyMigrations=false",),
                         changed[changed.index("--settings") + 1:-2])

    @patch.object(baseline, "run")
    def test_full_infra_preserves_capacity_and_never_guesses_on_lookup_failure(self, run):
        for sku in ("B1", "B2", "B3"):
            run.return_value = json.dumps([{"name": sku, "capacity": 1}])
            self.assertEqual(sku, baseline.current_plan_sku("group"))
        run.return_value = "[]"
        self.assertEqual("B1", baseline.current_plan_sku("group"))
        for invalid in ("", '[{"name":"S1","capacity":1}]', '[{"name":"B2","capacity":2}]'):
            run.return_value = invalid
            with self.assertRaises(ValueError):
                baseline.current_plan_sku("group")
        run.side_effect = TimeoutError
        with self.assertRaises(TimeoutError):
            baseline.current_plan_sku("group")

    def test_only_identical_proof_can_enable_reuse(self):
        previous = {"outputs":{"webAppName":"example"}, "source":"commit-tree", "observed":"live-hash"}
        with tempfile.TemporaryDirectory() as directory:
            proof = Path(directory)/"proof.json"
            proof.write_text(json.dumps(previous))
            output = Path(directory)/"out"
            for current in (previous, dict(previous, source="changed"), dict(previous, observed="drift"), None):
                with self.subTest(current=current), patch.dict(os.environ, GITHUB_OUTPUT=str(output)), \
                     patch.object(baseline.sys, "argv", ["script", "reuse", str(proof)]), \
                     patch.object(baseline, "observe", return_value=current,
                                  side_effect=TimeoutError if current is None else None):
                    output.write_text("")
                    if current == previous:
                        baseline.main()
                        self.assertIn("reuse=true", output.read_text())
                    else:
                        with self.assertRaises((ValueError, TimeoutError)):
                            baseline.main()
                        self.assertEqual("", output.read_text())


if __name__ == "__main__":
    unittest.main()
