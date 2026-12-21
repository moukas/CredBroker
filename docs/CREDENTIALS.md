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

V chatu můžete napsat „Použij přístup Čtení tiketů ABC pro firemní Jiru v produkci.“ MCP nástroj [profile_find](MCP-CONTRACT.md) vyhledá přístup podle služby, aliasu či hostu a upřesnění. Při více možnostech vrátí kandidáty bez výběru. K existujícím profilům lze popis a aliasy doplnit přes **Upravit profil** se zapnutým editorem.

Formulář funguje i při vypnutém editoru registru. V takovém případě přidání vlastního programu vyžaduje systémové ověření identity. Pokud už registr obsahuje profil vyžadující ověření identity, broker ověří každou změnu. Existující přístup se stejným názvem, serverem a prostředím formulář nepřepíše.

## Samostatné uložení a ruční přiřazení

V části **Trezor** zadejte jedinečný odkaz, projekt vlastníka, typ a hodnoty. Pro test a produkci zvolte odlišné odkazy. Platnost lze ponechat prázdnou nebo zadat 60 až 2 592 000 sekund. Všechna pole se ukládají do jednoho šifrovaného záznamu. Výměna nahradí i nepovinná pole a zruší předchozí oprávnění. Původní přístup odvolejte také u poskytovatele.

V části **Nastavení** vyberte profil, zvolte typovaný údaj a přiřaďte stejný typ a odkaz. Zkontrolujte zobrazené proměnné a příkaz, připravte změnu a potvrďte uložení. Editor vyžaduje `CB_EDIT_REGISTRY=1`. Zkontrolujte seznam klientů, prostředí a schvalování. Výběr projektu sám o sobě neověřuje identitu klienta.

| Typ | Proměnné cílového procesu | Poznámka |
|---|---|---|
| Token | TOKEN | Token včetně Bearer, bez automatického přidání předpony |
| Password | PASSWORD | Samostatné heslo |
| UsernamePassword | CB_USERNAME, CB_PASSWORD | Pár pro jednu identitu |
| ApiKey | API_KEY | Klíč API |
| ConnectionString | CONNECTION_STRING | Původní řetězec v syntaxi poskytovatele |
| SshPrivateKey | SSH_PRIVATE_KEY, SSH_PASSPHRASE* | OpenSSH nebo PEM, klíč jako text |
| Pfx | PFX_BASE64, PFX_PASSWORD* | Binární soubor převede UI na Base64 |
| Pem | CERTIFICATE_PEM, PRIVATE_KEY_PEM*, PRIVATE_KEY_PASSPHRASE* | Heslo vyžaduje privátní klíč |
| OAuthClient | OAUTH_CLIENT_ID, OAUTH_CLIENT_SECRET | Výměnu za přístupový token provádí aplikace |
| OAuthTokens | OAUTH_ACCESS_TOKEN, OAUTH_REFRESH_TOKEN | Obnovu provádí aplikace |
| ServiceAccountJson | SERVICE_ACCOUNT_JSON | Neprázdný objekt JSON bez duplicitních klíčů |

Hvězdička značí nepovinnou proměnnou. Vynechaná hodnota se do procesu nepřidá. Limit je celkem 24 KiB v UTF-8 po převodu na text včetně Base64. Pro přesné zachování konců řádků použijte soubor v UTF-8 bez BOM. Textová pole prohlížeče mohou konce řádků normalizovat.

Příklad výřezu z profilu pro správce registru. Ponechte své ověřené nastavení spouštěného programu v `processProfile.platforms`.

```json
{
  "credentialKind": "OAuthClient",
  "processProfile": {
    "credentialReference": "demo/sandbox/oauth/client"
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

Import PFX kontroluje načtení s heslem. PEM ověřuje načtení certifikátu a případný pár s klíčem. U SSH se pro RSA a EC v PEM kontroluje import, u nativního OpenSSH pouze obálka a formát hlavičky. Důvěryhodnost certifikační autority, platnost přihlášení k serveru a oprávnění u poskytovatele musí ověřit cílová aplikace. Broker nevytváří soubory klíčů ani nespouští SSH agenta.

Proměnné prostředí může zdědit potomek procesu. Spouštějte pouze důvěryhodné příkazy. Filtr výstupu nahrazuje přesné hodnoty jednotlivých polí. Části řetězců, výřezy JSON, jednotlivé řádky klíčů a transformované hodnoty mohou zůstat viditelné. Skripty nesmějí vypisovat tajné údaje.
