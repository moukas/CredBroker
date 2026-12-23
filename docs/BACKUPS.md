# Zálohy a obnova trezoru

V desktopové správě otevřete **Zálohy**. Nejdřív v **Nastavení** otestujte systémové ověření. Broker vyžaduje ověření i při vypnutých volitelných kontrolách úprav. Na Windows používá Windows Hello, v Linuxu potřebuje interaktivní relaci s agentem polkit a instalovanou akcí `org.credbroker.verify`. Při nedostupném ověření akci odmítne. Pro MCP není export dostupný.

## První záloha

1. Připravte existující složku pro archivy. Zadejte její úplnou cestu a zvolte **Uložit cíl**. Nepoužívejte symbolické odkazy ani přesměrované složky.
2. Pro jednorázovou kopii vyberte **Jednorázová záloha s heslem**. Použijte jedinečné náhodné heslo o alespoň 16 znacích a uložte ho jinde. Tuto kopii otevře pouze heslo, ani schválené klíče ji neotevřou.
3. Pro pravidelné zálohy zvolte **Vytvořit chráněný klíč** a zadejte samostatnou složku, ideálně na odpojitelném disku. Heslo zadejte dvakrát v nativním okně. Výsledný soubor `.key.age` je šifrovaný. Lze také ověřit existující soubor s jednou identitou age X25519. U nešifrovaného klíče ponechte heslo prázdné.
4. Porovnejte cestu a otisk klíče s výzvou systému. Vyberte **Schválit klíč**. Broker znovu načte privátní klíč a provede zkušební zašifrování i dešifrování. Uloží pouze veřejný klíč. Každý ze čtyř možných příjemců dokáže samostatně otevřít celý archiv.
5. Zvolte **Zálohovat pro schválené klíče**. Zkontrolujte cíl a příjemce ve výzvě systému. Vyzkoušejte obnovu do prázdného testovacího trezoru. Uchovávejte alespoň jednu kopii archivu mimo počítač a klíč a heslo odděleně. Ztracený klíč ani heslo broker neobnoví.

Při rotaci přidejte nový klíč, vyzkoušejte ho, odeberte starý a vytvořte novou kopii. Starší archivy stále otevře původní klíč. Při jeho kompromitaci zvažte i výměnu uložených přístupů.

## Plán

Souhlas s plánem platí v aktuálním běhu brokeru pro konkrétní adresář, klíče a interval. Denní a týdenní interval běží od schválení. Režim po změně kontroluje čas zápisu souboru trezoru každou minutu a zálohuje nejpozději za den. Změny samotného registru tento čas nemění. Po restartu, změně klíčů nebo cíle i po chybě plán znovu schvalte. Stav načtete tlačítkem **Obnovit stav**. Počet archivů se automaticky neomezuje. Sledujte volné místo.

## Obnova

- Použijte archiv z důvěryhodného zdroje. Kdo zná veřejný klíč, může vytvořit vlastní zašifrovaný archiv. Samotné úspěšné otevření nepotvrzuje jeho původ.
- Zadejte cestu k `.cbbak` a příslušnému soukromému klíči. U jednorázové kopie vynechte cestu ke klíči. **Otevřít náhled** vyžaduje heslo a ověření identity. Náhled nezobrazuje hodnoty údajů.
- Vyberte chybějící údaje a potvrďte **Obnovit vybrané**. Broker znovu ověří identitu, kontrolní otisk archivu a konflikty. Existující reference nepřepíše. Obnovené položky zůstanou vypnuté. V **Trezoru** před zapnutím zkontrolujte účel, platnost a navázané profily.
- V náhledu lze připravit chybějící profily nebo bezpečnostní pravidla do editoru **Nastavení**. Každou skupinu zkontrolujte a uložte samostatně. Po načtení stránky otevřete pro další krok náhled znovu. Pro profily je nutný rozšířený editor (`CB_EDIT_REGISTRY=1`). Ověřte zejména cesty, argumenty, oprávnění a automatické schvalování na novém počítači.
- Klienty spárujte znovu. Relace, souhlasy, dočasné údaje pro spuštěné úlohy, audit, plán a hlavní klíč místního trezoru se nepřenášejí.

## Formát a hranice ochrany

Archiv je binární [age](https://pkg.go.dev/filippo.io/age) se zašifrovaným JSON verze 1, včetně metadat, hodnot, profilů a bezpečnostních pravidel. Limit archivu je 32 MiB. Pomocný program `cb-age` dostává data přes roury. Hesla ani hodnoty se nepředávají v argumentech. Dešifrovaný obsah mimo broker považujte za citlivý.

Nastavení příjemců v `vault/backups.sealed` je chráněné hlavním klíčem místního trezoru. Broker kontroluje revizi před ověřením i po něm a před uložením. Během jednoho běhu odmítne i návrat starší platné revize. Po restartu nemá nezávislé počítadlo revizí. Před schválením proto vždy zkontrolujte otisky. Při chybě ověření souboru se operace zablokují. Pro obnovu lze použít čistou instalaci s novým trezorem.

Ochrana se vztahuje na operace přes broker. Vyžaduje důvěryhodné binární soubory a účet operačního systému. Kdo může přepsat program, získat hlavní klíč nebo číst paměť brokeru, je mimo tento bezpečnostní model. Smazání posledního archivu přes broker vyžaduje souhlas. Přímé smazání přes souborový systém řídí oprávnění cílové složky.

## Testy

Spusťte `dotnet run --project tests/CredentialBroker.SmokeTests -c Release -- --backup-only`. Volitelný další argument je vyhrazená prázdná složka pro výměnu syntetických dat. Spusťte test se stejnou složkou na Windows, Linuxu a znovu na Windows. Test porovnává otisky všech obnovených hodnot. Přepisuje soubory s názvy win a unix v testovací složce. Používá veřejně známé testovací heslo. Nikdy sem nevkládejte skutečná data.
