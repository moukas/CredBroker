# Schvalování a oznámení

Pravidlo vybírejte pro každý profil zvlášť. Stejný server může mít samostatný profil pro testy, produkční čtení a administraci. Produkční administraci je nutné výslovně označit jako `ProdAdmin`. Jméno ani oprávnění profilu ji automaticky neurčují.

| Prostředí | Přípustné schválení | Horní limit |
| --- | --- | --- |
| LocalTest | Auto, Manual, Identity | 8 hodin |
| Dev | Auto, Manual, Identity | 4 hodiny |
| Staging | Auto, Manual, Identity | 30 minut |
| Sandbox | Auto, Manual, Identity | 2 hodiny |
| Prod | Manual, Identity | 15 minut |
| ProdAdmin | Identity pro každé použití | 5 minut |

- Nové instalace mají minimum Manual pro Staging a Identity pro Prod i ProdAdmin. Souhlas pro celou konverzaci je v Prod standardně vypnutý. Uložené volby v `security.json` zůstávají platné. Po aktualizaci je zkontrolujte, zejména pokud jste dříve povolili produkční přístup pro celou konverzaci.
- Sandbox má vyšší horní mez než dříve. Pro zachování původní meze nastavte profilu `maxTtlSeconds` na 900.
- Registrovaný skript s `scriptMode` i udělení opakovaného přístupu pro ověřenou konverzaci vyžadují alespoň ruční schválení. U ProdAdmin nelze opakovaný přístup udělit. Při změně pravidel mohou stará povolení vyžadovat novou žádost.
- `Identity` znamená ruční potvrzení se systémovým ověřením uživatele. PIN se zadává pouze do systémového dialogu. Kontrolujte profil, operace a dobu přístupu. Zrušení, nedostupnost ověření nebo překročení 90 sekund přístup neudělí. Žádost můžete znovu posoudit, pokud stále platí.
- Správa běží na lokálním HTTP rozhraní. Režim Manual spoléhá na důvěryhodné lokální prostředí. Systémové ověření chrání konkrétní schválení. Nechrání soubory ani procesy před kompromitovaným uživatelským účtem.

## Nastavení → Zabezpečení

Stiskněte **Otestovat ověření**. Tato zkouška nic nepovolí. Způsob ověření vybírá operační systém. Pro Windows Hello lze podle konfigurace použít PIN, otisk prstu nebo rozpoznání obličeje. Broker nepřijímá PIN ani biometrická data.

Samostatně můžete vyžadovat ověření při otevření okna, změnách údajů a párování aplikací nebo konverzací. Při prvním spuštění jsou tyto tři volby vypnuté. Ověření při uložení pravidel je povinné. Při nečinnosti se správa po 15 minutách skryje nebo ukončí. Pro vynucení přihlášení po návratu zapněte ověření při otevření. Na Windows okno skryje také uzamčení systému.

Pravidla pro prostředí představují spodní hranici. **Podle profilu** ponechá stávající volbu včetně automatického schválení tam, kde je povolené. Zpřísnění nebo uvolnění hranice ukončí dosavadní požadavky, oprávnění a úlohy v daném prostředí. Pro Prod je možné vypnout souhlasy na konverzaci. ProdAdmin vždy vyžaduje nové ověření. Změny jsou v `security.json` v datovém adresáři brokeru. Soubor chraňte spolu s konfigurací.

## Pokročilé nastavení ve Windows

Ukončete starý broker z nabídky u hodin. Pro editaci registru spusťte v kořeni projektu v CMD následující příkazy.

```bat
set "CB_EDIT_REGISTRY=1"
start.cmd
```

V **Nastavení** vyberte profil, **Prostředí** a **Schválení přístupu**. Uložte změny. Obsahuje-li stávající registr chráněný profil, uložení přes správu také vyžádá ověření. Po dokončení spusťte broker běžně v novém okně bez této proměnné. Zdrojový launcher při prvním spuštění vytvoří registr v `%LOCALAPPDATA%\CredentialBroker\config\resources.json`, pokud cestu neurčíte pomocí `CB_HOME` nebo `CB_RESOURCE_CONFIG`.

## Systémové ověření

- Windows 11 vyžaduje nastavené [Windows Hello](https://learn.microsoft.com/windows/win32/api/userconsentverifierinterop/nf-userconsentverifierinterop-iuserconsentverifierinterop-requestverificationforwindowasync). Dostupnost lze po sestavení zkontrolovat příkazem `src\CredentialBroker.BrokerHost\bin\Release\net10.0\CredentialBroker.BrokerHost.exe --check-identity`. Kontrola nikoho neověří ani neudělí přístup.
- Linux vyžaduje aktivní grafickou relaci běžného uživatele, [pkcheck](https://polkit.pages.freedesktop.org/polkit/pkcheck.1.html) a agenta polkit. Správce nainstaluje pravidlo příkazem `sudo install -m 0644 config/org.credbroker.verify.policy /usr/share/polkit-1/actions/`. Ponechte `auth_self` bez ukládání ověření. Broker odmítá tiché povolení i spuštění ověření pod rootem.
- macOS používá [LocalAuthentication](https://developer.apple.com/documentation/localauthentication/lacontext) přes systémový Swift. Vyžaduje nainstalované vývojářské nástroje a interaktivní relaci.

## Oznámení

Windows zobrazuje v oznamovací oblasti štít s počtem žádostí, nad devět zobrazí 9+. Kliknutí na upozornění otevře konkrétní žádost. Při pěti a více čekajících žádostech se zobrazí varování. Pokud systém oznámení skryje, otevřete frontu přímo z ikony. Linux a macOS mají volitelná oznámení přes `CB_DESKTOP_NOTIFICATIONS=1` a nástroje notify-send nebo osascript.

Pro volitelné upozornění na telefon nastavte v prostředí brokeru `CB_HA_WEBHOOK_URL` na úplnou HTTPS adresu vlastního webhooku Home Assistantu. Adresu uchovávejte jako tajný údaj. V Home Assistantu nastavte automatizaci, která po přijetí POST zobrazí počet na telefonu. Ukázka celého těla zprávy je `{"pending":5,"highVolume":true}`. Broker hlásí nové čekající žádosti nejvýše jednou za deset sekund, nesleduje přesměrování a neodesílá identifikátory ani hodnoty credentials. Webhook neslouží ke schvalování ani k synchronizaci stavu fronty. Bez konfigurace se nic neodesílá.
