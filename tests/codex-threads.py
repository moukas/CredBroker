"""Two real Codex threads, one disposable Windows broker. No model or user vault."""
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import time
import uuid
from contextlib import ExitStack, contextmanager

ROOT = Path(__file__).resolve().parents[1]


def exe(component):
    project = "CredentialBroker." + component
    return str(ROOT / "src" / project / "bin/Release/net10.0" / (project + ".exe"))


class Codex:
    def __init__(self, process):
        self.app = process
        self.seq = 0

    def send(self, **message):
        print(json.dumps(message), file=self.app.stdin, flush=True)

    def batch(self, *calls):
        # Write every request before reading any reply. Replies can be out of order.
        ids = []
        for method, params in calls:
            self.seq += 1
            self.send(id=self.seq, method=method, params=params)
            ids.append(self.seq)
        results = {}
        for line in self.app.stdout:
            m = json.loads(line)
            if m.get("id") in ids:
                results[m["id"]] = m
                if len(results) == len(ids):
                    return [results[i] for i in ids]
        raise RuntimeError("Codex exited")

    def rpc(self, method, **params):
        reply, = self.batch((method, params))
        if "error" in reply:
            raise RuntimeError(reply["error"]["message"][:200])
        return reply["result"]

    def tools(self, threads, name, args, denied=None):
        replies = self.batch(*[("mcpServer/tool/call", dict(
            threadId=t, server="cbtest", tool=name, arguments=a))
            for t, a in zip(threads, args, strict=True)])
        values = []
        for reply in replies:
            result = reply.get("result", {})
            message = (reply["error"]["message"] if "error" in reply
                       else result["content"][0]["text"])
            failed = "error" in reply or result.get("isError")
            if denied:
                assert failed and denied in message, (name, denied, "unexpected result")
            elif failed:
                raise RuntimeError(name + " failed: " + message[:160])
            else:
                values.append(json.loads(message))
        return values


def exercise(app, cli, home):
    app.rpc("initialize", clientInfo=dict(name="cb_test", title="Broker test", version="1.0"),
            capabilities=dict(experimentalApi=True))
    app.send(method="initialized")
    threads = [app.rpc("thread/start", cwd=home, ephemeral=False)["thread"]["id"] for _ in range(2)]
    assert threads[0] != threads[1]
    sessions = app.tools(threads, "session_open", [{"project": "demo"}] * 2)
    assert all(s["verifiedConversation"] for s in sessions)
    ids = [s["sessionId"] for s in sessions]
    assert ids[0] != ids[1]
    app.tools(threads, "session_open", [dict(project="demo", conversation_id=t) for t in threads[::-1]],
              "conversation_mismatch")
    requests = [dict(session_id=s, resource_id="local/demo/env-check", operations=["process.run"],
                     delivery="ProcessEnv", requested_ttl_seconds=300, reusable=True,
                     idempotency_key="same-key") for s in ids]
    app.tools(threads, "access_request", requests[::-1], "principal_mismatch")
    pending = app.tools(threads, "access_request", requests)
    assert all(p["state"] == "Pending" for p in pending)
    reqs = [p["requestId"] for p in pending]
    queue = {p["requestId"]: p for p in cli("pending")}
    assert len(queue) == 2
    for rid, thread in zip(reqs, threads):
        assert queue[rid]["conversationId"] == thread and queue[rid]["verifiedConversation"]
    print("PASS concurrent Codex thread IDs match broker queue, spoofed labels denied")
    grants = [cli("approve", r, "240", "--reusable") for r in reqs]
    assert all(g["isConsent"] for g in grants)
    consents = [g["id"] for g in grants]
    assert consents[0] != consents[1]
    for keys in [reqs, consents]:
        app.tools(threads, "access_status", [dict(id=k) for k in keys[::-1]], "principal_mismatch")
    app.tools(threads, "access_release", [dict(consent_id=k) for k in consents[::-1]], "principal_mismatch")
    app.tools(threads, "session_close", [dict(session_id=s) for s in ids[::-1]], "principal_mismatch")
    inventory = app.tools(threads, "access_list", [{}, {}])
    for i, own in enumerate(inventory):
        assert consents[i] in json.dumps(own)
        assert all(other[1-i] not in json.dumps(own) for other in (ids, reqs, consents))
    generated = app.tools(threads, "secret_generate", [
        dict(session_id=s, run_id="run-" + str(i), name="fixture") for i, s in enumerate(ids)])
    runs = [dict(consent_id=c, execution_key="same-exec",
                 secret_bindings={"DEMO_SECRET": secret["secretReference"]})
            for c, secret in zip(consents, generated)]
    app.tools(threads, "process_run", runs[::-1], "principal_mismatch")
    # Even knowing another chat's generated reference must not let us inject
    # it into an otherwise authorized process.
    crossed = [dict(r, execution_key="cross", secret_bindings=other["secret_bindings"])
               for r, other in zip(runs, runs[::-1])]
    blocked = app.tools(threads, "process_run", crossed)
    for _ in range(50):
        rejected = app.tools(threads, "execution_status", [dict(execution_id=e["executionId"]) for e in blocked])
        if all(s["state"] == "Failed" for s in rejected):
            break
        time.sleep(.1)
    assert all(s["state"] == "Failed" and not s.get("stdout") for s in rejected)
    print("PASS cross-session generated references rejected")
    launched = app.tools(threads, "process_run", runs)
    executions = [dict(execution_id=e["executionId"]) for e in launched]
    assert executions[0] != executions[1]
    app.tools(threads, "execution_status", executions[::-1], "principal_mismatch")
    for _ in range(50):
        states = app.tools(threads, "execution_status", executions)
        if all(s["state"] == "Completed" for s in states):
            break
        time.sleep(.1)
    assert all(s["state"] == "Completed" and s["stdout"].strip() == "DEMO_SECRET is set" for s in states)
    app.tools(threads, "process_run", runs[::-1], "principal_mismatch")
    print("PASS both directions: session, consent, request, inventory, release, execution and replay isolation")
    # Make the parent forkable inside the disposable CODEX_HOME, without a model turn.
    app.rpc("thread/inject_items", threadId=threads[0], items=[dict(
        type="message", role="user", content=[dict(type="input_text", text="Offline fork fixture")])])
    for attempt in range(20):
        try:
            child = app.rpc("thread/fork", threadId=threads[0], ephemeral=True, excludeTurns=True)["thread"]
            break
        except RuntimeError as err:
            if "no rollout" not in str(err) or attempt == 19:
                raise
            time.sleep(.1)
    assert child["id"] not in threads and child["forkedFromId"] == threads[0]
    fork = [child["id"]]
    app.tools(fork, "process_run", runs[:1], "principal_mismatch")
    app.tools(fork, "access_status", [dict(id=consents[0])], "principal_mismatch")
    app.tools(fork, "session_open", [dict(project="demo", conversation_id=threads[0])], "conversation_mismatch")
    print("PASS a real fork copies history without inheriting parent authority")
    app.tools(threads[:1], "access_release", [dict(consent_id=consents[0])])
    again = [dict(r, execution_key="after-revoke") for r in runs]
    app.tools(threads[:1], "process_run", again[:1], "grant_inactive")
    app.tools(threads[1:], "process_run", again[1:])
    app.tools(threads, "session_close", [dict(session_id=s) for s in ids])
    print("PASS revoking A leaves B authorized")


@contextmanager
def temporary_home():
    # Codex may still have short-lived helper processes closing files on Windows.
    directory = tempfile.TemporaryDirectory(prefix="cb-threads-")
    try:
        yield directory.name
    finally:
        for attempt in range(60):
            try:
                directory.cleanup()
                break
            except OSError:
                if attempt == 59:
                    raise
                time.sleep(.25)


def main():
    if os.name != "nt" or not __debug__:
        raise RuntimeError("Run on Windows with Python assertions enabled")
    with temporary_home() as home, ExitStack() as stack:
        profile, = [p for p in json.loads((ROOT / "config/resources.json").read_text("utf-8-sig"))
                    if p["id"] == "local/demo/env-check"]
        profile["approvalMode"] = "Manual"
        registry = Path(home) / "resources.json"
        registry.write_text(json.dumps([profile]), encoding="utf-8")
        base = {k: v for k, v in os.environ.items() if not k.upper().startswith(("CB_", "CODEX_"))}
        base.update(CB_HOME=home, CB_PIPE_INSTANCE=uuid.uuid4().hex)
        admin = dict(base, CB_ADMIN_TOKEN=secrets.token_hex(32), CB_KEY_PROTECTOR="dpapi",
                     CB_RESOURCE_CONFIG=str(registry))
        broker = subprocess.Popen([exe("BrokerHost")], env=admin, stdout=subprocess.DEVNULL,
                                  stdin=subprocess.DEVNULL)
        stack.callback(broker.wait, timeout=10)
        stack.callback(broker.terminate)

        def cli(*args):
            return json.loads(subprocess.check_output([exe("Cli"), *args], env=admin, timeout=15))

        pair = cli("client", "pair", "cb-codex", "--codex-threads")
        config = Path(home) / "codex"
        config.mkdir()
        (config / "config.toml").write_text(
            "[features]\nplugins = false\n[mcp_servers.cbtest]\ncommand = " + json.dumps(exe("Mcp")) +
            '\nargs = ["--codex-threads"]\nenv_vars = ["CB_CLIENT_ID","CB_CLIENT_TOKEN","CB_HOME","CB_PIPE_INSTANCE"]\n',
            encoding="utf-8")
        env = dict(base, CODEX_HOME=str(config), CB_CLIENT_ID="cb-codex", CB_CLIENT_TOKEN=pair["clientToken"])
        app = subprocess.Popen([shutil.which("codex"), "app-server"], cwd=home, env=env,
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                               text=True, encoding="utf-8")
        try:
            exercise(Codex(app), cli, home)
        finally:
            app.stdin.close()
            try:
                app.wait(timeout=10)
            except subprocess.TimeoutExpired:
                app.kill()
                app.wait()


if __name__ == "__main__":
    main()
