#!/usr/bin/env bash
# Run as the normal WSL user. Leave Windows bin/obj and the real broker untouched.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d "$HOME/.cb-wsl-XXXXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
cp Directory.Build.props global.json "$work"
mkdir "$work/src"
for name in Core Infrastructure Contracts ProcessShim; do
  (cd src && tar --exclude=bin --exclude=obj -cf - "CredentialBroker.$name") | (cd "$work/src" && tar xf -)
done
cp tests/CredentialBroker.SmokeTests/{IsolationChecks,AgentChecks,Fakes}.cs "$work"
if [[ -f artifacts/cb-ssh-linux ]]; then
  cp tests/agent-loopback.sh tests/agent_parallel.py artifacts/cb-ssh-linux "$work"
  if [[ -f artifacts/agent-sftp.deb ]]; then
    dpkg-deb -x artifacts/agent-sftp.deb "$work"
  else
    (cd "$work"; apt-get download openssh-sftp-server; dpkg-deb -x openssh-sftp-server_*.deb .)
  fi
  if ! ldconfig -p | grep 'libwrap.so.0' >/dev/null; then
    (cd "$work"; apt-get download libwrap0; dpkg-deb -x libwrap0_*.deb .)
  fi
  if [[ -f artifacts/agent-sshd.deb ]]; then
    dpkg-deb -x artifacts/agent-sshd.deb "$work"
  else
    (cd "$work"; apt-get download openssh-server; dpkg-deb -x openssh-server_*.deb .)
  fi
fi
cd "$work"
cat > Probe.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs;IsolationChecks.cs;AgentChecks.cs;Fakes.cs" />
    <ProjectReference Include="src/CredentialBroker.Infrastructure/CredentialBroker.Infrastructure.csproj" />
  </ItemGroup>
</Project>
EOF
cat > Program.cs <<'EOF'
using CredentialBroker.SmokeTests;
using System.Diagnostics;
await IsolationChecks.Isolation();
Console.WriteLine("PASS Linux restricted process: private tmp, no host marker, home or Windows mount, new network/mount namespaces, loopback only, no capabilities, fail closed.");
if (OperatingSystem.IsLinux() && File.Exists("cb-ssh-linux"))
{
    var helper = Path.Combine(AppContext.BaseDirectory, "cb-ssh");
    File.Copy("cb-ssh-linux", helper);
    File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    foreach (var algorithm in new[] { "ed25519", "rsa" })
    {
        Console.WriteLine($"Testing {algorithm}");
        var file = Path.Combine(algorithm, "client");
        var key = File.ReadAllText(file);
        File.Delete(file);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await AgentChecks.Exercise(key, File.ReadAllText("fingerprint").Trim(), Environment.UserName, async endpoint => {
            var info = new ProcessStartInfo("/bin/bash",$"../agent-loopback.sh {port}") { UseShellExecute=false, WorkingDirectory=algorithm };
            info.Environment["SSH_AUTH_SOCK"] = endpoint;
            using var proc = Process.Start(info)!;
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0) throw new Exception($"OpenSSH clients failed ({proc.ExitCode})");
        }, port, minimumSignatures: 9);
        Console.WriteLine("PASS signature audit and socket teardown");
    }
}
EOF
if [[ -f cb-ssh-linux ]]; then
  ssh-keygen -q -t ed25519 -N "" -f host
  ssh-keygen -lf host.pub | cut -d " " -f2 > fingerprint
  for algorithm in ed25519 rsa; do
    mkdir "$algorithm"
    (cd "$algorithm"; ln -s ../usr ../lib ../host ../host.pub .; ssh-keygen -q -t "$algorithm" -N "" -f client)
  done
fi
export CB_REQUIRE_BWRAP=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet run --project Probe.csproj
