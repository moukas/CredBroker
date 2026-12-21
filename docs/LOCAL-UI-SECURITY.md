# Zabezpečení lokální správy CredBrokeru

## Implementovaný osobní režim

Běžné spuštění používá desktopové okno s nativním zadáváním hodnot. Windows používá WebView2, Linux WebKitGTK přes Python GI a macOS experimentální WKWebView přes Swift. Poslední varianta vyžaduje ověření na Macu. [Nastavení ověřování](APPROVALS.md) se vynucuje v brokeru. Pro ruční měření použijte **Otestovat ověření**. Automatické testy nenahrazují fyzické potvrzení.

- Vykreslování a obsluha formulářů probíhá lokálně bez TCP listeneru. Výjimkou je explicitní testovací režim `--test-http` s `CB_TEST_HTTP=1` a samostatným `CB_HOME` určený pro syntetická data. Nepoužívejte jej na skutečném trezoru.
- Administrace a veřejné RPC používají oddělené TLS kanály nad pojmenovanými rourami nebo unixovými sockety. Broker generuje certifikáty při startu. Na Windows mají vlastní neexportovatelné podpisové klíče CNG, které broker při řádném ukončení smaže. Při násilném ukončení může zůstat osiřelý klíč. Systémové úložiště důvěry se nemění.
- Klient ověří otisk před odesláním RPC. Pro administraci se navíc ověřuje HMAC otisku pomocí správního tokenu. Tray předává token potomkům přes přesměrovaný standardní vstup. Klienti se autentizují spárovaným tokenem uvnitř TLS. Jde o serverové TLS s aplikační autentizací klientů. Veřejný otisk závisí na integritě místního adresáře. Chraňte jej proti zápisu jinými procesy.
- Zatím chybí produkční izolace služby a agenta, vzájemné ověření samostatnými klientskými certifikáty a dlouhodobá vazba veřejného klíče na párování. Software běžící pod stejným účtem zůstává součástí důvěryhodného prostředí. Správa nechrání před kompromitovaným účtem.

## Původní návrh a rozbor rizik

Stav k revizi `04b26e8` je popsán níže. Změny jsou návrh pro Windows jako první platformu. Navazují na [model hrozeb](THREAT-MODEL.md).

## Rozhodnutí

Pro běžnou instalaci navrhuji správu otevíranou z tray ve WebView2, bez HTTP listeneru a bez zápisu do systémových úložišť důvěry. HTML, CSS a JavaScript lze z velké části zachovat. Citlivé vstupy a potvrzení operací budou v nativním okně. Broker zůstane jediným místem, které vydává oprávnění.

## Výchozí stav před úpravami

| Místo | Zjištění | Dopad |
|---|---|---|
| [ApprovalUi](../src/CredentialBroker.ApprovalUi/Program.cs) | Kestrel na HTTP 127.0.0.1. GET vrací stránku s CSRF tokenem, frontu a expirace bez přihlášení. POST ověřuje Host, Origin a CSRF. | Jiný místní proces s přístupem k portu může číst metadata. U operací bez další kontroly identity chybí důkaz, že žádost potvrdil člověk. |
| [Formuláře](../src/CredentialBroker.ApprovalUi/dashboard.js) | Ruční heslo, vybraný úsek souboru nebo vybraný soubor .env procházejí webovou vrstvou. | Citlivá data jsou dostupná prohlížeči a webovému backendu. Heslo generované uvnitř brokeru touto cestou neprochází. |
| [Lokální RPC](../src/CredentialBroker.Transport/LocalRpc.cs) | JSON obsahuje autentizační token a parametry. Named pipe na serveru omezuje účet, na Unixu platí přístupová práva socketu. | Klient před odesláním údajů kryptograficky neověřuje konkrétní instanci brokeru. |
| [Tray](../scripts/packaging/runtime/tray.ps1) | Předává správní token prostředím a načítá frontu přes HTTP. | Při vypnutí webu je nutné převést i notifikace, párování, odkazy a kontrolu připravenosti na IPC. |

Jde o kontrolu zdrojového kódu. Zjištění neprokazují, že někdo získal heslo nebo zneužil přístup.

## Certifikáty a kolize

1. Dva certifikáty se stejným jménem mohou existovat současně. Server vybere svůj certifikát. Při správě vlastních záznamů je třeba použít přesnou identitu certifikátu, například SHA-256 otisk DER. Nikdy neodstraňovat certifikáty podle názvu localhost.
2. Ověření DNS jména či IP v HTTPS samo nerozliší aplikaci a port. Jiná služba s platným certifikátem pro stejnou adresu může prohlížeči také připadat důvěryhodná. Obsazený port musí být důvodem k zastavení startu bez otevření cizí stránky. Cookies stejného hostitele navíc nemají izolaci podle portu. Viz [RFC 9525](https://www.rfc-editor.org/rfc/rfc9525.html) a [RFC 6265 §8.5](https://www.rfc-editor.org/rfc/rfc6265.html#section-8.5).
3. Únik běžného koncového klíče sám o sobě nedává oprávnění vydávat certifikáty pro libovolné weby. U vlastní důvěryhodné CA je dopad podstatně širší. Na vynucení všech omezení certifikátu přímo v úložišti kořenů nelze univerzálně spoléhat podle [RFC 5280 §6.2](https://www.rfc-editor.org/rfc/rfc5280.html#section-6.2).
4. [TPM](https://learn.microsoft.com/en-us/windows-server/identity/ad-ds/manage/component-updates/tpm-key-attestation) může chránit neexportovatelný klíč. Stále je nutné omezit, kdo ho smí použít. Pro lokální zobrazení UI žádný takový dlouhodobý klíč nepotřebujeme.

## Cílový tok

1. Podepsaná desktopová aplikace spustí tray a otevře samostatný profil WebView2 bez rozšíření. Použije lokální virtuální původ, například `https://credbroker.invalid`, s obsahem z chráněné instalace. Chybějící prostředek vrátí lokální chybu. Zablokuje síťové požadavky, cizí navigace, rámce, stahování, nová okna a nepotřebná oprávnění. Zachová restriktivní CSP. Viz [lokální obsah](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/working-with-local-content) a [doporučení Microsoftu](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/security).
2. JavaScript posílá pouze definované zprávy jako výběr žádosti podle ID. Host kontroluje přesný původ hlavního dokumentu, schéma, velikost a stav relace. Neposkytne obecnou metodu pro volání RPC, čtení cest ani spouštění programů. Všechna metadata od agenta jsou nedůvěryhodná. WebView nikdy nedostane správní token.
3. Nativní dialog načte aktuální údaje přímo od brokeru. Zobrazí aplikaci, konverzaci, profil, prostředí, program, účel a dobu použití. Při importu člověk vybere soubor. Nativní část z něj vybere hodnotu a předá ji brokeru. Pro ruční vstup vypnout logování obsahu a omezit životnost kopií v paměti. Při generování vznikne heslo v brokeru.
4. Broker ověří oprávnění, aktuální revizi a platnost žádosti. Jednorázové potvrzení je vázané na ID a konkrétní parametry operace. Změna parametrů nebo opakování vyžaduje nové rozhodnutí. Schválení zápisu nedává přístup k použití. Ponechat stávající pravidla pro automatiku v povolených prostředích. U citlivých operací zachovat samostatné systémové ověření, při nedostupnosti odmítnout. Zamknout správu při uzamčení OS, po nečinnosti a po ztrátě spojení.
5. Tray dostává přes IPC minimální metadata a počty. Kliknutí otevře detail podle ID. Při odpojení zobrazí nedostupnost. Žádné automatické přepnutí na HTTP.

## Důvěra mezi procesy

Pro osobní instalaci může důvěryhodný spouštěč propojit broker a správu zděděnými anonymními kanály. Přes ně předá pouze konkrétním potomkům jednorázové údaje pro navázání spojení. Ostatní procesy včetně WebView a pracovních skriptů nesmějí zdědit příslušné handly. Odstranit sdílený správní token z prostředí tray a UI. Samostatně vyřešit autorizaci CLI, aby se z něj nestala cesta kolem potvrzení.

Při použití pojmenovaných kanálů navrhuji [SslStream](https://learn.microsoft.com/en-us/dotnet/api/system.net.security.sslstream) s oboustranným ověřením nad existujícím proudem. Pro správu lze vygenerovat identity na dobu běhu, předat důvěryhodnou identitu protistrany odděleným kanálem a ověřovat ji pouze uvnitř aplikace. Ověřit i roli, účel a životnost. Při chybě ukončit spojení před odesláním RPC. Nikdy nepřebírat důvěru při prvním kontaktu z neověřené pipe. Ověřit kompatibilitu zvoleného TLS poskytovatele s dočasnými klíči na každém OS.

Nezávisle spouštěné MCP a CLI potřebují při párování vlastní dlouhodobou vazbu na identitu brokeru s ověřenou obnovou. Při změně klíče bez prokázané návaznosti vyžádat nové párování. Uložit jen aplikační důvěru. Oddělit veřejná a správní oprávnění. Starší klienty při přechodu aktualizovat nebo odmítnout.

## Hranice ochrany

[CurrentUserOnly](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions) ověřuje účet a na Windows úroveň zvýšení oprávnění. [DPAPI](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata) běžně dovoluje dešifrování se stejnou přihlašovací identitou. Samotné šifrování IPC neizoluje programy běžící pod stejným účtem.

Pokud má být agent schopný spouštět libovolný kód a přitom nesmí ovládat správu, vyžaduje produkční režim jinou bezpečnostní hranici. Oddělit účet služby vlastnící trezor, interaktivní správu a izolovaný účet nebo sandbox agenta. Chránit programy, konfiguraci a skripty proti změnám agentem. Nepouštět agentovy skripty pod identitou služby. Přímé předání hodnoty do prostředí dovoluje cílovému programu hodnotu zkopírovat. Pro nejcitlivější integrace preferovat úzce vymezenou operaci přímo v důvěryhodném konektoru.

## Pořadí dodávky a kritéria přijetí

1. Uzavřít dnešní administraci. Do migrace web povolit jen výslovně v testovacím režimu. Před vypnutím připravit funkční tray, párování a schvalování přes nový kanál. Ověřit, že běžný start neotevře žádný TCP port a nezasáhne do cizího certifikátu ani služby.
2. Ověřit prototyp WebView2 s aktuálním dashboardem, českým UI, aktualizací fronty, zamykáním, přímým otevřením žádosti a nativním importem. Otestovat odmítnutí zpráv z rámce, cizího původu a neznámých metod. Syntetická hodnota nesmí být v DOM, komunikaci WebView, logu ani argumentech procesu.
3. Otestovat nedůvěryhodnou protistranu, chybnou roli, restart, opakované potvrzení, změnu profilu během schvalování a obnovu párování. Ověřit, že před ověřením protistrany neodejde heslo ani správní token. Zachovat izolaci konverzací a ověřit správné hodnoty v povoleném procesu.
4. Produkční profil vydat až po testu z nezávislého účtu agenta. Ověřit nepřístupnost trezoru, správy, instalačních souborů a chráněných skriptů. Pro Linux a macOS ověřit stejný kontrakt nativního hostitele samostatně. Do té doby komunikovat rozdíly v podpoře.

Pokud je nezbytná správa v běžném prohlížeči, posuzovat ji jako samostatný režim s vyhrazeným názvem, firemním certifikátem, autentizací a nativním potvrzením. Nepovolovat výjimky pro nedůvěryhodné certifikáty. Žádné vytváření vlastní systémově důvěryhodné CA.
