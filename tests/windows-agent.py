"""Native Windows integration test. Build CredentialBroker.SmokeTests first."""
import argparse
import io
import json
import os
from pathlib import Path
import socket
import subprocess as sp
import tempfile
import threading
import time

from agent_parallel import exercise_clients

import paramiko as ssh
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

OPENSSH = Path(os.environ["SystemRoot"]) / "System32/OpenSSH"
BIN = Path(__file__).resolve().parent / "CredentialBroker.SmokeTests/bin"
PAYLOAD = bytes(range(256)) * 513


class Sftp(ssh.SFTPServer):
    def start_subsystem(self, name, transport, channel):
        super().start_subsystem(name, transport, channel)
        channel.send_exit_status(0)
        channel.close()
        transport.sock.shutdown(socket.SHUT_WR)


class PayloadHandle(ssh.SFTPHandle):
    def chattr(self, attr):
        # Windows scp sets the final file length through SSH_FXP_FSETSTAT.
        if not hasattr(self, "writefile") or attr.st_size != len(PAYLOAD):
            return ssh.SFTP_OP_UNSUPPORTED
        self.writefile.truncate(attr.st_size)
        return ssh.SFTP_OK


class Files(ssh.SFTPServerInterface):
    def __init__(self, server, payload):
        super().__init__(server)
        self.payload = payload

    def stat(self, path):
        if path != "payload" or not self.payload.exists():
            return ssh.SFTP_NO_SUCH_FILE
        attrs = ssh.SFTPAttributes()
        attrs.st_mode = 0o100644
        attrs.st_size = self.payload.stat().st_size
        return attrs

    lstat = stat

    def open(self, path, flags, attr):
        if path != "payload":
            return ssh.SFTP_PERMISSION_DENIED
        handle = PayloadHandle()
        if flags & os.O_WRONLY:
            handle.writefile = self.payload.open("wb")
        else:
            handle.readfile = self.payload.open("rb")
        return handle


class Peer(ssh.ServerInterface):
    def __init__(self, client, gate):
        self.gate = gate
        self.client = client
        self.pty = False
        self.ready = threading.Event()

    def get_allowed_auths(self, username):
        return "publickey"

    def check_auth_publickey(self, username, key):
        return ssh.AUTH_SUCCESSFUL if username == "demo" and key == self.client else ssh.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return ssh.OPEN_SUCCEEDED if kind == "session" else ssh.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, channel, *args):
        self.pty = True
        return True

    def check_channel_shell_request(self, channel):
        return self.pty and self.check_channel_exec_request(channel, b"probe-shell")

    def check_channel_exec_request(self, channel, command):
        kind = "shell" if command == b"probe-shell" else "git" if command.startswith(b"git-") else "scp"
        if not self.arrive(kind):
            return False
        self.command = command
        self.ready.set()
        return True

    def arrive(self, kind):
        (self.gate / kind).touch()
        deadline = time.monotonic() + 15
        while kind != "shell" and not (self.gate / "release").exists():
            if time.monotonic() > deadline:
                return False
            time.sleep(.01)
        return True

    def check_channel_subsystem_request(self, channel, name):
        if name != "sftp" or not self.arrive("scp"):
            return False
        ok = super().check_channel_subsystem_request(channel, name)
        self.command = b"sftp"
        self.ready.set()
        return ok


def git_session(channel, command, root, env):
    # Only the two Git services on our disposable bare repository are reachable.
    service = {b"git-upload-pack '/repo'": "upload-pack",
               b"git-receive-pack '/repo'": "receive-pack"}[command]
    with sp.Popen(["git", service, "repo"], cwd=root, env=env,
                  stdin=sp.PIPE, stdout=sp.PIPE) as git:
        def feed():
            try:
                while data := channel.recv(65536):
                    git.stdin.write(data)
                    git.stdin.flush()
            except (BrokenPipeError, EOFError):
                pass
            finally:
                git.stdin.close()

        writer = threading.Thread(target=feed, daemon=True)
        writer.start()
        try:
            while data := git.stdout.read1(65536):
                channel.sendall(data)
            return git.wait(timeout=5)
        finally:
            if git.poll() is None:
                git.kill()
            channel.shutdown_read()
            writer.join(1)


def serve(listener, host, client, root, env):
    for _ in range(9):
        conn, _ = listener.accept()
        threading.Thread(target=serve_connection, args=(conn, host, client, root, env), daemon=True).start()


def serve_connection(conn, host, client, root, env):
    payload = root / "remote.bin"
    with ssh.Transport(conn) as transport:
        transport.add_server_key(host)
        transport.set_subsystem_handler("sftp", Sftp, Files, payload)
        peer = Peer(client, root / "gate")
        transport.start_server(server=peer)
        channel = transport.accept(10)
        if not channel or not peer.ready.wait(18):
            return
        channel.settimeout(80 if peer.pty else 10)
        if peer.command == b"sftp":
            transport.join(15)
            return
        status = 0
        if peer.command == b"probe-shell" and peer.pty:
            stream = channel.makefile("rb")
            for _ in range(4):
                assert stream.readline().strip() == b"continue"
                (root / "gate/release").touch()
                channel.sendall(b"released-ok\r\n")
            assert stream.readline().strip() == b"probe"
            channel.sendall(b"interactive-ok\r\n")
        elif peer.command.startswith(b"git-"):
            status = git_session(channel, peer.command, root, env)
        elif peer.command == b"scp -t payload":
            stream = channel.makefile("rb")
            channel.sendall(b"\0")
            header = stream.readline(128).split()
            assert header[0].startswith(b"C") and int(header[1]) == len(PAYLOAD)
            channel.sendall(b"\0")
            payload.write_bytes(stream.read(len(PAYLOAD)))
            assert stream.read(1) == b"\0"
            channel.sendall(b"\0")
        elif peer.command == b"scp -f payload":
            assert channel.recv(1) == b"\0"
            channel.sendall(f"C0644 {len(PAYLOAD)} payload\n".encode())
            assert channel.recv(1) == b"\0"
            channel.sendall(payload.read_bytes() + b"\0")
            assert channel.recv(1) == b"\0"
        else:
            raise ValueError(peer.command)
        channel.send_exit_status(status)
        channel.close()
        conn.shutdown(socket.SHUT_WR)
        transport.join(3)


def exercise(root, listener, algorithm, dll):
    print("Testing", algorithm)
    host = ssh.RSAKey.generate(2048)
    if algorithm == "Ed25519":
        pem = Ed25519PrivateKey.generate().private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.OpenSSH,
            serialization.NoEncryption()).decode("ascii")
        client = ssh.Ed25519Key.from_private_key(io.StringIO(pem))
    else:
        client = ssh.RSAKey.generate(2048)
        buffer = io.StringIO()
        client.write_private_key(buffer)
        pem = buffer.getvalue()
    port = listener.getsockname()[1]
    (root / "known").write_text(f"[127.0.0.1]:{port} {host.get_name()} {host.get_base64()}\n")
    (root / "config").write_text(f"""Host fixture
    HostName 127.0.0.1
    Port {port}
    User demo
    StrictHostKeyChecking yes
    UserKnownHostsFile "{root.as_posix()}/known"
    GlobalKnownHostsFile none
    IdentityFile none
    BatchMode yes
    ForwardAgent no
    ConnectTimeout 5
""")
    env = {k: v for k, v in os.environ.items() if not k.startswith(("GIT_", "SSH_", "CB_"))}
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL="NUL", HOME=str(root),
               GIT_SSH_COMMAND=f'"{OPENSSH.as_posix()}/ssh.exe" -F "{root.as_posix()}/config"', GIT_SSH_VARIANT="ssh")

    def git(*args):
        sp.run(["git", *args], cwd=root, env=env, timeout=15, check=True)

    git("init", "-q", "-b", "main", "seed")
    (root / "seed/data.bin").write_bytes(PAYLOAD)
    git("-C", "seed", "add", "data.bin")
    git("-C", "seed", "-c", "user.name=demo", "-c", "user.email=demo@example.invalid", "commit", "-qm", "fixture")
    git("clone", "-q", "--bare", "seed", "repo")
    threading.Thread(target=serve, args=(listener, host, client, root, env.copy()), daemon=True).start()
    with sp.Popen(["dotnet", dll, "--windows-agent", host.fingerprint, str(port)],
                  stdin=sp.PIPE, stdout=sp.PIPE, text=True) as broker:
        try:
            print(json.dumps(pem), file=broker.stdin, flush=True)
            endpoint = broker.stdout.readline().strip()
            assert endpoint.startswith("\\\\.\\pipe\\"), endpoint
            env["SSH_AUTH_SOCK"] = endpoint
            exercise_clients(root, env, OPENSSH / "ssh.exe", OPENSSH / "scp.exe",
                             "config", "fixture", root / "remote.bin")
            out, _ = broker.communicate("done\n", timeout=10)
            print(out.strip())
            assert broker.returncode == 0
        finally:
            if broker.poll() is None:
                broker.kill()


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows with Python assertions enabled")
    parser = argparse.ArgumentParser()
    parser.add_argument("--configuration", default="Debug", help="Build directory under bin")
    dll = BIN / parser.parse_args().configuration / "net10.0/CredentialBroker.SmokeTests.dll"
    for algorithm in ("RSA", "Ed25519"):
        with tempfile.TemporaryDirectory(prefix="cb-agent-") as tmp, socket.create_server(("127.0.0.1", 0)) as server:
            exercise(Path(tmp), server, algorithm, dll)
