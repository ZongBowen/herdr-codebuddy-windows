"""Exercise the real launcher, npm-style batch shim, and process exit codes."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from windows_e2e import ROOT, TransientProbe, probe_status, wait_for


class LauncherTests(unittest.TestCase):
    def run_shim(self, prefix):
        with tempfile.TemporaryDirectory(prefix=prefix, dir=ROOT / ".tmp") as tmp:
            work = Path(tmp)
            fixture = work / "fixture"
            fixture.mkdir()
            (fixture / "package.json").write_text(json.dumps({"name": "fixture-cli", "version": "1.0.0",
                                                             "bin": {"codebuddy": "fixture.cjs"}}))
            (fixture / "fixture.cjs").write_text(
                '#!/usr/bin/env node\nrequire("node:fs").writeFileSync("argv.json", JSON.stringify(process.argv.slice(2)));'
                'process.exit(Number(process.env.FIXTURE_EXIT));', encoding="ascii")
            npm_cli = Path(shutil.which("npm.cmd")).parent / "node_modules/npm/bin/npm-cli.js"
            subprocess.run(["node", npm_cli, "install", "--offline", "--install-links", "--ignore-scripts",
                            "--no-audit", "--no-fund", "--cache", work / "cache",
                            "--prefix", work / "package", fixture],
                           cwd=work, check=True, capture_output=True, timeout=30)
            shim = work / "package/node_modules/.bin/codebuddy.cmd"
            plugin = work / "mod"
            shutil.copytree(ROOT / "plugin", plugin)
            env = dict(os.environ, HERDR_CODEBUDDY_CLI=str(shim), HERDR_CODEBUDDY_PLUGIN_DIR=str(plugin))
            env.pop("HC_TERMINAL_ID", None)
            exe = ROOT / "bin/herdr-codebuddy.exe"
            for args, code in [(["run"], 0), (["run", "--resume", "abc-012"], 37)]:
                result = subprocess.run([exe, *args], env=dict(env, FIXTURE_EXIT=str(code)),
                                        cwd=work, timeout=10)
                self.assertEqual(result.returncode, code)
                self.assertEqual(json.loads((work / "argv.json").read_text(encoding="utf-8")),
                                 args[1:] + ["--plugin-dir", str(plugin)])
            for args in [[], ["run", "prompt"], ["run", "--resume"], ["run", "--resume", "a&b"]]:
                self.assertEqual(subprocess.run([exe, *args], env=env, cwd=work,
                                                capture_output=True).returncode, 2)

    def test_shim(self):
        self.run_shim("中文 & (test)! %PATH% ' ")

    def test_standard_shim_path(self):
        self.run_shim("shim-")

    def test_transient_probe(self):
        replies = iter([RuntimeError("service unavailable"), "", '{"status":"done"}'])
        last = {"status": "idle"}

        def probe():
            reply = next(replies)
            if isinstance(reply, Exception):
                raise reply
            return reply

        with self.assertRaisesRegex(TransientProbe, "service unavailable.*idle"):
            probe_status(probe, last)
        self.assertEqual(wait_for("recovery", lambda: probe_status(probe, last), 1), {"status": "done"})


if __name__ == "__main__":
    unittest.main()
