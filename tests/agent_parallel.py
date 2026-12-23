"""Shared clients for the disposable Windows and WSL SSH fixtures."""
from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import subprocess as sp
import time


def exercise_clients(root, env, ssh, scp, config, host, remote):
    if not __debug__:
        raise RuntimeError("Run with assertions enabled")
    gate = root / "gate"
    gate.mkdir()
    url = f"ssh://{host}/repo"

    def run(*cmd):
        return sp.run(cmd, cwd=root, env=env, input=b"", stdout=sp.PIPE,
                      timeout=25, check=True).stdout

    def head(repo):
        return run("git", "-C", repo, "rev-parse", "HEAD").strip()

    def commit(repo, suffix):
        with (root / repo / "data.bin").open("ab") as stream:
            stream.write(suffix)
        run("git", "-C", repo, "-c", "user.name=demo", "-c", "user.email=demo@example.invalid",
            "commit", "-qam", "fixture")

    def verify_checkout():
        assert head("work") == head("seed")
        assert (root / "work/data.bin").read_bytes() == (root / "seed/data.bin").read_bytes()

    def pair(git, transfer):
        # The servers block both authenticated commands until the test observes
        # all three sessions. No timing assumption about transfer duration.
        git_job = pool.submit(run, "git", *git)
        copy_job = pool.submit(run, scp, "-F", config, *transfer)
        deadline = time.monotonic() + 12
        while not all((gate / name).exists() for name in ("shell", "git", "scp")):
            for job in (git_job, copy_job):
                if job.done():
                    job.result()
                    raise RuntimeError("Command finished before concurrent sessions were ready")
            if shell.poll() is not None or time.monotonic() > deadline:
                raise RuntimeError(f"Missing concurrent sessions, observed {list(gate.iterdir())}")
            time.sleep(.02)
        assert shell.poll() is None
        # Only the live PTY can release the two waiting server commands.
        shell.stdin.write(b"continue\n")
        shell.stdin.flush()
        result = git_job.result()
        copy_job.result()
        assert shell.poll() is None
        for marker in ("release", "git", "scp"):
            (gate / marker).unlink()
        return result

    with sp.Popen([ssh, "-tt", "-F", config, host], cwd=root, env=env,
                  stdin=sp.PIPE, stdout=sp.PIPE) as shell, ThreadPoolExecutor(2) as pool:
        try:
            for legacy in (False, True):
                flags = ["-O"] if legacy else []
                protocol = "legacy" if legacy else "SFTP"
                content = os.urandom(131328)
                (root / "source.bin").write_bytes(content)
                if legacy:
                    commit("seed", b"remote")
                    run("git", "-C", "seed", "push", "-q", "../repo", "main")
                    fetch = ["-C", "work", "pull", "-q", "--ff-only"]
                else:
                    fetch = ["clone", "-q", url, "work"]
                pair(fetch, [*flags, "source.bin", f"{host}:payload"])
                verify_checkout()
                assert remote.read_bytes() == content
                print("PASS PTY + Git", "pull" if legacy else "clone", "+", protocol, "upload")

                if legacy:
                    commit("work", b"local")
                    query = ["-C", "work", "push", "-q", "origin", "main"]
                else:
                    query = ["ls-remote", url, "HEAD"]
                refs = pair(query, [*flags, f"{host}:payload", protocol])
                assert (root / protocol).read_bytes() == content
                if legacy:
                    assert head("repo") == head("work")
                    assert run("git", "-C", "repo", "show", "HEAD:data.bin") == (root / "work/data.bin").read_bytes()
                else:
                    assert refs.split() == [head("seed"), b"HEAD"]
                print("PASS PTY + Git", "push" if legacy else "ls-remote", "+", protocol, "download")
            output, _ = shell.communicate(b"probe\n", timeout=10)
            assert shell.returncode == 0 and output.count(b"released-ok") == 4 and b"interactive-ok" in output
            print("PASS interactive SSH still responsive after four concurrent rounds")
        finally:
            if shell.poll() is None:
                shell.kill()


if __name__ == "__main__":
    exercise_clients(Path.cwd(), os.environ.copy(), "ssh", "scp", "client.conf",
                     "test-server", Path("remote/payload"))
