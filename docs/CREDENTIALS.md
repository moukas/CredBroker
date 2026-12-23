# Typované přihlašovací údaje

## Přidat přístup

V horní liště vyberte **＋ Přidat přístup**. Pokud ještě nemáte spárovaného klienta, přidejte ho přes nabídku ikony u hodin nebo pomocí CLI a obnovte stránku.

Vyplňte jeden formulář. Příkladem je služba **Jira**, prostředí **Produkce** a název přístupu **Čtení tiketů ABC**. Vyberte službu z nabídky nebo napište novou. Stejná služba může mít více různě pojmenovaných přístupů.

- **Host nebo URL** přijímá i samotné jméno jako `firma.example.org`. Bez schématu broker doplní HTTPS.
- **Další názvy služby** oddělte čárkami, například `atlassian, firemní jira`. Alias stačí zadat u jednoho viditelného přístupu ke službě, vyhledávání jej použije i pro ostatní viditelné přístupy ke stejné službě. **K čemu slouží** upřesní projekt, účet nebo omezení. Do popisu ani názvů nevkládejte tajné hodnoty. Uvidí je klienti s přístupem k profilu.
- **Oprávnění** uveďte podle poskytovatele, například `read:jira-work, read:user`. Oprávnění i adresa jsou popisné údaje. Rozsah přístupu nastavte u poskytovatele.
- **Přihlašovací údaj** vyplňte podle typu. Hodnota se neobjeví v náhledu žádosti ani ve výsledcích vyhledávání.
- Vyberte spárovaného klienta a [schvalování](APPROVALS.md). Pro skutečné použití vyberte **Spustit konkrétní program**. Zadejte úplnou cestu k důvěryhodnému programu a případné pevné argumenty po jednom na řádek. Argumenty jsou uložené v registru, nesmějí obsahovat tajné hodnoty. Program musí umět použít proměnné uvedené níže. Volba **Pouze otestovat předání** slouží k ověření přítomnosti proměnných.
- Potvrďte **Uložit přístup**. Broker vytvoří odkaz do trezoru a profil pro aktuální operační systém.

V chatu můžete napsat „Použij přístup Čtení tiketů ABC pro firemní Jiru v produkci.“ MCP nástroj [profile_find](MCP-CONTRACT.md) vyhledá přístup podle služby, aliasu či hostu a upřesnění. Při více možnostech vrátí kandidáty bez výběru. Popis a aliasy lze doplnit přímo v Trezoru přes **Upravit přístup**.

Formulář funguje i při vypnutém editoru registru. V takovém případě přidání vlastního programu vyžaduje systémové ověření identity. Pokud už registr obsahuje profil vyžadující ověření identity, broker ověří každou změnu. Existující přístup se stejným názvem, serverem a prostředím formulář nepřepíše.

## Správa trezoru

Otevřete **Trezor** a vyhledejte položku podle služby, názvu, aliasu nebo hostu. Filtry prostředí, typu a stavu lze kombinovat. Jeden řádek odpovídá jednomu údaji v trezoru, i když ho sdílí více profilů. Rozbalením zobrazíte navázané profily, aktivní přístupy a historii. Dočasné údaje generované v relaci se v seznamu nezobrazují.

- **Nahradit údaj** vyžaduje všechny hodnoty včetně volitelných polí, která chcete zachovat. Původní hodnoty nelze zobrazit. Výměna zachová ID profilů a případné vypnutí položky. Nastavte platnost nové hodnoty znovu.
- **Deaktivovat** ponechá záznam v trezoru. Po aktivaci je třeba požádat o nový přístup. **Odstranit údaj** odstraní hodnotu z trezoru. U navázaných profilů pak lze použít **Doplnit údaj**. Výměna, deaktivace a odstranění zruší související oprávnění a zastaví procesy všech propojených profilů. Starý token odvolejte také u poskytovatele.
- **Upravit přístup** mění název, adresu, aliasy, popis, deklarovaná oprávnění a schvalování. Změny adresy a schvalování při vypnutém pokročilém editoru a zásahy do chráněných položek vyžadují ověření identity. Pokročilý editor registru vyžaduje `CB_EDIT_REGISTRY=1`.
- **Ověřit místně** kontroluje dostupnost a dešifrování hodnoty a u typovaných údajů také podporované kontroly formátu. Neověřuje přihlášení ani důvěryhodnost certifikačního řetězce.
- U typu Token a OAuthTokens s jednoznačnou adresou GitHub.com nebo GitLab.com lze po potvrzení poslat přístupový token na [GitHub GET /user](https://docs.github.com/en/rest/users/users#get-the-authenticated-user) nebo [GitLab GET /user](https://docs.gitlab.com/api/users/#retrieve-the-current-user). Ověření používá pevné HTTPS adresy, nesleduje přesměrování a neověřuje ostatní oprávnění. Přístup k údajům o účtu může být omezen rozsahem tokenu.
- Historie obsahuje posledních 20 změn daného záznamu od zavedení této funkce a nedávné úpravy profilu z auditu. Místní správce je označen `local-admin`. Historie neobsahuje stará hesla. Po smazání záznamu zůstává samostatný audit.

## Platnost

Při novém importu nebo výměně broker načte konec platnosti certifikátu PFX či PEM. U JWT v poli Token nebo v přístupovém tokenu OAuth použije celočíselný údaj `exp` jako místní horní mez bez ověření podpisu. Zadané datum může odvozenou platnost zkrátit. Neznámá platnost znamená, že broker nemá k dispozici datum expirace. U dříve uložených údajů se datum automaticky nezjišťuje zpětně.

V Přehledu vyberte položky před expirací. Windows tray kontroluje varování každých 15 sekund a při běhu aplikace upozorní na blížící se, kritickou a uplynulou platnost. U hodinového tokenu jsou hranice 15 a 5 minut. Kliknutí otevře Trezor. Upozornění závisí na nastavení Windows. Automatické obnovování tokenů není součástí této funkce.

## Samostatné uložení a ruční přiřazení

Ve spodní části **Trezoru** rozbalte **Samostatný import do trezoru**. Zadejte jedinečný odkaz, projekt vlastníka, typ a hodnoty. Pro test a produkci zvolte odlišné odkazy. Hodnoty se ukládají do jednoho šifrovaného záznamu. Pro ruční propojení existujícího údaje s profilem vyberte v pokročilém editoru typovaný údaj a přiřaďte stejný typ a odkaz. Zkontrolujte cílové proměnné a příkaz.

| Typ | Proměnné cílového procesu | Poznámka |
|---|---|---|
| Token | TOKEN | Token včetně Bearer, bez automatického přidání předpony |
| Password | PASSWORD | Samostatné heslo |
| UsernamePassword | CB_USERNAME, CB_PASSWORD | Pár pro jednu identitu |
| ApiKey | API_KEY | Klíč API |
| ConnectionString | CONNECTION_STRING | Původní řetězec v syntaxi poskytovatele |
| OAuthClient, OAuthTokens, OAuthRefresh | žádné | [API konektory](CONNECTORS.md) |
| SshPrivateKey | žádné | [Soukromý SSH agent](SSH-ISOLATION.md) |
| Pfx, Pem, ServiceAccountJson | žádné | Pouze uložení do trezoru |

**Migrace** — Po aktualizaci broker zablokuje procesní předání posledních tří skupin. Záznamy zůstanou v trezoru. U dotčených profilů vrátí MCP `requiresMigration: true`. Neobcházejte omezení překlasifikováním na Token. Před nasazením ověřte dostupnost náhradní cesty. U SSH zvolte pevný příkaz nebo sdíleného agenta. U certifikátů a účtů služeb zatím ponechte původní nástroj. Blokace vychází z deklarovaného typu. Broker neumí určit obsah libovolné neoznačené hodnoty.

Limit je celkem 24 KiB v UTF-8 po převodu na text včetně Base64. Pro přesné zachování konců řádků použijte soubor v UTF-8 bez BOM. Textová pole prohlížeče mohou konce řádků normalizovat.

Příklad výřezu z profilu pro správce registru. Ponechte své ověřené nastavení spouštěného programu v `processProfile.platforms`.

```json
{
  "credentialKind": "Token",
  "processProfile": {
    "credentialReference": "demo/sandbox/token"
  }
}
```

Typovaný profil nepřijímá současně `staticSecretBindings` ani dynamické vazby. Pro migraci starého profilu použijte nový odkaz. Po změně ověřte, že program čte nové názvy proměnných. Původní režim jedné hodnoty zůstává dostupný pro vlastní mapování.

## MCP a PowerShell

1. Zavolejte `broker_help`. V `credentialKinds` jsou typy a výchozí názvy polí. `profiles_list` a `profile_describe` vrátí `credentialFields` s konkrétním mapováním daného profilu. Odkaz na záznam zůstane v brokeru.
2. Otevřete relaci přes `session_open`. V `access_request` použijte ID profilu, operaci `process.run` a způsob předání `ProcessEnv`. Případné rozhodnutí sledujte přes `access_status`.
3. Zavolejte `process_run` pouze s `grant_id`, případně s `consent_id` a `execution_key`. Výsledek zjistíte přes `execution_status`. Po práci uzavřete relaci přes `session_close`.

Pro [schválené skripty PowerShellu](POWERSHELL.md) použijte kombinaci Token + scriptMode Token pro SecureString nebo UsernamePassword + scriptMode Credential pro PSCredential. Skript musí být předem ověřený otiskem. Modul po převzetí odstraní dočasné proměnné CB_SCRIPT_*.

## Hranice ověření

Import PFX kontroluje načtení s heslem. PEM ověřuje načtení certifikátu a případný pár s klíčem. U SSH se pro RSA a EC v PEM kontroluje import, u nativního OpenSSH pouze obálka a formát hlavičky. Důvěryhodnost certifikační autority, platnost přihlášení k serveru a oprávnění u poskytovatele musí ověřit cílová aplikace. SSH klíč se použije pouze uvnitř soukromého pomocného programu brokeru.

Proměnné prostředí může zdědit potomek procesu. Spouštějte pouze důvěryhodné příkazy. Filtr výstupu nahrazuje přesné hodnoty jednotlivých polí. Části řetězců, výřezy JSON, jednotlivé řádky klíčů a transformované hodnoty mohou zůstat viditelné. Skripty nesmějí vypisovat tajné údaje.

## Návrhy z chatu

Spárovaná aplikace může navrhnout vytvoření nebo výměnu údaje. V **Žádostech** zkontrolujte aplikaci, konverzaci, prostředí, cílový profil a zdroj. Zápis vždy vyžaduje místní souhlas. Schválením se program nespustí. Pro nový profil vyberte důvěryhodný program s pevnými argumenty nebo jen kontrolu předání. U existujícího profilu zůstává původní program i pravidla používání.

- **Token v projektu.** Chat může uvést název souboru, řádek, sloupec a délku. Při schválení vyberete soubor UTF-8 do 8 MiB. Ověřte v editoru, že na dané pozici pořád leží správná hodnota bez uvozovek. Nativní část správy pošle místnímu brokeru pouze tento úsek jednoho řádku, bez dekódování escape sekvencí. Trezor doporučí výměnu. Původní token odvolejte u poskytovatele, nahraďte jej v trezoru a odstraňte ze zdrojového kódu. Uložení nezmění soubor ani historii Gitu.
- **Proměnná v .env.** Při schválení vyberete místní soubor UTF-8 do 64 KiB. Místní broker načte soubor a uloží jedinou vybranou hodnotu. Podporuje jednoznačné jednořádkové hodnoty bez expanze. Pro návrhy podle názvů můžete při startu brokeru nastavit `CB_ENV_FILE` na absolutní cestu k jednomu souboru a `CB_ENV_CLIENT` na ID konkrétní spárované aplikace. Všechny její konverzace pak mohou získat názvy pravděpodobných tajných proměnných. Hodnoty se do chatu nevracejí.
- **Nové heslo.** Požádejte třeba „Vygeneruj 32znakové heslo pro instalaci databáze ve stagingu.“ Po schválení broker heslo uloží. Po samostatném povolení použití ho vybraný proces dostane v `PASSWORD`. Heslo v cílové službě musí nastavit samotný skript. Zkontrolujte jeho obsah i to, kdo ho může změnit. Broker u takto uložených údajů neposílá do chatu standardní ani chybový výstup, ale skript může hodnoty zapisovat jinam.

`CB_EDIT_REGISTRY=1` povoluje pokročilé úpravy celého registru JSON včetně spouštěných programů. Pro návrhy z chatu ho ponechte vypnutý. Při nastavení vlastního programu může broker vyžádat systémové ověření identity. [Příklady MCP](MCP-CONTRACT.md#proposing-a-vault-change).
