"""Run a native CodeBuddy turn in an isolated herdr-core, optionally via herdr-app."""
import argparse
import json
import os
import re
import subprocess
import tempfile
import threading
import time
import uuid
import shutil
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


class Model(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        if self.path != "/v1/chat/completions":
            self.send_error(404)
            return
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        tools = [t["function"]["name"] for t in request.get("tools", [])]
        used = any(m.get("role") == "tool" for m in request.get("messages", []))
        reason = "stop"
        delta = {"role": "assistant", "content": "Fixture complete."}
        if "Write" in tools and not used:
            call = {"name": "Write", "arguments": json.dumps({
                "file_path": str(self.server.target), "content": "fixture",
            })}
            delta = {"role": "assistant", "tool_calls": [
                {"index": 0, "id": "fixture_write", "type": "function", "function": call}
            ]}
            reason = "tool_calls"
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        time.sleep(0.7)
        try:
            for data, end in [(delta, None), ({}, reason)]:
                chunk = {"id": "fixture", "model": "herdr-test", "object": "chat.completion.chunk",
                         "created": int(time.time()), "choices": [{"index": 0, "delta": data, "finish_reason": end}]}
                self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode())
            self.wfile.write(b"data: [DONE]\n\n")
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass  # CodeBuddy can cancel suggestion requests when the interactive session exits.


def wait_for(description, probe, seconds=35):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        result = probe()
        if result:
            return result
        time.sleep(0.15)
    raise RuntimeError("Timed out waiting for " + description)


def main(use_app, decision, resume, replace_launcher, reporting_disabled):
    scratch = ROOT / ".tmp"
    scratch.mkdir(exist_ok=True)
    base = Path(tempfile.mkdtemp(prefix="e2e-", dir=scratch))
    work, cfg, app_home = base / "work", base / "buddy", base / "app"
    for folder in [work, cfg, app_home]:
        folder.mkdir()
    model = ThreadingHTTPServer(("127.0.0.1", 0), Model)
    model.target = work / "demo.txt"
    threading.Thread(target=model.serve_forever, daemon=True).start()
    url = f"http://127.0.0.1:{model.server_port}/v1"
    if decision == "auto":
        (cfg / "settings.json").write_text(json.dumps({"permissions": {"allow": ["Write"]}}))
    (cfg / "models.json").write_text(json.dumps({"models": [{
        "id": "herdr-test", "name": "herdr-test", "apiKey": "local-fixture",
        "url": url + "/chat/completions", "supportsToolCall": True,
    }]}))
    env = dict(os.environ, PATH=str(ROOT / "bin") + os.pathsep + os.environ["PATH"],
               HC_SESSION="cb" + uuid.uuid4().hex[:9], XDG_STATE_HOME=str(base / "state"),
               XDG_CONFIG_HOME=str(base / "config"), HERDR_APP_HOME=str(app_home),
               CODEBUDDY_CONFIG_DIR=str(cfg), CODEBUDDY_BASE_URL=url, CODEBUDDY_API_KEY="local-fixture",
               CODEBUDDY_MODEL="herdr-test", CODEBUDDY_SKIP_BUILTIN_MARKETPLACE="1", NO_PROXY="127.0.0.1,localhost")
    if reporting_disabled:
        env["CBC_MODS_ALLOW_PROCESS"] = "0"
    print("Test directory", base, flush=True)

    def run(*argv, check=True):
        p = subprocess.run(argv, env=env, cwd=work, capture_output=True, encoding="utf-8", errors="replace",
                           timeout=35, check=False)
        if check and p.returncode:
            raise RuntimeError(f"{argv[:2]}: {p.stderr or p.stdout}")
        return p.stdout if p.returncode == 0 else ""

    stream = app = None
    term = "cb"
    try:
        if use_app:
            run("pwsh", "-NoProfile", "-File", str(ROOT / "register-app.ps1"), "-AppDirectory", str(app_home))
            app = subprocess.Popen(["herdr-app"], cwd=work, env=env)
            wait_for("isolated app window", lambda: run("herdr-app", "status", check=False))
            entry = json.loads((app_home / "programs.json").read_text())["programs"]["codebuddy"]
            result = json.loads(run("herdr-app", "do", "space.new", json.dumps({
                "name": "CodeBuddy test", "folder": str(work), "argv": entry["run"],
            })))
            term = result["terminal"]
        else:
            exe = str(ROOT / "bin/herdr-codebuddy.exe").replace("'", "''")
            command = f"& '{exe}' run"
            if replace_launcher:
                # The retained shell starts its next foreground invocation immediately on wrapper exit.
                command += f"\n& '{exe}' run"
            run("hc", "run", "--bg", "--name", term, "--", "powershell.exe", "-NoProfile",
                "-NoExit", "-Command", command)
        with (base / "events.jsonl").open("w", encoding="utf8") as out:
            stream = subprocess.Popen(["hc", "events", "--terminal", term, "--json"], cwd=work, env=env, stdout=out)

        def get():
            return json.loads(run("hc", "get", term, "--json"))

        def screen():
            return run("hc", "read", term, "--lines", "65")

        def ready():
            view = screen()
            if "Do you trust" in view:
                assert str(work).casefold() in view.casefold() and get()["status"] is None
                run("hc", "keys", term, "enter")
            if reporting_disabled:
                return "custom-local:herdr-test" in view and "Do you trust" not in view
            return (get()["status"] or {}).get("state") == "idle"

        wait_for("trusted idle session", ready)
        if reporting_disabled:
            run("hc", "send", term, "Create demo.txt in this test directory.")
            wait_for("fixture file confirmation", lambda: "Do you want to create demo.txt?" in screen())
            assert get()["status"] is None
            run("hc", "keys", term, "enter")
            wait_for("completed reply with reporter disabled", lambda: "Fixture complete." in screen())
            assert model.target.read_text().strip() == "fixture"
            run("hc", "send", term, "/exit")
            wait_for("return to PowerShell", lambda: "To resume this session" in screen())
            assert not get()["reported"]
            print("CodeBuddy completed the interactive task with the reporter disabled; no OSC status published.")
            return
        if replace_launcher:
            # Capture exact process objects from this test's isolated terminal; retain the
            # handles through termination so a recycled PID cannot target an unrelated process.
            shell_pid = int(get()["pid"])
            launcher_path = str(ROOT / "bin/herdr-codebuddy.exe").replace("'", "''")
            cli_path = os.path.realpath(os.environ.get("HERDR_CODEBUDDY_CLI") or shutil.which("codebuddy.exe")).replace("'", "''")
            script = """
$ErrorActionPreference = 'Stop'
function Child($parentId, $image) {
    $rows = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$parentId" | Where-Object ExecutablePath -eq $image)
    if ($rows.Count -ne 1) { throw "Expected one child with path $image, found $($rows.Count)" }
    $process = [Diagnostics.Process]::GetProcessById($rows[0].ProcessId)
    [void]$process.Handle
    if ($process.MainModule.FileName -ne $image) { throw 'Image changed' }
    return $process
}
$old = Child SHELL_ID 'LAUNCHER'
$child = Child $old.Id 'BUDDY'
$old.Kill()
$old.WaitForExit()
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 100
        $rows = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=SHELL_ID" | Where-Object ExecutablePath -eq 'LAUNCHER')
    } until ($rows.Count -eq 1 -or [DateTime]::UtcNow -gt $deadline)
    $replacement = Child SHELL_ID 'LAUNCHER'
    $freshChild = Child $replacement.Id 'BUDDY'
    if ($replacement.Id -eq $old.Id) { throw 'Expected new owner' }
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        Start-Sleep -Milliseconds 100
        $status = (hc get cb --json | ConvertFrom-Json).status.state
    } until ($status -eq 'idle' -or [DateTime]::UtcNow -gt $deadline)
    if ($status -ne 'idle') { throw 'New instance did not report idle' }
    $child.Kill()
    $child.WaitForExit()
    Start-Sleep -Milliseconds 350
    if ((hc get cb --json | ConvertFrom-Json).status.state -ne 'idle') { throw 'Old exit cleared new status' }
    $freshChild.Kill()
    $freshChild.WaitForExit()
} finally { if (!$child.HasExited) { $child.Kill() } }
""".replace("SHELL_ID", str(shell_pid)).replace("LAUNCHER", launcher_path).replace("BUDDY", cli_path)
            # Give the old instance a distinguishable status before replacement.
            run("hc", "send", term, "Create demo.txt in this test directory.")
            wait_for("old permission status", lambda: (get()["status"] or {}).get("state") == "blocked")
            run("pwsh", "-NoProfile", "-Command", script)
            wait_for("crashed replacement cleared", lambda: get()["status"] is None and get()["state"] == "live")
            print("Old launcher terminated while blocked; new idle survived old CLI exit; crashed new CLI cleared.", flush=True)
            return
        run("hc", "send", term, "Create demo.txt in this test directory.")
        if decision != "auto":
            wait_for("permission status", lambda: get()["status"] == {"app": "codebuddy", "kind": "permission", "state": "blocked"})
            wait_for("fixture file confirmation", lambda: "Do you want to create demo.txt?" in screen())
            run("hc", "keys", term, "escape" if decision == "deny" else "enter")
        wait_for("completed turn", lambda: (get()["status"] or {}).get("state") == "done")
        if decision == "deny":
            assert not model.target.exists()
        else:
            assert model.target.read_text().strip() == "fixture"
        if use_app:
            view = json.loads(run("herdr-app", "status"))
            assert view["agent"] == term and not view["errors"], view
            (base / "app-status.json").write_text(json.dumps(view), encoding="utf8")
        def exit_session():
            run("hc", "send", term, "/exit")
            wait_for("clear in retained shell", lambda: get()["status"] is None and get()["state"] == "live")
        exit_session()
        if resume:
            # Use the CLI's own session ID from the isolated transcript.
            sessions = list((cfg / "projects").rglob("*.jsonl"))
            sid, = [p.stem for p in sessions if re.fullmatch(r"[a-f0-9-]{36}", p.stem)]
            exe = str(ROOT / "bin/herdr-codebuddy.exe").replace("'", "''")
            run("hc", "send", term, f"& '{exe}' run --resume '{sid}'")
            wait_for("resumed idle", ready)
            exit_session()
            assert [p for p in (cfg / "projects").rglob("*.jsonl") if p.stem != sid] == []
        observed = []
        for line in (base / "events.jsonl").read_text(encoding="utf8").splitlines():
            e = json.loads(line).get("params", {})
            if e.get("type") == "status":
                status = e["data"]["status"]
                if status:
                    assert status["app"] == "codebuddy"
                observed.append(status["state"] if status else "clear")
        expected = ["idle", "working"]
        if decision != "auto":
            expected += ["blocked", "working"]
        expected += ["done", "clear"]
        if resume:
            expected += ["idle", "clear"]
        assert observed == expected, observed
        print(" -> ".join(observed), flush=True)
    except Exception:
        if stream:
            (base / "failed-screen.txt").write_text(run("hc", "read", term, "--lines", "45", check=False), encoding="utf8")
        raise
    finally:
        if stream and stream.poll() is None:
            stream.terminate()
            stream.wait(5)
        if app and app.poll() is None:
            # Address only the process this test started.
            app.terminate()
            app.wait(5)
        run("hc", "server", "stop", check=False)
        model.shutdown()
        model.server_close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--app", action="store_true", help="also run the installed desktop app in an isolated home")
    parser.add_argument("--decision", choices=["approve", "auto", "deny"], default="approve")
    parser.add_argument("--resume", action="store_true")
    parser.add_argument("--replace-launcher", action="store_true", help="exercise abnormal exit and terminal ownership")
    parser.add_argument("--reporting-disabled", action="store_true")
    args = parser.parse_args()
    if (args.replace_launcher or args.reporting_disabled) and (args.app or args.resume or args.decision != "approve"
                                                              or args.replace_launcher and args.reporting_disabled):
        parser.error("Failure cases run as separate Core-only scenarios")
    main(args.app, args.decision, args.resume, args.replace_launcher, args.reporting_disabled)
