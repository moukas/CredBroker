# Schvalování přístupů v 0.3.0-rc.1

Při více žádostech pro stejný server potřebuje správce poznat prostředí, rozsah oprávnění a konverzaci ještě před potvrzením. Kontrola proběhla v Edge nad testovacími daty. Uživatelský výzkum s nezávislými účastníky zatím neproběhl.

![Šest žádostí ve frontě a detail vybrané žádosti](images/approve-1280.png)

| Riziko v původním rozhraní | Úprava | Jak ji ověřit |
|---|---|---|
| V dlouhém seznamu se snadno zamění podobné profily | Samostatná fronta a detail, textové štítky prostředí, hledání a řazení | Vyfiltrujte sandbox a zkontrolujte profil i ID konverzace v detailu |
| Správce nepozná, co přesně povoluje | Detail ukazuje program, operaci, způsob předání i délku platnosti. Výchozí volbou je jednorázové povolení | Porovnejte klienta se sdíleným a vyhrazeným tokenem |
| Nové žádosti přeruší rozepsané rozhodnutí | Při obnově zůstane vybraná žádost a rozepsané hodnoty | Změňte platnost a počkejte na automatickou aktualizaci |
| Dvě okna rozhodnou o stejné žádosti | Po prvním rozhodnutí druhé okno vysvětlí konflikt. Další žádost vyžaduje nový výběr | Schvalte v prvním okně a zkuste zamítnout ve druhém |
| Úprava profilu vyžadovala znalost struktury JSON | Běžná pole mají formulář a přípravu změn před uložením. Pokročilý editor zůstává dostupný | V testovacím registru připravte změnu a zkontrolujte výsledný profil |

[Úzké zobrazení při šířce 390 px](images/approve-390.png) skládá frontu a detail pod sebe. Jde o kontrolu rozložení v desktopovém prohlížeči. Správa je dostupná na lokální smyčce počítače.

Před citlivým nasazením zbývá oddělit schvalování od účtu ovládaného agentem a vyzkoušet průchod s reálnými správci včetně ovládání čtečkou obrazovky.
