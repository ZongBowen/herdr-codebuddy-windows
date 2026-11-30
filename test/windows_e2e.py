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
import sys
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
        if self.server.scenario == "api-error" and tools:
            self.send_error(400, "fixture API error")
            return
        if self.server.scenario == "auth-error" and tools:
            self.send_error(401, "fixture key rejected")
            return
        reason = "stop"
        delta = {"role": "assistant", "content": "Fixture complete."}
        if self.server.scenario == "elicitation" and not used and tools:
            call = {"name": next((n for n in tools if n.endswith("choose")), "mcp__fixture__choose"), "arguments": "{}"}
            delta = {"role": "assistant", "tool_calls": [
                {"index": 0, "id": "fixture_choice", "type": "function", "function": call}]}
            reason = "tool_calls"
        elif self.server.scenario == "question" and "AskUserQuestion" in tools and not used:
            call = {"name": "AskUserQuestion", "arguments": json.dumps({"questions": [{
                "header": "Choice", "question": "Choose the fixture color", "multiSelect": False,
                "options": [{"label": "Blue", "description": "First color"},
                            {"label": "Green", "description": "Second color"}],
            }]})}
            delta = {"role": "assistant", "tool_calls": [
                {"index": 0, "id": "fixture_question", "type": "function", "function": call}]}
            reason = "tool_calls"
        elif self.server.scenario == "tool-error" and "Read" in tools and not used:
            call = {"name": "Read", "arguments": json.dumps({"file_path": str(self.server.target)})}
            delta = {"role": "assistant", "tool_calls": [
                {"index": 0, "id": "missing_file", "type": "function", "function": call}]}
            reason = "tool_calls"
        elif self.server.scenario == "write" and "Write" in tools and not used:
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
        time.sleep(5 if tools and self.server.scenario == "interrupt" else 0.7)
        try:
            for data, end in [(delta, None), ({}, reason)]:
                chunk = {"id": "fixture", "model": "herdr-test", "object": "chat.completion.chunk",
                         "created": int(time.time()), "choices": [{"index": 0, "delta": data, "finish_reason": end}]}
                self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode())
            self.wfile.write(b"data: [DONE]\n\n")
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass  # CodeBuddy can cancel suggestion requests when the interactive session exits.


class TransientProbe(Exception):
    pass


def probe_status(read, last):
    try:
        row = json.loads(read())
    except (RuntimeError, ValueError, subprocess.TimeoutExpired) as error:
        raise TransientProbe(f"hc get: {error}; last JSON: {last}") from error
    last.clear()
    last.update(row)
    return row


def wait_for(description, probe, seconds=35):
    deadline = time.monotonic() + seconds
    last_failure = ""
    while time.monotonic() < deadline:
        try:
            result = probe()
        except TransientProbe as error:
            last_failure = str(error)
            result = None
        if result:
            return result
        time.sleep(0.15)
    raise RuntimeError(f"Timed out waiting for {description}. {last_failure}")


def main(use_app, decision, resume, replace_launcher, reporting_disabled, scenario="write", restart=False, template=False, remote=False):
    scratch = ROOT / ".tmp"
    scratch.mkdir(exist_ok=True)
    base = Path(tempfile.mkdtemp(prefix="e2e-", dir=scratch))
    work, cfg, app_home = base / "中文 work", base / "buddy", base / "app"
    for folder in [work, cfg, app_home]:
        folder.mkdir()
    model = ThreadingHTTPServer(("127.0.0.1", 0), Model)
    model.target = work / "demo.txt"
    model.scenario = scenario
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
    if scenario == "login":
        # Exercise the CLI's sign-in screen without using an account or a real model.
        for key in ("CODEBUDDY_API_KEY", "CODEBUDDY_MODEL", "CODEBUDDY_AUTH_TOKEN", "CODEBUDDY_ACCESS_TOKEN"):
            env.pop(key, None)
        (cfg / "models.json").unlink()
    print("Test directory", base, flush=True)

    def run(*argv, check=True):
        p = subprocess.run(argv, env=env, cwd=work, capture_output=True, encoding="utf-8", errors="replace",
                           timeout=35, check=False)
        if check and p.returncode:
            raise RuntimeError(f"{argv[:2]}: {p.stderr or p.stdout}")
        return p.stdout if p.returncode == 0 else ""

    stream = app = template_process = None
    task = "Create demo.txt in this test directory."
    last_get = {}
    term = "cb"
    peer = None
    try:
        if scenario == "elicitation":
            env["ENABLE_TOOL_SEARCH"] = "false"
            run("codebuddy.exe", "mcp", "add", "-s", "user", "fixture", "--", sys.executable,
                str(ROOT / "test/elicitation_fixture.py"))
            (cfg / "settings.json").write_text(json.dumps({"permissions": {"allow": ["mcp__fixture__choose"]}}))
        if use_app:
            app_space = {"name": "CodeBuddy test", "folder": str(work)}
            if remote:
                # The two real Core servers communicate over the --via stdio transport.
                # Both endpoints live on this machine and use private session names.
                peer = dict(env, HC_SESSION="cb" + uuid.uuid4().hex[:9],
                            XDG_STATE_HOME=str(base / "peer-state"), XDG_CONFIG_HOME=str(base / "peer-config"))
                relay = base / "connect.py"
                relay.write_text("import os, subprocess\n"
                                 + "os.environ.update(" + repr({k: peer[k] for k in
                                     ("HC_SESSION", "XDG_STATE_HOME", "XDG_CONFIG_HOME")}) + ")\n"
                                 + 'raise SystemExit(subprocess.call(["hc", "connect"]))\n', encoding="utf8")
                via = subprocess.list2cmdline([sys.executable, str(relay)])
                run("hc", "machine", "add", "--name", "peer", "--via", via)
                app_space["machine"] = "peer"
            run("pwsh", "-NoProfile", "-File", str(ROOT / "install.ps1"), "-InstallDirectory",
                str(base / ("installed" if remote else "已安装 adapter")), "-AppDirectory", str(app_home), "-NoPath")
            app = subprocess.Popen(["herdr-app"], cwd=work, env=env)
            wait_for("isolated app window", lambda: run("herdr-app", "status", check=False))
            entry = json.loads((app_home / "programs.json").read_text(encoding="utf8"))["programs"]["codebuddy"]
            result = json.loads(run("herdr-app", "do", "space.new", json.dumps({
                **app_space, "argv": entry["run"], "task": task,
            })))
            term = result["terminal"]
            if remote:
                assert term.startswith("peer/"), result
        elif template:
            # Core 0.1.22 executes a template's command using sh -c on Windows.
            git_sh = Path(shutil.which("git.exe")).parents[1] / "bin/sh.exe"
            env["PATH"] += os.pathsep + str(git_sh.parent)
            templates = base / "config/herdr-core/templates"
            templates.mkdir(parents=True)
            exe = (ROOT / "bin/herdr-codebuddy.exe").as_posix().replace("'", "'\"'\"'")
            (templates / "buddy-fixture.md").write_text(f"---\ncommand: exec '{exe}' run\n---\n", encoding="utf8")
            # The Windows holder refreshes PATH from the registry. Use the same
            # terminal.run method as hc run with a per-terminal PATH override.
            template_process = subprocess.Popen(["hc", "connect"], cwd=work, env=env, stdin=subprocess.PIPE,
                                                stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            request = {"jsonrpc": "2.0", "id": 1, "method": "terminal.run", "params": {
                "argv": ["buddy-fixture", task], "name": term, "cwd": str(work), "env": {"PATH": env["PATH"]}}}
            template_process.stdin.write((json.dumps(request) + "\n").encode())
            template_process.stdin.flush()
            def template_terminal():
                if template_process.poll():
                    raise RuntimeError(template_process.stderr.read().decode("utf8", "replace"))
                return run("hc", "get", term, "--json", check=False)
            wait_for("template terminal", template_terminal)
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
            return probe_status(lambda: run("hc", "get", term, "--json"), last_get)

        def screen():
            return run("hc", "read", term, "--lines", "65")

        def ready():
            view = screen()
            if "Do you trust" in view:
                assert str(work).casefold() in view.casefold() and get()["status"] is None
                run("hc", "keys", term, "enter")
            if reporting_disabled:
                return "custom-local:herdr-test" in view and "Do you trust" not in view
            if (use_app or template) and not resume_phase and (get()["status"] or {}).get("app") == "codebuddy":
                return True
            return (get()["status"] or {}).get("state") == "idle"

        resume_phase = False
        wait_for("trusted idle session", ready)
        if scenario == "login":
            run("hc", "send", term, "/login")
            wait_for("login choices", lambda: re.search(r"sign.in method|login method|select.*account|scan.*QR|登录方式|选择.*账号|WeChat|Tencent Cloud", screen(), re.IGNORECASE))
            state = get()["status"]
            print("CLI login choices visible; observed Core state:", state, flush=True)
            run("hc", "keys", term, "escape")
            run("hc", "send", term, "/exit")
            wait_for("exit after cancelling sign-in", lambda: get()["status"] is None)
            return
        if reporting_disabled:
            run("hc", "send", term, "Create demo.txt in this test directory.")
            wait_for("fixture file confirmation", lambda: "Do you want to create demo.txt?" in screen())
            assert get()["status"] is None
            time.sleep(0.35)  # the CLI arms its confirmation keys after the first paint
            run("hc", "keys", term, "enter")
            wait_for("completed reply with reporter disabled", lambda: "Fixture complete." in screen())
            assert model.target.read_text().strip() == "fixture"
            run("hc", "send", term, "/exit")
            wait_for("return to PowerShell", lambda: "To resume this session" in screen())
            assert not get()["reported"]
            result = subprocess.run([ROOT / "bin/herdr-codebuddy.exe", "doctor", "--json"], env=env,
                                    cwd=work, capture_output=True, timeout=10)
            observed = json.loads(result.stdout)["observed"]
            assert result.returncode == 1 and observed["mod_status"] == "loaded_no_delivery", observed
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
        if scenario != "write":
            run("hc", "send", term, "Exercise the interactive fixture.")
            if scenario == "interrupt":
                wait_for("working", lambda: (get()["status"] or {}).get("state") == "working")
                run("hc", "keys", term, "escape")
            elif scenario in ("question", "elicitation"):
                refusal = work / "elicitation-error.txt"
                wait_for("question or MCP capability result", lambda: refusal.exists() or get()["status"] ==
                         {"app": "codebuddy", "state": "blocked", "kind": "question"})
                if refusal.exists():
                    assert scenario == "elicitation" and "-32601" in refusal.read_text()
                    print("CLI declined MCP elicitation/create (-32601); no form opened.")
                else:
                    wait_for("question dialog", lambda: "fixture color" in screen())
                    time.sleep(0.35)
                    run("hc", "keys", term, "enter")
                    if scenario == "question":
                        wait_for("answer review", lambda: "Ready to submit your answers?" in screen())
                        run("hc", "keys", term, "enter")
            expected = {"api-error": "error", "auth-error": "error", "interrupt": "idle"}.get(scenario, "done")
            wait_for(expected, lambda: (get()["status"] or {}).get("state") == expected)
            if scenario == "compact-clear":
                run("hc", "send", term, "/compact")
                wait_for("compression", lambda: "compacted" in screen().lower(), seconds=55)
                run("hc", "send", term, "/clear")
                wait_for("cleared idle session", lambda: (get()["status"] or {}).get("state") == "idle")
            run("hc", "send", term, "/exit")
            wait_for("clear", lambda: get()["status"] is None)
            print(f"{scenario}: {expected}, then clear")
            return
        if not use_app and not template:
            sent = json.loads(run("hc", "send", "--wait", "--json", term, task))
            assert sent["wait"]["status"] == ("done" if decision == "auto" else "blocked"), sent
        if template_process:
            reply = json.loads(template_process.stdout.readline())
            assert reply["result"]["first_message"]["sent"], reply
            assert get()["argv"][-1].endswith(" run"), get()["argv"]
        if decision != "auto":
            wait_for("permission status", lambda: get()["status"] == {"app": "codebuddy", "kind": "permission", "state": "blocked"})
            wait_for("fixture file confirmation", lambda: "Do you want to create demo.txt?" in screen())
            if restart:
                run("hc", "server", "restart")
                wait_for("reattached blocked turn", lambda: (get()["status"] or {}).get("kind") == "permission")
                assert json.loads(run("hc", "wait", term, "--json"))["status"] == "blocked"
            if use_app:
                if remote:
                    run("herdr-app", "do", "mod.open", json.dumps({"name": "new-menu"}))
                    def menu_ready():
                        file = app_home / "shared.json"
                        data = json.loads(file.read_text(encoding="utf8")) if file.exists() else {}
                        offers = data.get("new-menu.agents", {}).get("peer", [])
                        return {"codebuddy", "codebuddy-resume"} <= {a["key"] for a in offers if a["installed"]}
                    wait_for("remote menu offers both installed programs", menu_ready)
                    run("herdr-app", "do", "mod.open", json.dumps({"name": "new-menu"}))
                bg = json.loads(run("herdr-app", "do", "tab.new", json.dumps({"folder": str(work)})))
                assert json.loads(run("herdr-app", "status"))["tab"] == bg["tab"]
                assert get()["status"]["kind"] == "permission"
                run("herdr-app", "do", "tab.select", json.dumps({"id": result["tab"]}))
                # Close only this client's scratch window. The holder keeps the pending CLI.
                app.terminate()
                app.wait(8)
                app = subprocess.Popen(["herdr-app"], cwd=work, env=env)
                wait_for("reopened app", lambda: term in run("herdr-app", "status", check=False))
                assert get()["status"]["kind"] == "permission"
            time.sleep(0.25)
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
            log = (base / "events.jsonl").read_text(encoding="utf8").splitlines()
            commands = [json.loads(line)["params"]["data"]["argv"] for line in log if '"type":"foreground"' in line]
            assert not any(task in argv for argv in commands if Path(argv[0]).name.lower() == "herdr-codebuddy.exe")
        def exit_session():
            run("hc", "send", term, "/exit")
            if template:
                wait_for("template exited", lambda: get()["state"] != "live")
            else:
                wait_for("clear in retained shell", lambda: get()["status"] is None and get()["state"] == "live")
        exit_session()
        if resume:
            resume_phase = True
            # Use the CLI's own session ID from the isolated transcript.
            sessions = list((cfg / "projects").rglob("*.jsonl"))
            sid, = [p.stem for p in sessions if re.fullmatch(r"[a-f0-9-]{36}", p.stem)]
            if use_app:
                resume_run = json.loads((app_home / "programs.json").read_text(encoding="utf8"))["programs"]["codebuddy-resume"]["run"]
                result = json.loads(run("herdr-app", "do", "tab.new", json.dumps({"folder": str(base), "argv": resume_run})))
                term = result["terminal"]
                wait_for("known session in menu", lambda: sid in screen() and "Resume session number" in screen())
                run("hc", "send", term, "1")
            else:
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
        if resume and not use_app:
            expected += ["idle", "clear"]
        if not restart:  # the Core restart closes the original events stream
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
        if peer:
            subprocess.run(["hc", "server", "stop"], env=peer, capture_output=True, timeout=15)
        if template_process and template_process.poll() is None:
            template_process.terminate()
            template_process.wait(5)
        model.shutdown()
        model.server_close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--app", action="store_true", help="also run the installed desktop app in an isolated home")
    parser.add_argument("--decision", choices=["approve", "auto", "deny"], default="approve")
    parser.add_argument("--resume", action="store_true")
    parser.add_argument("--replace-launcher", action="store_true", help="exercise abnormal exit and terminal ownership")
    parser.add_argument("--reporting-disabled", action="store_true")
    parser.add_argument("--scenario", choices=["write", "question", "elicitation", "api-error", "auth-error", "login", "tool-error", "interrupt", "compact-clear"], default="write")
    parser.add_argument("--restart", action="store_true")
    parser.add_argument("--template", action="store_true")
    parser.add_argument("--remote", action="store_true", help="open a space on a second isolated Windows Core")
    args = parser.parse_args()
    if (args.replace_launcher or args.reporting_disabled) and (args.app or args.resume or args.decision != "approve"
                                                              or args.replace_launcher and args.reporting_disabled):
        parser.error("Failure cases run as separate Core-only scenarios")
    main(args.app or args.remote, args.decision, args.resume, args.replace_launcher, args.reporting_disabled, args.scenario, args.restart, args.template, args.remote)
