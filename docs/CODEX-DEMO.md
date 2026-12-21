# Projektové MCP demo v Codexu pro Windows

Z kořene důvěryhodného projektu spusťte `./scripts/build.ps1`. Demo si při startu zkopíruje sestavené programy do dočasné složky, aby Windows nezamykaly soubory dalšího sestavení. Po novém sestavení znovu spusťte MCP, aby načetl změny. Do místního souboru `.codex/config.toml` přidejte následující sekci a upravte obě cesty podle instalace Pythonu 3 a projektu.

```toml
[mcp_servers.credbroker]
command = 'python.exe'
args = ['-I', 'C:\path\to\CredBroker\scripts\codex-demo.py']
startup_timeout_sec = 20
```

Ověřte registraci přes `codex mcp get credbroker`. Po načtení konfigurace otevřete nový chat projektu. Požádejte o zavolání `broker_help` a `profiles_list`. Výsledkem má být jediný profil `local/demo/env-check`.

Pro test bez volání modelu spusťte `py -3 tests/codex-demo.py`. Test používá experimentální rozhraní místního Codex app-serveru, dočasné vlákno a skutečný proces PowerShellu. Kontroluje i odmítnutí druhého použití oprávnění.

Každé spuštění adaptéru má vlastní náhodný identifikátor Windows pipes, trezor a běžný párovací token. Adaptér používá režim `--codex-threads`. Codex předává ID vlákna v `params._meta.threadId`. Při `session_open` vynechte `conversation_id` a ověřte `verifiedConversation: true`. Každé nové připojení dostává vlastní oprávnění i při shodném ID. Samotné ID neprokazuje původ žádosti. Testovací profil automaticky povolí jednorázovou kontrolu přítomnosti hodnoty. Nepoužívá produkční trezor ani běžící instalaci. Při násilném ukončení adaptéru mohou v %TEMP% zůstat složky cb-codex-* s testovacími daty. Testovací skript uklízí vlastní pracovní složku i po ukončení app-serveru.

Dvě souběžná vlákna a rozvětvení chatu nad jedním dočasným brokerem otestujete přes `py -3 tests/codex-threads.py`. Test používá syntetické hodnoty a vlastní dočasný profil Codexu. Rozvětvení kopíruje historii, oprávnění se automaticky nedědí.

Pro vlastní broker zaškrtněte při párování v nabídce u hodin **Důvěřovat ID vláken z Codexu** a spusťte MCP s parametrem `--codex-threads`. Párovací token předávejte jen procesu MCP. Podrobnosti jsou v [návodu k párování](CONVERSATIONS.md#codex-thread-binding).

Pro vypnutí odeberte sekci z projektového souboru. Skutečné párování s instalovaným brokerem popisuje [návod k nasazení](NASAZENI.md).
