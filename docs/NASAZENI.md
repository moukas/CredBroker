# Credential Broker 0.3.0-rc.2

Jazyk správy přepnete tlačítkem **English** pod položkou **Nastavení** v levém menu. Zpět se přepnete tlačítkem **Čeština** pod **Settings**. Na úzké obrazovce nejdřív otevřete menu. Před přepnutím dokončete úpravy, protože se obrazovka znovu načte. Volbu v `CB_HOME/ui-language.txt` (výchozí `cs`, případně `en`) používají i dialogy pro zadávání údajů a nabídka u hodin ve Windows. Názvy profilů, hodnoty v trezoru a identifikátory MCP zůstávají stejné.

Párování Codexu, Claude Code, VS Code, OpenCode a GitHub Copilot SDK popisuje [návod k připojení agentů](HOSTS.md).

Verze pro pilotní nasazení pod jedním důvěryhodným účtem. Pro první ověření použijte testovací token. Všechny komponenty aktualizujte společně včetně MCP a CLI. Přenos RPC nyní vyžaduje TLS. Pro citlivou produkci oddělte účet agenta od účtu správce.

## Windows x64

Rozbalte celý ZIP do běžné složky a otevřete v ní PowerShell 7. Instalace je uživatelská. Balíček obsahuje vlastní .NET runtime.

```powershell
$root = Join-Path $env:LOCALAPPDATA 'CredBroker-App'
./manage.ps1 -Action Install -Root $root -Package ./0.3.0-rc.2
& "$root/tray.ps1" -Root $root
```

1. V oznamovací oblasti otevřete nabídku **Credential Broker → Otevřít správu**. Správa se otevře v samostatném okně WebView2. V **Nastavení → Zabezpečení** nejprve otestujte ověření identity.
2. V nabídce ikony vyberte **Spárovat klienta nebo konverzaci**. Zadejte například `codex-local`. Pro první párování nechte ID konverzace prázdné.
3. Ve správci tajných údajů hostitele MCP nastavte `CB_CLIENT_ID` a jednou zobrazený `CB_CLIENT_TOKEN`. Nikdy je nevkládejte do chatu. Ztracený token nahradíte zrušením párování v sekci **Klienti** a novým párováním.
4. MCP host má spouštět program uvedený níže přes stdio. Po aktualizaci ověřte cestu nové verze.

```powershell
$version = (Get-Content "$root/current" -Raw).Trim()
Join-Path $root "versions/$version/Mcp/CredentialBroker.Mcp.exe"
```

**Jednorázový přístup** funguje se sdílenou instancí MCP. Pro opakovaný přístup otevřete párování znovu, zadejte stejné ID klienta a nové ID konverzace. Výsledek předejte jen její samostatné instanci MCP. Pokud hostitel token sdílí mezi chaty, používejte jen jednorázová oprávnění. Vyhrazený token skončí nejpozději za 24 hodin nebo restartem brokeru.

Tray vytváří dočasný administrátorský token pro své procesy. Pro samostatnou administraci přes CLI dodejte stejný chráněný `CB_ADMIN_TOKEN` před startem tray i CLI. Nesmí jej zdědit MCP. Pro volitelné spouštění při přihlášení přidejte při první instalaci parametr `-Startup`. Automatické přihlášení není součástí ověření balíčku.

## Linux x64

Pro grafickou správu potřebujete desktop a balíčky Python GI, GTK 3 a WebKitGTK 4.1. Na Ubuntu 24.04 jde o `python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.1`. Rozbalte archiv na linuxový souborový systém. Pro instalátor použijte nativní PowerShell 7. Příklad v PowerShellu:

```powershell
$root = Join-Path $HOME '.local/opt/credbroker'
./manage.ps1 -Action Install -Root $root -Package ./0.3.0-rc.2
```

Dodejte správcovský token s alespoň 32 náhodnými znaky z chráněného zdroje prostředí brokeru, UI a CLI. Pro výchozí ochranu klíčů je potřeba odemčený Secret Service a `secret-tool`. Bez desktopu použijte `CB_KEY_PROTECTOR=passphrase` a chraňte `CB_VAULT_PASSPHRASE` samostatně. Neměňte způsob ochrany existujícího trezoru. Ve dvou terminálech spusťte:

```bash
root="$HOME/.local/opt/credbroker"
sh "$root/broker.sh"
```

```bash
root="$HOME/.local/opt/credbroker"
v=$(cat "$root/current")
"$root/versions/$v/ApprovalUi/CredentialBroker.ApprovalUi"
```

Pro párování spusťte v dalším terminálu z adresáře verze `./Cli/CredentialBroker.Cli client pair codex-local`. Pro konverzaci použijte `client bind codex-local konkretni-id`. MCP program je `./Mcp/CredentialBroker.Mcp`.

## Typované údaje

Nový přístup vytvořte přes **＋ Přidat přístup**. Formulář propojí údaj, server a klienta. Pro samostatný import použijte **Trezor** a v nastavení profilu přiřaďte typ a odkaz ze stejného záznamu. Při přechodu z jedné hodnoty založte nový odkaz a zkontrolujte názvy cílových proměnných. Postup a limity popisuje [přehled typů](CREDENTIALS.md).

Před návratem ke starší aplikaci obnovte také kompatibilní registr bez typovaných vazeb. Starší verze nemusí nové položky registru rozpoznat.

## Ověření a provoz

- Začněte nástrojem `broker_help`. Ověřte `profiles_list`, `session_open`, `secret_generate` a `access_request` pro `local/demo/env-check` s operací `process.run` a předáním `ProcessEnv`. Při `process_run` spojte vrácený odkaz s proměnnou `DEMO_SECRET`. Výstup `execution_status` má potvrdit přítomnost hodnoty. Poté uzavřete relaci přes `session_close`.
- Výchozí registr obsahuje ukázky. Před nasazením zkontrolujte spouštěné programy, jejich argumenty, seznam povolených klientů a skutečná oprávnění tokenů u poskytovatele. Prázdný seznam klientů zpřístupňuje profil všem spárovaným klientům.
- Profily jsou v `config/resources.json` v kořeni instalace. Při ruční změně souboru restartujte broker. Webové úpravy jsou volitelné. Na důvěryhodném počítači nastavte před startem `CB_EDIT_REGISTRY=1`. Změny v části **Nastavení** připravte a následně potvrďte. Rozšířený JSON umožňuje měnit i příkazy. Hodnoty tokenů patří pouze do **Trezoru**.
- Při výměně tokenu odvolejte také starý token u poskytovatele. Odvolání v brokeru zastavuje spravovanou práci, nemůže zneplatnit dříve zkopírovanou hodnotu.
- Před aktualizací ukončete tray nebo obě služby. Předem vytvořte a ověřte [šifrovanou zálohu trezoru](BACKUPS.md). Zachovejte zálohu registru a dat brokeru. Nainstalujte novou verzi do stejného kořene. Pro návrat k předchozím binárním souborům použijte `./manage.ps1 -Action Rollback -Root $root`. Konfigurace ani trezor se tím nevracejí.
- Odinstalace přes `./manage.ps1 -Action Uninstall -Root $root -ConfirmRemoval` ponechá konfiguraci a data. Uživatelský trezor se standardně nachází pod `%LOCALAPPDATA%/CredentialBroker` nebo `~/.local/share/credential-broker`. Vlastní umístění určuje `CB_HOME`.
