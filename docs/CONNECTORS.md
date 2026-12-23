# Čtení stavu z TeamCity a Jiry

Konektor vrací jen název operace, číselné ID a stav. Cílovou adresu, konkrétní build konfiguraci či úkol a povolené klienty nastavuje správce v registru. Agent tyto parametry při volání nemůže změnit.

## První profil

V průvodci **Přidat přístup** vyberte způsob použití TeamCity nebo Jira. Vyplňte adresu služby, cíl, klienta a typ přihlášení. Pro OAuth doplňte adresu vydavatele a případné požadované rozsahy. Vytvoření vyžaduje systémové ověření. Pro připojení existujícího údaje nebo [externího trezoru](EXTERNAL-SOURCES.md) použijte registr podle následujícího postupu.

1. V trezoru použijte samostatný import. Pro tento příklad zvolte typ `Token` a vložte samotný token bez předpony Bearer. U poskytovatele mu povolte jen čtení požadovaného projektu.
2. Do pole profilů v registru přidejte následující objekt. Nahraďte ukázkové HTTPS adresy, identifikátory a odkaz na údaj. Při migraci odstraňte z převáděného profilu `processProfile`.
3. Ověřte cílový server včetně případné cesty, klienta a prostředí před schválením. Konektor nevyužívá proxy, cookies ani přesměrování. Vyžaduje důvěryhodný certifikát.

```json
{
  "id": "ci/prod/build",
  "serverId": "teamcity",
  "displayName": "TeamCity · poslední dokončený build",
  "endpoint": "https://ci.example.invalid",
  "environment": "Prod",
  "approvalMode": "Identity",
  "allowedClients": ["paired-client"],
  "allowedDeliveries": ["ApiConnector"],
  "allowedOperations": ["teamcity.builds.latest"],
  "credentialKind": "Token",
  "api": {
    "credentialReference": "ci/prod/read",
    "target": "Example_Build"
  }
}
```

TeamCity používá REST `app/rest/builds` s filtrem na ID konfigurace a poslední dokončený build. Pro Jira REST v3 zvolte operaci `jira.issue.status`, adresu základního API pro vaši instalaci a klíč úkolu, například `OPS-17`, jako `api.target`. Výsledkem je kategorie stavu. Použijte poskytovatele podporujícího Bearer. Samotný API token Jira pro Basic Auth tento režim nepokrývá.

## OAuth

Konektor může před každým čtením požádat o nový Bearer token. Token zůstane uvnitř brokeru. Délku jeho platnosti určuje poskytovatel. Nastavte `api.tokenEndpoint` na ověřený HTTPS endpoint vydavatele. Volitelný `api.scope` obsahuje rozsahy oddělené mezerou. Ověřte, že poskytovatel vydává token pro cílovou službu.

- `OAuthClient` používá client credentials s HTTP Basic a údajem obsahujícím ID a tajemství klienta.
- `OAuthRefresh` používá refresh token veřejného klienta s `api.clientId`. Při rotaci broker uloží nový refresh token zpět do trezoru. Používejte samostatný odkaz pro každou kombinaci klienta, služby a prostředí.
- `OAuthTokens` umožňuje použít původní dvojici tokenů se stejným nastavením jako OAuthRefresh. Původní expirace záznamu zůstává horní mezí. Pro dlouhodobou obnovu přejděte na OAuthRefresh.

Změny trezoru a výměna tokenu se provádějí postupně. Při výpadku mezi rotací u poskytovatele a zápisem do trezoru může být nutné nové přihlášení. Odvolání grantu blokuje další použití v brokeru. Již odeslané požadavky mohou doběhnout. Pro podporované profily můžete odvolat obnovovací token ve správě trezoru.

## Odvolání u poskytovatele

Pro OAuthRefresh nebo OAuthTokens s veřejným klientem nastavte `api.revocationEndpoint` na HTTPS adresu se stejným hostitelem a portem jako token endpoint. Protokol vychází z [RFC 7009](https://www.rfc-editor.org/rfc/rfc7009). V trezoru vyberte **Odvolat u poskytovatele** a ověřte identitu. Tato funkce vyžaduje jediný profil propojený s daným záznamem.

Broker v jednom zápisu deaktivuje údaj a uloží stav požadavku. Zneplatní související granty. Každých 15 sekund vyhledá splatné pokusy, po chybě prodlužuje interval od 30 sekund po jednu hodinu. Pouze HTTP 200 označí operaci jako potvrzenou. Potvrzení neprokazuje, že už dříve vydaný access token přestal fungovat. Stav a počet pokusů najdete v trezoru.

Při změně profilu nebo propojení dalšího profilu se odesílání pozastaví. Zastavte opakování a po kontrole nového cíle operaci případně zadejte znovu. Zastavení pokusů neobnovuje přístup ani nevrací zpět již odeslané odvolání. Po potvrzení nahraďte údaj novým. Záloha neobsahuje čekající úlohy. Statické tokeny, OAuthClient a externí údaje odvolávejte přímo u poskytovatele.

## Spuštění

Po `session_open` požádejte přes MCP `access_request` o jedinou operaci, například

```json
{
  "session_id": "ses_...",
  "resource_id": "ci/prod/build",
  "environment": "Prod",
  "operations": ["teamcity.builds.latest"],
  "requested_ttl_seconds": 120,
  "delivery": "ApiConnector"
}
```

Při čekání sledujte `access_status`. Poté zavolejte `api_execute` s `{"grant_id":"grt_..."}`. Pokus spotřebuje grant i při chybě. Po práci použijte `session_close`.

S párovaným klientem a proměnnými `CB_CLIENT_ID` a `CB_CLIENT_TOKEN` lze použít také CLI. Příklad pro vývojové sestavení z kořenové složky projektu

```powershell
dotnet src/CredentialBroker.Cli/bin/Debug/net10.0/CredentialBroker.Cli.dll exec ci/prod/build Prod demo
```

CLI čeká na schválení, provede jednu operaci a uzavře relaci. U procesního profilu spustí registrovaný příkaz bez dodatečných argumentů. Celkový časový limit je 15 minut.
