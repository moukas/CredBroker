"""Exercise the project MCP registration through Codex without starting a model turn."""
import json
import os
import shutil
import subprocess
import tempfile
import time

scratch = tempfile.TemporaryDirectory(prefix="cb-test-")
app = subprocess.Popen([shutil.which("codex"), "app-server"], stdin=subprocess.PIPE,
                       env=dict(os.environ, TMP=scratch.name, TEMP=scratch.name),
                       stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
seq = 0


def rpc(method, **params):
    global seq
    seq += 1
    print(json.dumps(dict(id=seq, method=method, params=params)), file=app.stdin, flush=True)
    for line in app.stdout:
        message = json.loads(line)
        if message.get("id") == seq:
            if "error" in message:
                raise RuntimeError(message["error"]["message"][:300])
            return message["result"]
    raise RuntimeError("Codex exited")


def call(tool, **arguments):
    result = rpc("mcpServer/tool/call", threadId=thread, server="credbroker", tool=tool,
                 arguments=arguments)
    if result.get("isError"):
        raise RuntimeError(result["content"][0]["text"][:250])
    print("OK", tool, flush=True)
    return json.loads(result["content"][0]["text"])


try:
    rpc("initialize", clientInfo=dict(name="cb_test", title="Broker test", version="1.0"),
        capabilities=dict(experimentalApi=True))
    print('{"method":"initialized"}', file=app.stdin, flush=True)
    thread = rpc("thread/start", cwd=os.getcwd(), ephemeral=True)["thread"]["id"]
    servers = rpc("mcpServerStatus/list", threadId=thread, serverName="credbroker",
                  detail="toolsAndAuthOnly")["data"]
    server, = [s for s in servers if s["name"] == "credbroker"]
    print("Discovered", len(server["tools"]), "tools", flush=True)
    catalog = call("broker_help")["credentialKinds"]
    assert {item["kind"] for item in catalog} == {
        "Token", "Password", "UsernamePassword", "ApiKey", "ConnectionString",
        "SshPrivateKey", "Pfx", "Pem", "OAuthClient", "OAuthTokens", "ServiceAccountJson",
    }
    assert all(field["environmentVariable"] for item in catalog for field in item["fields"])
    profile, = call("profiles_list")
    assert profile["id"] == "local/demo/env-check"
    session = call("session_open", project="demo", conversation_id=thread)
    sid = session["sessionId"]
    assert session["verifiedConversation"] is False
    secret = call("secret_generate", session_id=sid, run_id="codex-check", name="test")
    assert set(secret) == {"secretReference", "expiresAt"}
    access = call("access_request", session_id=sid, resource_id=profile["id"],
                  operations=["process.run"], requested_ttl_seconds=120, delivery="ProcessEnv")
    args = dict(grant_id=access["grantId"], secret_bindings={"DEMO_SECRET": secret["secretReference"]})
    execution = call("process_run", **args)
    for i in range(30):
        time.sleep(.2)
        status = call("execution_status", execution_id=execution["executionId"])
        if status["state"] == "Completed":
            break
    assert status["state"] == "Completed" and status["stdout"].strip() == "DEMO_SECRET is set"
    try:
        call("process_run", **args)
    except RuntimeError as err:
        print("Retry rejected:", str(err)[:180])
        assert "grant_consumed" in str(err)
    else:
        raise AssertionError("grant reused")
    call("session_close", session_id=sid)
    print("PASS Codex MCP demo")
finally:
    app.stdin.close()
    try:
        app.wait(timeout=5)
    except subprocess.TimeoutExpired:
        app.terminate()
        app.wait(timeout=5)
    scratch.cleanup()
