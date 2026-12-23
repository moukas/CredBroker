#!/usr/bin/env bash
# Called only from the disposable directory created by wsl-integration.sh.
set -euo pipefail
test -n "$SSH_AUTH_SOCK" && test -S "$SSH_AUTH_SOCK"
test "$(stat -c %a "$SSH_AUTH_SOCK")" = 600
test "$(stat -c %a "$(dirname "$SSH_AUTH_SOCK")")" = 700
ssh-add -L | cut -d ' ' -f1,2 | cmp - <(cut -d ' ' -f1,2 client.pub)
port=$1
user=$(id -un)
root=$PWD
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_SSH_COMMAND="ssh -F '$root/client.conf'"
export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
mkdir remote
git init -q -b main seed
head -c 131328 /dev/urandom > seed/data.bin
git -C seed add data.bin
git -C seed commit -qm fixture
git clone -q --bare seed repo
cat > forced <<'EOF'
#!/bin/bash
set -e
cd "$(dirname "$0")"
case "$SSH_ORIGINAL_COMMAND" in
  "") touch gate/shell ;;
  git-*) touch gate/git ;;
  *) touch gate/scp ;;
esac
if [[ -n "$SSH_ORIGINAL_COMMAND" ]]; then
  for i in {1..750}; do [[ -f gate/release ]] && break; sleep .02; done
  test -f gate/release
fi
case "$SSH_ORIGINAL_COMMAND" in
  "git-upload-pack '/repo'") exec /usr/bin/git-upload-pack ./repo ;;
  "git-receive-pack '/repo'") exec /usr/bin/git-receive-pack ./repo ;;
  "$PWD/usr/lib/openssh/sftp-server"*) exec ./usr/lib/openssh/sftp-server -e -d "$PWD/remote" ;;
  "scp -f payload") cd remote; exec /usr/bin/scp -f payload ;;
  "scp -t payload") cd remote; exec /usr/bin/scp -t payload ;;
  "")
    for i in {1..4}; do
      read -r line
      test "$line" = "continue"
      touch gate/release
      echo "released-ok"
    done
    read -r line
    test "$line" = "probe"
    echo "interactive-ok" ;;
  *) printf 'Unexpected command: %q\n' "$SSH_ORIGINAL_COMMAND" >&2; exit 92 ;;
esac
EOF
chmod 700 forced
cat > server.conf <<EOF
ListenAddress 127.0.0.1
Port $port
HostKey $root/host
PidFile $root/sshd.pid
AuthorizedKeysFile $root/client.pub
AllowUsers $user
AuthenticationMethods publickey
PasswordAuthentication no
KbdInteractiveAuthentication no
UsePAM no
DisableForwarding yes
PermitUserRC no
ForceCommand $root/forced
Subsystem sftp $root/usr/lib/openssh/sftp-server
LogLevel ERROR
EOF
cat > client.conf <<EOF
Host test-server
 HostName 127.0.0.1
 User $user
 Port $port
 StrictHostKeyChecking yes
 UserKnownHostsFile $root/known
 GlobalKnownHostsFile /dev/null
 IdentityFile none
 ForwardAgent no
 BatchMode yes
 ConnectTimeout 4
EOF
echo "[127.0.0.1]:$port $(cat host.pub)" > known
LD_LIBRARY_PATH="$root/usr/lib/x86_64-linux-gnu:$root/lib/x86_64-linux-gnu" "$root/usr/sbin/sshd" -D -e -f "$root/server.conf" &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" || true' EXIT
for i in {1..50}; do test ! -f sshd.pid || break; sleep .05; done
kill -0 "$pid"
python3 ../agent_parallel.py
