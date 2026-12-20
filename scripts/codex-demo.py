"""Launch a disposable Windows MCP demo. Only the local environment check is available."""
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[1]


def executable(component):
    project = "CredentialBroker." + component
    return ROOT / "src" / project / "bin/Release/net10.0" / (project + ".exe")


def main():
    if os.name != "nt":
        raise SystemExit("The Codex demo requires Windows and a Release build.")
    with tempfile.TemporaryDirectory(prefix="cb-codex-") as home:
        registry = Path(home) / "resources.json"
        resources = json.loads((ROOT / "config/resources.json").read_text(encoding="utf-8-sig"))
        profile, = [r for r in resources if r["id"] == "local/demo/env-check"]
        registry.write_text(json.dumps([profile]), encoding="utf-8")
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith("CB_")}
        env.update(CB_HOME=home, CB_PIPE_INSTANCE=uuid.uuid4().hex, CB_KEY_PROTECTOR="dpapi",
                   CB_RESOURCE_CONFIG=str(registry))
        admin = dict(env, CB_ADMIN_TOKEN=secrets.token_hex(32))
        broker = subprocess.Popen([executable("BrokerHost")], env=admin,
                                  stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
        try:
            client = "codex-demo"
            pair = subprocess.run([executable("Cli"), "client", "pair", client], env=admin,
                                  stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                  check=True, timeout=12)
            env.update(CB_CLIENT_ID=client, CB_CLIENT_TOKEN=json.loads(pair.stdout)["clientToken"])
            # Inherit the host's stdio directly. The paired client has no admin token.
            return subprocess.call([executable("Mcp")], env=env)
        finally:
            broker.terminate()
            broker.wait(timeout=5)


if __name__ == "__main__":
    raise SystemExit(main())
