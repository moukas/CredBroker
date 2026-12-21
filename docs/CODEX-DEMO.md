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

Každé spuštění adaptéru má vlastní náhodný identifikátor Windows pipes, trezor a běžný párovací token. Identifikátor vlákna je jen popisek. Testovací profil automaticky povolí jednorázovou kontrolu přítomnosti hodnoty. Nepoužívá produkční trezor ani běžící instalaci. Při násilném ukončení adaptéru mohou v %TEMP% zůstat složky cb-codex-* s testovacími daty. Testovací skript uklízí vlastní pracovní složku i po ukončení app-serveru.

Pro vypnutí odeberte sekci z projektového souboru. Skutečné párování s instalovaným brokerem popisuje [návod k nasazení](NASAZENI.md).
