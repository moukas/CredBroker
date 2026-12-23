# SSH a omezené procesy

## Sdílený agent pro Git, SCP a terminál

Ve formuláři **Přidat přístup** vyberte **SSH · sdílený agent pro Git, SCP a terminál**. Zadejte adresu, vzdáleného uživatele a otisk hostitelského klíče SHA256 ověřený u správce. Tento typ profilu povoluje přihlášení s oprávněními vzdáleného účtu, tedy případně i shell a zápis. Pro omezení na jediný příkaz použijte níže popsaný profil `ssh.exec`. Pro sdíleného agenta není dostupné prostředí ProdAdmin.

Příklad samostatného profilu pro existující klíč v trezoru. Nahraďte ID klienta, uživatele, adresu, otisk i odkaz na klíč. V objektu `ssh` vynechte `command`.

```json
{
  "id": "build/ssh/agent",
  "displayName": "Vývojový server · sdílený agent",
  "environment": "Dev",
  "endpoint": "ssh://build.example.invalid:22",
  "credentialKind": "SshPrivateKey",
  "allowedClients": ["paired-client"],
  "approvalMode": "Identity",
  "allowedDeliveries": ["SshBroker"],
  "allowedOperations": ["ssh.agent"],
  "ssh": {
    "credentialReference": "build/dev/key",
    "user": "developer",
    "fingerprint": "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
  }
}
```

V prvním terminálu spusťte spárované CLI se standardně nastavenými `CB_CLIENT_ID` a `CB_CLIENT_TOKEN`. Z kořene sestaveného projektu lze použít

```powershell
dotnet src/CredentialBroker.Cli/bin/Debug/net10.0/CredentialBroker.Cli.dll agent build/ssh/agent Dev demo
```

Schvalte požadavek v aplikaci a ověřte identitu. Nechte první terminál otevřený. CLI vypíše na standardní výstup pouze cestu k agentovi. Druhý terminál potřebuje jen tuto cestu. Nepředávejte mu přístupové údaje MCP ani administrátorský token.

**PowerShell** — použijte systémový OpenSSH. Git pro Windows může standardně používat vlastní SSH s jiným formátem socketu.

```powershell
$env:SSH_AUTH_SOCK = Read-Host "Vložte cestu vypsanou agentem"
$env:GIT_SSH_COMMAND = 'C:/Windows/System32/OpenSSH/ssh.exe'
& "$env:WINDIR/System32/OpenSSH/ssh-add.exe" -L
```

**Linux nebo WSL** — spusťte Linuxový broker i klienty ve stejném prostředí. Cesta k rource Windows se do WSL nepřekládá.

```bash
read -r -p "Vložte cestu vypsanou agentem: " SSH_AUTH_SOCK
export SSH_AUTH_SOCK
ssh-add -L
```

**Použití** — po ověření serveru v `known_hosts` můžete například spustit

```sh
ssh developer@build.example.invalid
scp developer@build.example.invalid:report.txt .
git ls-remote ssh://developer@build.example.invalid/project.git
```

- Agent vyžaduje klienta s podporou [session-bind@openssh.com](https://raw.githubusercontent.com/openssh/openssh-portable/master/PROTOCOL.agent). Ověřuje podepsanou relaci, otisk skutečného hostitelského klíče, jméno účtu a typ požadavku. Pokud více serverů sdílí jeden hostitelský klíč, agent je podle adresy ani portu nedokáže rozlišit. Použijte samostatné hostitelské klíče.
- Přístup k socketu mají procesy stejného místního účtu. Každé spuštění agenta vyžaduje systémové ověření. Během nejvýše pěti minut může více klientů navázat spojení bez další výzvy. Klient i nadále používá svou konfiguraci SSH a může zkoušet i jiné lokální klíče. Pro ověření samotného agenta nastavte `IdentityFile none` a `BatchMode yes`.
- Agent odmítá změny klíčů, předávání agenta, obecné podpisy a podpisy commitů. Git používá agenta k přihlášení přes SSH. Každý podpis pro přihlášení má vlastní záznam v auditu.
- Ctrl+C v prvním terminálu normálně uzavře relaci. Při násilném ukončení CLI použijte odvolání v aplikaci nebo vyčkejte expirace. Odvolání zastaví nové podpisy. Již přihlášené relace včetně multiplexovaných spojení ukončete také na straně klienta nebo serveru.
- Aplikace se k agentovi připojují přímo. Pro tuto funkci není potřeba zapínat systémovou službu ssh-agent.

## Soukromý SSH agent

Ve formuláři **Přidat přístup** vyberte **SSH · pevný příkaz**. Zadejte adresu například `ssh://build.example.invalid:22`, uživatele, otisk hostitelského klíče SHA256 a konkrétní příkaz bez tajných hodnot. Otisk ověřte nezávislou cestou u správce serveru. Server musí nabízet odpovídající klíč. Pokud chybí port, použije se 22.

Každé spuštění vyžaduje ověření identity v systému. Vzdálený server interpretuje příkaz podle nastavení účtu. Použijte účet s minimálními oprávněními a pokud možno povolte příkaz také na serveru. Příkaz, uživatel a adresa jsou veřejná konfigurace. Výstup může obsahovat citlivá data, proto předem ověřte, co příkaz vrací.

Ukázka profilu v registru pro existující privátní klíč. Nahraďte vzorový otisk a ostatní hodnoty. Při převodu starého profilu odstraňte `processProfile`.

```json
{
  "id": "build/ssh/hostname",
  "displayName": "Jméno stroje",
  "environment": "Prod",
  "endpoint": "ssh://build.example.invalid:22",
  "credentialKind": "SshPrivateKey",
  "allowedClients": ["paired-client"],
  "approvalMode": "Identity",
  "allowedDeliveries": ["SshBroker"],
  "allowedOperations": ["ssh.exec"],
  "ssh": {
    "credentialReference": "build/prod/key",
    "user": "monitor",
    "fingerprint": "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
    "command": "hostname"
  }
}
```

Po `session_open` požádejte přes `access_request` o jedinou operaci `ssh.exec` s `environment` a `delivery: "SshBroker"`. Poté volejte `ssh_execute` s jediným parametrem `grant_id`. CLI podporuje stejný postup přes `exec build/ssh/hostname Prod demo`.

Broker předá klíč a případné heslo anonymní rourou vlastnímu balenému pomocnému programu `cb-ssh`. Ten používá Go x/crypto/ssh a agenta přístupného jen přes privátní spojení v paměti. Při přihlášení kontroluje klíč serveru. Po autentizaci odstraní klíč z agenta. Do prostředí cílového procesu se klíč nezapisuje. Tento režim neposkytuje sdílený SSH_AUTH_SOCK pro Git, scp ani interaktivní shell. Přeposílání agenta není povoleno.

Zpracování klíčů závisí na podpoře formátu v Go SSH. Preferujte OpenSSH. Zvláště u šifrovaného PKCS#8 může import do trezoru uspět i v případě, kdy pomocný program daný formát neumí. Operace má strop 60 sekund a výstup 16 KiB na každý proud. Zrušení ukončí lokální spojení. Odpojený vzdálený příkaz může pokračovat.

## Omezení lokálních procesů

U **Spustit konkrétní program** lze zaškrtnout omezení procesu. V JSON odpovídá položce `"isolation": "restricted"` uvnitř `processProfile`. Používejte absolutní cestu. Bez této volby se stávající profily spouštějí jako dosud. Při chybě omezeného spuštění se broker nepokusí příkaz zopakovat bez omezení.

| Systém | Chování |
| --- | --- |
| Windows | Spouštěcí proces před vytvořením cíle přejde na nízkou úroveň integrity. Nadále platí Job Object. Omezuje se zápis do běžných objektů. Čtení dat stejného účtu a síť mohou zůstat dostupné. |
| Linux | Vyžaduje funkční `/usr/bin/bwrap` s podporou uživatelských jmenných prostorů. Izolovaná síť, bez capabilities, systémové adresáře jen pro čtení, dočasné /tmp, bez připojení domovského adresáře. |
| macOS | Vyžaduje dostupný `/usr/bin/sandbox-exec`. Profil ve výchozím stavu zakazuje přístup a povoluje omezené čtení systému, spuštění procesů a zápis do /dev/null. Síť nepovoluje. |

Nejde o přepnutí na jiný účet. V režimu ProcessEnv stále důvěřujte pouze registrovanému programu. Na příkazy, které potřebují přístup k síti, preferujte vestavěný konektor.

## Souběžné použití agenta v testech

Windows a WSL sdílejí scénář `tests/agent_parallel.py`. Pro každý klíč zůstává jedna relace SSH s terminálem otevřená po čtyři kola. V každém kole server počká na přihlášení Gitu i SCP. Obě operace uvolní až příkaz zaslaný přes otevřený terminál.

| Git | Přenos souboru |
|---|---|
| clone | nahrání přes SFTP |
| ls-remote | stažení přes SFTP |
| pull | nahrání přes starší SCP |
| push | stažení přes starší SCP |

Test kontroluje odpovědi terminálu včetně závěrečného příkazu po přenosech a alespoň devět auditovaných podpisů na jedno schválení. Každý běh používá vlastní dočasný server a testovací klíče.

## Opakování testů přímo ve Windows

Z kořene projektu spusťte v PowerShellu s nainstalovaným systémovým OpenSSH, Gitem a Pythonem 3.13

```powershell
dotnet build tests/CredentialBroker.SmokeTests
py -3 -m pip install paramiko==5.0.0
py -3 tests/windows-agent.py
```

Pro RSA i Ed25519 test otevře jednu pojmenovanou rouru a přes ni ověří shell s PTY (`ssh -tt`), nahrání i stažení binárního souboru přes SFTP a starší protokol SCP (`scp -O`) a příkazy `git ls-remote`, `clone`, `pull` a `push`. Git používá systémový OpenSSH. Test porovnává bajty na obou koncích přenosu a po každé změně kontroluje ID commitu i obsah souboru. Po pushi čte data přímo ze vzdáleného repozitáře. Test kontroluje také audit podpisů, odvolání a expiraci. Server Paramiko naslouchá jen na 127.0.0.1 a přijímá pouze dočasný testovací klíč. Vstup do terminálu je skriptovaný a ověření identity simulované. Test nemění nastavení uživatelského SSH ani Gitu.

## Opakování testů ve WSL

S pomocným programem `artifacts/cb-ssh-linux` test pro Ed25519 a RSA samostatně ověří devět připojení přes jeden sdílený socket. Zahrnuje interaktivní SSH, nahrání i stažení přes SFTP a starší SCP a příkazy Git `ls-remote`, `clone`, `pull` a `push`. Kontroluje shodu binárních souborů, commitů a obsahu vzdálené větve po pushi. Bez tohoto programu se spustí pouze test izolace.

Použijte běžného uživatele Ubuntu 24.04 s .NET SDK 10, bubblewrap, Git, Pythonem 3 a klientem OpenSSH. Z kořene repozitáře spusťte `bash tests/wsl-integration.sh`. Skript zkopíruje zdroje do dočasné složky v domovském adresáři a sestaví spouštěč pro Linux. Kontroluje skrytí souborů hostitele, vlastní /tmp, síťové a připojovací jmenné prostory, chybějící oprávnění jádra a odmítnutí neznámého režimu.

Pro integrační část SSH nejdřív vytvořte Linuxovou binárku pomocí Go. Na Windows x64 se dá z kořene projektu použít tento postup v PowerShellu.

```powershell
New-Item -ItemType Directory -Force artifacts | Out-Null
Push-Location src/backup-age
$previousOS = $env:GOOS
$previousCGO = $env:CGO_ENABLED
try {
    $env:GOOS = "linux"
    $env:CGO_ENABLED = "0"
    go build -mod=readonly -trimpath -o ../../artifacts/cb-ssh-linux ./sshbroker
    if ($LASTEXITCODE) { throw "Go build failed" }
} finally {
    $env:GOOS = $previousOS
    $env:CGO_ENABLED = $previousCGO
    Pop-Location
}
wsl.exe -d Ubuntu-24.04 -- bash tests/wsl-integration.sh
```

Pokud soubor `artifacts/cb-ssh-linux` existuje, test použije právě tuto verzi. Při změnách Go kódu ho sestavte znovu. Skript rozbalí testovací OpenSSH server a jeho závislosti do dočasné složky. Chybějící balíčky stáhne přes APT. Dočasný server poslouchá jen na 127.0.0.1, používá nové testovací klíče a omezenou sadu příkazů. Test nespouští systémovou službu ani nemění soubor authorized_keys. Ověření identity simuluje testovací implementace. Klienti SSH, SCP, Git a kód brokeru pro podpisy jsou skutečné.
