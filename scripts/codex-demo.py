"""Launch a disposable Windows MCP demo. Only the local environment check is available."""
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[1]


def stage_executable(home, component):
    # Windows locks loaded assemblies. Keep the project's Release output rebuildable.
    project = "CredentialBroker." + component
    source = ROOT / "src" / project / "bin/Release/net10.0"
    target = Path(home) / component
    target.mkdir()
    for path in source.iterdir():
        if path.is_file() and path.suffix in {".exe", ".dll", ".json"}:
            shutil.copyfile(path, target / path.name)
    return target / (project + ".exe")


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
        mcp = stage_executable(home, "Mcp")
        broker = subprocess.Popen([stage_executable(home, "BrokerHost")], env=admin,
                                  stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
        try:
            client = "codex-demo"
            pair = subprocess.run([stage_executable(home, "Cli"), "client", "pair", client, "--codex-threads"], env=admin,
                                  stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                  check=True, timeout=12)
            env.update(CB_CLIENT_ID=client, CB_CLIENT_TOKEN=json.loads(pair.stdout)["clientToken"])
            # Inherit the host's stdio directly. The paired client has no admin token.
            return subprocess.call([mcp, "--codex-threads"], env=env)
        finally:
            broker.terminate()
            broker.wait(timeout=5)


if __name__ == "__main__":
    raise SystemExit(main())
