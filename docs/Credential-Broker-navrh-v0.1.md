# Credential Broker pro LLM agenty

Architektonický návrh v0.1 · 28. 9. 2026 · Windows jako první platforma

Tento dokument je návrh produktu a bezpečnostního modelu. Neobsahuje implementaci. Názvy rozhraní jsou pracovní, příklady představují zamýšlené kontrakty.

## 1. Doporučení

Postavit lokální broker přístupů s MCP rozhraním, správou relací, schvalovací aplikací a řízeným spouštěním procesů. Agent žádá o oprávnění k pojmenovanému prostředku. Broker rozhoduje, jaký konkrétní credential použije a jak jej zpřístupní.

Výchozí zásada: skutečná hodnota tajemství se nevrací do kontextu LLM. Model dostává identifikátor relace, oprávnění, expiraci a výsledky operací. Tajemství smí opustit broker jen definovanou cestou k oprávněnému konzumentovi, například do prostředí nového procesu. Proces může tajemství přečíst a potenciálně vyzradit; toto oddělení není sandbox.

Produkt tvoří tři související funkce:

- **Trezor:** ukládá tokeny, hesla, SSH klíče a dočasná tajemství nebo odkazy na externí trezor.
- **Řízení oprávnění:** rozhoduje kdo, k čemu, jak a do kdy smí získat přístup.
- **Zprostředkování použití:** spustí proces, provede API operaci nebo otevře SSH spojení.

Pro první verzi předpokládáme jednoho uživatele na jednom Windows počítači. Datový model připravíme pro více klientů a projektů. Sdílený týmový server, cloudové agenty a více platforem přidáme později.

## 2. Hranice odpovědnosti a důvěry

LLM, obsah repozitáře, výstupy nástrojů a parametry žádostí jsou nedůvěryhodné vstupy. Pravidla přístupu a identitu cílového prostředí neurčuje text promptu.

Broker chrání před náhodným únikem do chatu, příliš širokým přidělováním credentialů a použitím po skončení brokerem řízeného oprávnění. S vhodnou izolací a konektory omezuje i škody způsobené prompt injection. Nemůže odvolat již provedenou operaci ani odstranit tajemství, které někdo zkopíroval mimo jeho kontrolu.

Rozlišujeme dva profily nasazení:

| Profil | Důvěra | Zamýšlené použití |
|---|---|---|
| Osobní vývoj | Agent a běžné nástroje běží pod účtem uživatele | Lokální dev, pohodlná správa, omezení nechtěných úniků |
| Izolovaný přístup | Agent/worker nemá přístup k souborům, paměti ani administraci brokeru; běží pod oddělenou identitou nebo ve VM | Produkce a nedůvěryhodný kód |

Proces se stejným Windows účtem může mít přístup k datům a procesům téhož uživatele. DPAPI, cesta k executable, ACL pojmenované roury ani PID samy o sobě nevytvoří bezpečnostní hranici mezi dvěma stejně privilegovanými procesy. Lokální administrátor a kompromitované jádro jsou mimo ochranu osobní verze.

Produkční ochranu nelze slíbit, pokud agent zároveň ovládá desktop schvalovatele, jeho přihlašovací prostředky nebo může upravovat broker. V izolovaném profilu musí být schvalovací kanál mimo dosah agenta; citlivé schválení má vyžadovat ověření přítomnosti uživatele. Konkrétní integraci Windows Hello je nutné technicky ověřit, ne považovat obyčejné kliknutí v tray aplikaci za důkaz identity.

## 3. Architektura

```mermaid
flowchart TD
    A[LLM klient] --> M[MCP adaptér]
    M --> B[Broker: identity, pravidla a relace]
    U[Schvalovací aplikace] --> B
    B --> V[Trezor a poskytovatelé]
    B --> E[Izolovaný vykonavatel]
    E --> P[Proces s env]
    E --> S[SSH spojení]
    E --> H[API konektor]
    B --> L[Audit]
```

**MCP adaptér:** tenká vrstva, bez uložených tajemství. Převádí požadavky na interní protokol. Pro místní klienty stdio; mezi adaptérem a brokerem Windows Named Pipes s omezenými ACL a autentizací instance. Samotný název klienta ani MCP session ID není identita.

**Broker Core:** jediná autorita pro registr prostředků, pravidla, schvalování, relace, leases a odvolání. Autorizační kontrola probíhá při každé operaci a znovu těsně před předáním credentialu. Změna pravidel nebo revokace musí zablokovat také čekající úlohy.

**Trezor / providery:** společné rozhraní pro lokální encrypted store a pozdější externí trezor nebo issuer krátkodobých credentialů. Adaptér oznamuje, zda podporuje vydání, obnovu, odvolání, rotaci a jakou má skutečnou maximální dobu platnosti.

**Vykonavatel:** spouští konkrétní nástroje a spravuje jejich životní cyklus. V izolovaném profilu běží workload mimo identitu brokeru. Služba nesmí spouštět agentem zadaný příkaz pod vlastním privilegovaným účtem.

**Schvalovací aplikace:** desktop/tray UI se seznamem relací a čekajících žádostí. Administrátorské API není MCP tool pro agenta. Schválení je navázané na konkrétní neměnnou žádost a přihlášeného schvalovatele.

**Audit:** metadata rozhodnutí a použití; žádné hodnoty tokenů ani hesel. Samostatně eviduje akce brokeru a potvrzené události poskytovatele.

MCP server sám neřeší vstříknutí env do nástrojů jiného hostitele. Musí buď sám vykonat operaci, nebo spolupracovat s lokálním runnerem/rozšířením hostitele. Cloudový LLM klient nemá automaticky přístup k Windows procesu uživatele. Pozdější vzdálená varianta potřebuje párovaného lokálního vykonavatele a autentizovaný kanál.

## 4. Základní datový model

| Entita | Význam a hlavní údaje |
|---|---|
| Principal | Uživatel, registrovaný klient, instance klienta a identita vykonavatele |
| Project | Projekt, schválený workspace, vlastníci, povolené profily; cesta je kontext, nikoliv důkaz identity |
| Resource | Služba, prostředí, endpoint, tenant/repozitář/host, povolené operace a způsob použití |
| Credential | Typ tajemství, provider, vlastník, verze, skutečné scopes, expirace, klasifikace a odkaz na šifrovanou hodnotu |
| Policy | Podmínky přístupu, maximální TTL, schvalování, zakázané režimy a předepsaná izolace |
| Session | Relace konkrétního klienta nad úkolem/projektem; sama nezaručuje přístup ke všem prostředkům |
| AccessRequest | Neměnný požadavek na resource, oprávnění, režim a dobu; důvod je pouze vysvětlení od agenta |
| Grant | Schválený rozsah přístupu, schvalovatel nebo auto-policy, verze pravidel, časové limity |
| Lease | Konkrétní použití/vydání credentialu, vazba na grant, proces/spojení a stav cleanupu |
| Execution | Spuštěný workload, job handle, čas vzniku, identity, pracovní adresář a výsledek |
| AuditEvent | Událost s korelačními ID, časem, rozhodnutím a výsledkem; bez tajných hodnot |

Příklad Resource: `artifactory/prod/releases-reader`, nikoliv obecné „Artifactory heslo“. Další mohou být `ghes/dev/project-a`, `teamcity/staging/build-runner` nebo `ssh/prod/build-host-01`.

Prostředí je autoritativní vlastnost registrovaného prostředku. Když agent napíše `environment=dev` pro produkční endpoint, žádost se odmítne. Stejný credential se nemá sdílet mezi dev a prod; pokud k tomu dojde, nemůže mít v dev slabší ochranu než jeho nejcitlivější oprávnění.

Efektivní oprávnění je průnik identity klienta, pravidel projektu, pravidel prostředku, schváleného grantu a technicky vynutitelných omezení credentialu/transportu. Označení `read-only` se nesmí vydávat za ochranu, pokud proces ve skutečnosti obdrží admin token.

## 5. Relace, souhlas a TTL

Oddělit životnost relace od oprávnění k jednotlivému prostředku. Jedna pracovní relace může mít automatický dev grant a samostatně schválený produkční grant na 15 minut. Produkční schválení nezpřístupní ostatní systémy.

Navržené stavy žádosti: `pending`, `approved`, `denied`, `expired`, `cancelled`. Stavy grantu: `active`, `expired`, `revoked`. Lease dále eviduje `cleanup_pending`, `cleanup_failed` a potvrzení revokace u poskytovatele.

Postup:

1. Klient otevře relaci; identitu broker odvodí z důvěryhodného spojení/párování.
2. Agent požádá o pojmenovaný resource, operace, požadovanou délku a režim.
3. Broker vyhodnotí pravidla. Výsledkem je auto-grant, zamítnutí nebo čekající žádost.
4. Schvalovatel vidí skutečný endpoint, prostředí, identitu klienta, oprávnění, režim a dobu. Volný text od agenta je oddělen jako nedůvěryhodný popis.
5. Schválení se váže na neměnný obsah žádosti. Změna cíle, oprávnění nebo režimu vyžaduje nové rozhodnutí.
6. Agent dostane grant ID. Každé použití broker opět autorizuje; ID samo o sobě nestačí bez správné klientské identity.
7. Expirace nebo revokace blokuje nová použití a zahájí definované ukončení existujících leases.

Navržené počáteční limity, které si uživatel může upravit:

| Prostředí | Schvalování | Grant TTL / maximum | Obnova | Preferované použití |
|---|---|---|---|---|
| Lokální test | Automaticky pro povolený projekt | 4 h / 8 h | Automaticky v mezích relace | Env, izolované testovací prostředí |
| Dev | Automaticky pro registrované resources | 60 min / 4 h | Automaticky v mezích pravidel | Env nebo API konektor |
| Staging | Schválení prvního přístupu; zvolené čtení lze povolit automaticky | 30 min / 60 min | Dle původního souhlasu | API/SSH proxy, omezené env |
| Prod | Výslovné schválení konkrétního rozsahu | 15 min / 30 min | Nové schválení při překročení limitu | API/SSH proxy, skutečně omezená identita |

Časy jsou návrhové výchozí hodnoty, nikoliv technická vlastnost MCP. TTL dočasně uloženého hesla je jiné než TTL grantu.

Efektivní konec lease je nejbližší z expirace relace, grantu, credentialu a limitu pravidla. Pokud provider neumí vytvořit token s tak krátkou expirací, lze omezit použití přes proxy, ale nelze tvrdit, že exportovaný token sám vyprší dřív.

Prod má pevný konec bez neomezeného sliding TTL. Idle timeout je dodatečné zkrácení, nikoliv náhrada absolutního limitu. Hodiny se ukládají v UTC, běžící timeout používá monotónní čas; po suspend/resume se před operací znovu ověří platnost. Po restartu se produkční granty automaticky neobnovují.

Rozpojení MCP klienta může mít krátkou toleranci například 30 sekund. Návrat musí ověřit původní identitu; pouhá znalost session ID neopravňuje k převzetí relace. Délku tolerance lze v produkci nastavit na nulu.

## 6. Způsoby použití credentialů

### 6.1 Token nebo heslo v env nového procesu

Agent požádá o spuštění registrovaného nástroje s grantem. Broker připraví minimální environment a doplní schválené proměnné, například `GH_TOKEN`, pouze do nového procesu. Názvy proměnných jsou součást profilu nástroje. Token se nezapisuje do příkazového řádku, globálního env ani výchozího `.env` souboru.

Windows podporuje předání samostatného environment bloku při vytvoření procesu. Běžný mechanismus nepřepíše env libovolného již běžícího terminálu nebo IDE. Pro existující nástroj je nutné použít wrapper, novou instanci nebo jím podporovaný credential helper. [1]

Součástí lease je celý povolený strom potomků, protože env se může dědit. Pokud je požadován skutečně jediný proces bez potomků, musí to vynutit izolace a profil nástroje, nestačí popisek.

Zákaz env dumpu a maskování známých hodnot snižují nechtěné úniky. Nezabrání programu token zakódovat či poslat po síti. Env režim proto bereme jako předání tajemství danému workloadu. Pro nedůvěryhodné skripty se používá disposable VM/sandbox bez produkčních tokenů.

Povolení `python.exe` nebo `powershell.exe` není omezení na bezpečnou operaci: interpreter může provést libovolný kód. Také schválené CLI může načítat pluginy, Git hooks, konfigurační soubory nebo kód z workspace. Profil musí zahrnovat tyto závislosti; pro produkci preferovat konkrétní API operaci před libovolným CLI.

### 6.2 API konektory

Agent zadá resource a pojmenovanou operaci, například stažení build logu. Broker doplní credential a zavolá cílovou službu. Model získá pouze výsledek.

Pro produkci preferovat typované operace a validační schémata. Obecný HTTP proxy s tokenem musí mít minimálně omezené hosty, porty, cesty, metody, tělo a redirecty. HTTP GET sám o sobě nezaručuje read-only a GraphQL může mutace přenášet jedním endpointem. Je třeba znát sémantiku API.

Cíl je odvozen z registru, nikoli libovolná URL od agenta. Povolené privátní adresy se registrují explicitně, protože interní RE infrastruktura je potřebný cíl. Nejde plošně zakázat všechny privátní IP. Kontroluje se DNS, finální síťový cíl, TLS identita a každý redirect; credential se nesmí přenést na jinou origin.

Revokace zablokuje další brokerované operace. Již dokončený deploy ani dříve stažená data nevrátí zpět. U probíhajícího požadavku se může podařit ukončit spojení, ale nelze automaticky zaručit zrušení serverové operace.

### 6.3 SSH

Preferovaná první podoba je `ssh_execute` / `ssh_open` s brokerem spravovaným spojením. Privátní klíč se nevrací jako text ani jako trvalý soubor. Identita serveru se ověřuje podle schváleného host key nebo CA; žádné automatické vypínání host-key kontroly.

Pro produkční diagnostiku použít účelový účet a serverové omezení oprávnění. Obecný shell je široký přístup; seznam povolených slov v příkazu z něj neudělá read-only rozhraní. Port forwarding, agent forwarding, SFTP a interaktivní shell jsou samostatné capabilities, ve výchozím stavu vypnuté, pokud nejsou potřeba.

Druhá varianta je SSH agent kompatibilní s ověřenou verzí OpenSSH, dostupný přes endpoint konkrétní relace. Klíč zůstává v brokeru a ten povoluje podpisy. Podpisové API samo automaticky nezná cílový server. Skutečné omezení destination vyžaduje podporu příslušného agent protokolu a spolupracujícího SSH klienta; OpenSSH tuto funkci popisuje zvlášť. [4]

Windows OpenSSH, Git for Windows a WSL mají odlišné integrační cesty. Kompatibilitu named pipes/sockets a destination constraints je nutné ověřit pro každou podporovanou kombinaci. Výchozí řešení nespoléhá na globální ssh-agent uživatele, kam by se přidaly všechny klíče.

Pro prostředí s vlastní SSH CA lze později vydávat krátkodobé certifikáty s omezenými principals a options. OpenSSH certifikáty umí interval platnosti a omezení jako forced command. [5] Platnost certifikátu se uplatňuje při autentizaci; její konec sám neukončí již otevřený shell. Broker musí spojení aktivně uzavřít a pro ukončení vzdálených úloh potřebuje také serverovou podporu. Odpojení SSH nezaručuje ukončení daemonizovaného procesu.

### 6.4 Dočasný soubor

Kompatibilitní fallback pro programy vyžadující credential file. Výslovně povolený profil, omezené ACL, adresář mimo workspace a zdrojové řízení, úklid po lease a při startu brokeru. Mazání souboru neznamená odvolání credentialu ani garantované odstranění všech kopií ze SSD, dumpů a záloh. V produkci ve výchozím stavu zakázáno.

## 7. Dočasná hesla a lokální testy

Namespace například `local/<project>/<run-id>/database-password`. Tajemství má vlastníka, test run, čas vytvoření, expiraci, verzi, oprávněné konzumenty a cleanup policy.

Preferovaná operace `secret_generate` vytvoří kryptograficky náhodné heslo uvnitř brokeru a vrátí referenci. Stejnou referenci lze předat lokální databázi i testům, aniž by heslo prošlo kontextem modelu. Pro import existujícího hesla použít UI nebo zabezpečený vstup CLI, nikoliv běžný MCP argument s plaintextem.

Výchozí TTL například 24 hodin, automatický úklid po skončení test runu, horní limit sedm dní. Rozlišit dočasné credentialy pouze v paměti a dočasné credentialy uložené šifrovaně, které musí přežít restart.

**Expirace záznamu v trezoru nezmění heslo v databázi.** Úplné zneplatnění vyžaduje provisioner, který účet zruší/otočí heslo, nebo odstranění celého disposable prostředí. Není-li provisioner k dispozici, UI jasně ukáže „expirovalo v brokeru; cílové heslo může stále fungovat“.

Při mazání nesmí broker zapomenout na účet, který ještě musí zrušit. Nejdřív zakáže nové použití, poté provede cleanup a až nakonec odstraní příslušný materiál. Selhání cleanupu má retry, viditelný stav a audit. Tajemství nelze sdílet do jiného projektu jen znalostí jeho ID.

## 8. Navržené MCP rozhraní

| Tool | Účel | Co vrací |
|---|---|---|
| `resources_list` | Nabídka prostředků viditelných danému klientovi | Metadata, požadavky na souhlas |
| `session_open` | Zahájit pracovní relaci | Session ID a limity |
| `access_request` | Požádat o přístup | Grant nebo stav pending/denied a request ID |
| `access_status` | Stav žádosti a platnosti přístupu | Rozsah, čas, režim revokace |
| `process_run` | Spustit nástroj přes runner | Execution ID, stav, později výstup |
| `execution_status` | Získat omezený výstup a stav procesu | Exit code, redigovaný výstup |
| `api_execute` | Zavolat definovanou operaci konektoru | Povolená část odpovědi |
| `ssh_execute` | Spustit SSH operaci v povoleném profilu | Stav a výstup |
| `secret_generate` | Vygenerovat heslo pro lokální test | Secret reference a expiraci |
| `access_release` | Uvolnit grant/lease | Stav úklidu |
| `session_close` | Ukončit celou vlastní relaci | Stav úklidu jejích leases |

Agent nemá `get_secret`, `approve`, změnu produkčních policies ani export trezoru. Přidělené ID je reference, nikoliv samostatný bearer token. Interní capability, pokud je nutná pro runner, je krátkodobá, svázaná s identitou a nepředává se modelem jako běžný text.

Ilustrační kontrakt žádosti:

```json
{
  "session_id": "session-reference",
  "resource_id": "artifactory/prod/releases-reader",
  "operations": ["artifact.read"],
  "requested_ttl_seconds": 900,
  "delivery": "api_connector",
  "reason": "Ověření publikované verze"
}
```

Vrácené metadata mají vedle expirace uvádět `effective_permissions`, `enforcement_mode`, `credential_expires_at`, `revocation_guarantee` a případná omezení. Agent tak ví, zda se odvolává proxy přístup, nebo byl credential exportován do procesu.

Schvalování je asynchronní: pending odpověď uvolní MCP volání. Klient může dostat událost nebo stav přiměřeně pollovat. UI není závislé na tom, zda konkrétní MCP host podporuje elicitation. Opakování stejného requestu s idempotency key nevytvoří další dialog ani druhý grant; klíč se váže na principal a hash obsahu.

Pro dlouhé úlohy používat execution ID a stránkovaný/omezený výstup. Nevracet celé neomezené logy do kontextu LLM.

Autentizace k brokeru a credentialy pro cílové služby jsou oddělené. Pokud později přibude HTTP MCP, použije standardní autorizační mechanismus MCP a token určený brokeru. Příchozí autentizační token se nepřeposílá například do GHES. Zákaz token passthrough v MCP se týká této záměny; neznamená zákaz řízeného použití samostatně spravovaného downstream credentialu. [6][7]

## 9. Uživatelské rozhraní

Hlavní obrazovka má aktivní relace, čekající žádosti, registr prostředků a audit. U relace je klient, projekt, prostředí, přístupy, počet procesů/spojení, zbývající čas a tlačítko „Ukončit přístup“.

Schvalovací karta například:

> Klient: registrovaný lokální agent · Projekt: Release Tools
>
> Prostředek: produkční Artifactory, releases repository
>
> Oprávnění: čtení artefaktů · Platnost: 15 minut
>
> Provedení: API konektor, token neopustí broker
>
> Po odvolání: broker zastaví nové požadavky; již stažená data zůstávají dostupná

Možnosti: schválit jednorázové použití, schválit do uvedeného času, zkrátit dobu, odmítnout. Jednorázové oprávnění se spotřebuje atomicky, aby dva souběžné požadavky neprošly stejným grantem.

Jedno schválení může pokrýt předem vymezenou sadu prostředků pro konkrétní úkol, například produkční logy z TeamCity a SSH diagnostiku jednoho hostu. Nesmí to být implicitní „všechna produkce“. Prod write/deploy lze podle pravidel schvalovat po operaci i uvnitř aktivní relace; destruktivní operace nemají automaticky vyplývat z obecného přístupu.

Globální nouzové tlačítko ukončí brokerované přístupy a spustí revokaci providerů. UI odděleně hlásí, co je skutečně zastavené a co čeká na vzdálenou revokaci.

## 10. Windows a přenositelnost

Navržený stack: C#/.NET pro broker, MCP adaptér, CLI a integrační rozhraní; aktuální podporovanou LTS verzi a SDK vybrat při implementaci. Desktop UI lze připravit v Avalonia, pokud je multiplatformnost prioritou. Výběr konkrétního frameworku není podmínkou architektury.

| Oblast | Windows první verze | Pozdější platformy |
|---|---|---|
| Lokální IPC | Named Pipes, ACL, autentizace instance | Unix domain socket a peer credentials |
| Ochrana hlavního klíče | DPAPI pod vlastníkem brokeru / službou s řádně spravovaným profilem | Keychain nebo Secret Service podle platformy |
| Metadata | SQLite, přístup pouze brokeru | Stejný formát |
| Tajemství | Envelope encryption s ověřovaným šifrováním; master key chráněný OS | Vyměnitelný key protector |
| Správa procesů | Windows Job Objects | Vlastní supervisor, na Linuxu dle potřeby cgroups |
| Skutečná izolace | Oddělené identity, sandbox/VM podle profilu | Platformně specifické sandboxy |
| Desktop | Tray a správa přístupů | Přenositelná UI vrstva |

V osobním profilu lze vše provozovat pod uživatelem; v izolovaném profilu broker běží jako oddělená služba s minimálními právy. Workloady se nikdy nespouštějí jako tato služba. DPAPI chrání data podle účtu nebo počítače; zvolit ochranu identity brokeru a neprohlašovat machine scope za omezení pouze na jednoho uživatele. [3]

Runner vytvoří proces pozastavený, zařadí ho do Job Object, nastaví limity a až poté povolí běh. Nepovolí breakaway, job handle se nedědí do workloadu. Kill-on-close podporuje úklid při pádu vlastníka handle; Job Object není plnohodnotný bezpečnostní sandbox. [2]

Procesy identifikovat pomocí vlastních handles a času vytvoření, nikoli jen PID, které se může znovu použít. Rozhodnutí závislá na cestách musí řešit symlinky/junctions, změny souboru mezi kontrolou a spuštěním a načítání dalšího kódu.

Šifrování navrhnout přes standardní knihovny; vlastní kryptografický formát omezit na nezbytné verzované obálky. Každý záznam má vlastní nonce a autentizovaná metadata. Plaintext nesmí končit v SQLite WAL, crash reportech ani telemetry. Minimalizovat dobu v paměti; v managed runtime neslibovat dokonalé vymazání všech kopií.

Záloha DPAPI chráněné databáze sama nemusí stačit pro přesun na nový počítač. Navrhnout explicitní šifrovaný export/obnovu přes UI nebo použít externí trezor. Obnova přinese credentialy a metadata, nikoliv aktivní produkční granty.

## 11. Revokace a skutečné záruky

| Režim | Co umí broker při expiraci | Co samo nezaručuje |
|---|---|---|
| API konektor | Odmítnout nové operace, zavřít vlastní spojení | Vrácení již provedené změny |
| Brokerované SSH | Uzavřít session, zakázat nová spojení | Ukončení všech vzdálených/background procesů |
| SSH agent | Odmítnout nové podpisy | Zánik již autentizovaných SSH spojení |
| Env se statickým tokenem | Zastavit řízené procesy, blokovat další vydání | Zneplatnění uniklé kopie tokenu |
| Provider s revokací | Vyžádat revokaci a zaznamenat potvrzení | Okamžité prosazení všude, pokud provider má prodlevu |
| SSH certifikát | Omezit nové autentizace dobou platnosti | Ukončení existujícího shellu při expiraci |
| Dočasné heslo | Zakázat vydání, spustit provisioner cleanup | Změnu hesla v cíli pouhým smazáním z trezoru |

Produkční env režim povolit jen jako vědomou výjimku pro odpovídající izolaci a skutečně omezený credential. Pouhé přepsání admin tokenu do proměnné s názvem READ_ONLY nic neomezuje.

## 12. Audit, obnova a chybové stavy

Audit obsahuje uživatele/klienta, projekt, resource, prostředí, rozhodnutí, policy version, scope, režim předání, časy, execution/lease ID a výsledek. Argumenty a výstupy se standardně neukládají celé: mohou obsahovat tajemství nebo citlivá data i bez autentizačního tokenu.

Při env předání broker zná vydání a životní cyklus procesu, nikoliv každou API operaci, kterou proces provedl. Detailní audit vyžaduje konektor nebo korelaci se serverovými logy. Redakce známých tokenů je pomocná kontrola; nechrání před všemi zakódovanými úniky.

| Událost | Požadované chování |
|---|---|
| Není dostupné schvalovací UI | Dev pokračuje podle policy, prod žádost čeká nebo vyprší |
| Broker spadne | Runner/OS ukončí řízené procesy dle kontraktu; po restartu se řeší osiřelé leases |
| Provider revokace neodpovídá | Lokálně zablokovat použití, stav cleanup pending, retry a viditelné upozornění |
| Selže produkční audit před operací | Fail closed, žádné nové citlivé použití |
| Změní se prostředek nebo policy | Přehodnotit/odvolat dotčené granty; žádná tichá eskalace |
| Skončí lease během uploadu/deploye | Řídit se předem schváleným limitem operace; žádné automatické neomezené prod prodloužení |
| Současně přijde revoke a execute | Atomicky rozhodnout o přijetí; čekající operace musí znovu ověřit grant před použitím |

Pro první verzi je audit lokální a není odolný vůči administrátorovi počítače. Později export do vzdáleného append-only úložiště; samotný hash chain bez externího ukotvení neřeší všechny manipulace.

## 13. Rozšíření a integrace

Rozhraní oddělit na SecretProvider, CredentialIssuer, TransportAdapter, ExecutionBackend, ApprovalProvider, KeyProtector a AuditSink. Rozšíření mají deklarovat capabilities a revokační omezení. Nespouštět libovolné pluginy v procesu s přístupem ke všem tajemstvím; nedůvěryhodné adaptéry oddělit a zpřístupnit jim pouze potřebný credential.

Pro RE použití jsou kandidáty GHES, TeamCity, Artifactory a SSH build hosté; vCenter později. Přesná scopes, TTL a revokace se ověří proti verzím konkrétních instalací. Nelze předem předpokládat jednotnou podporu dynamických tokenů.

U týmové verze přidat centrální identity, role schvalovatelů, oddělení správců a uživatelů, vzdálený audit a externí trezor. U cloudových agentů párovaný runner; klientská autentizace k brokeru je oddělená od autorizace cílové operace.

## 14. Fáze realizace

| Fáze | Obsah | Podmínka dokončení |
|---|---|---|
| Ověření návrhu | Windows env, Job Objects, důvěryhodné párování, SSH kompatibilita a schvalovací hranice | Známe skutečné záruky každého režimu |
| Osobní Windows MVP | Lokální trezor, stdio MCP, sessions/grants/leases, dev auto-policy, schvalovací UI, env runner, dočasná hesla, audit | Celý scénář funguje včetně expirace, restartu a revokace; deklarovaný osobní profil |
| Řízené vzdálené operace | SSH proxy a jeden typovaný API konektor, oddělený worker | Tajemství nejde do LLM a scope je skutečně vynucen |
| Produkční profil | Důvěryhodné schvalování, izolace agenta, fail-closed chování, provider revokace a bezpečnostní revize | Žádný slib produkční izolace založený pouze na same-user procesu |
| Rozšíření | SSH agent/certifikáty, další providery, externí trezor, Linux/macOS, remote runner | Ověřená kompatibilita a stejný význam pravidel na každé platformě |

Produkci lze v osobním MVP evidovat a předvést její schvalovací workflow, ale není správné ji tím automaticky prohlásit za bezpečně izolovanou. Pro první užitečný výsledek prioritizovat env runner a dočasná hesla; pro první důvěryhodné produkční použití typovaný read-only konektor.

## 15. Přijímací scénáře pro budoucí implementaci

1. Dev token se použije bez dialogu pouze pro registrovaný projekt a resource.
2. Změna `environment` na dev nezpřístupní produkční resource.
3. Agent požádá o prod na 15 minut; před schválením žádná operace neproběhne.
4. Kopie session/grant ID v jiném klientovi nepřinese oprávnění.
5. Po revoke se nepoužije ani čekající operace a zastaví se definované běžící leases.
6. Env se objeví v určeném workloadu a povolených potomcích, nikoliv v globálním env nebo odpovědi MCP.
7. Pád brokeru/runneru a restart nezpůsobí tiché pokračování produkčního přístupu.
8. Změna času a suspend/resume neprodlouží grant.
9. SSH s jiným host key neprojde a zakázané forwarding capabilities jsou skutečně blokované.
10. Smazání dočasného hesla nepředstírá zrušení vzdáleného účtu; selhání provisioneru je viditelné.
11. Proxy neodešle credential na cizí redirect nebo podvržený endpoint.
12. Read-only profil nedovolí write operaci ani při použití sdíleného API endpointu.
13. Agent nemůže upravit policy nebo schválit vlastní produkční žádost přes administrátorské rozhraní.
14. Běžný log ani diagnostika neobsahuje plaintext secret; redakce se neprezentuje jako úplná ochrana proti škodlivému workloadu.

## 16. Doporučená výchozí rozhodnutí

Windows first, lokální broker a stdio MCP, C#/.NET s odděleným OS backendem. Agent žádá o capabilities nad resources; nemá čtení tajemství. Dev automaticky jen v explicitně povoleném rozsahu. Prod má krátký konkrétní grant a preferuje brokerované operace. Statická tajemství lze uložit, ale krátkodobost přístupu se nesmí zaměňovat s jejich skutečnou expirací. UI vždy uvádí, co při odvolání broker opravdu dokáže zastavit.

## Technické zdroje

Zdroje ověřeny 28. 9. 2026. Popisují technické možnosti a omezení; navržená produktová architektura, TTL a rozhraní jsou návrhem tohoto dokumentu.

1. Microsoft: [Changing Environment Variables](https://learn.microsoft.com/en-us/windows/win32/procthread/changing-environment-variables) — samostatný environment nového procesu.
2. Microsoft: [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects) — řízení skupin procesů a kill-on-close.
3. Microsoft: [CryptProtectData](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata) — ochrana dat pomocí DPAPI a význam uživatelského/machine scope.
4. OpenSSH: [Agent restriction](https://www.openssh.org/agent-restrict.html) — destination constraints a spolupráce SSH klienta.
5. OpenBSD: [ssh-keygen](https://man.openbsd.org/ssh-keygen) — SSH certifikáty, platnost a options.
6. MCP: [Authorization, specifikace 2025-11-25](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization) — oddělení autorizačních tokenů pro MCP a downstream služby.
7. MCP: [Security Best Practices](https://modelcontextprotocol.io/docs/tutorials/security/security_best_practices) — token passthrough, SSRF a práce se stavem/autorizací.
