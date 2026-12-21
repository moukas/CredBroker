using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    static string Wizard(IEnumerable<ResourceView> profiles, ClientView[] clients, string csrf, bool editing)
    {
        var servers = profiles.DistinctBy(p => (p.ServerId, p.Endpoint))
            .OrderBy(p => p.ServerId).Select(p =>
                $"<option value='{H(p.ServerId)}' data-endpoint='{H(p.Endpoint)}'>{H(p.ServerId)}{(string.IsNullOrEmpty(p.Endpoint) ? "" : " · " + H(p.Endpoint))}</option>");
        var paired = clients.Select(c => c.ClientId).Distinct().Order().Select(id => $"<option>{H(id)}</option>");
        return $"""
            <section id="create" class="view" hidden>
            <article class="panel editor wizard">
            <ol id="steps"><li aria-current="step">1 · Server</li><li>2 · Použití</li><li>3 · Údaj</li></ol>
            <form id="wizard" class="stack" autocomplete="off" method="post" enctype="multipart/form-data" action="/manage/create">
            {Hidden(csrf)}
            <div class="phase stack">
              <h2 tabindex="-1">Kam má klient přistupovat?</h2>
              <label>Server<select name="existing"><option value="">＋ Nový server</option>{string.Concat(servers)}</select></label>
              <label id="newServer">Název serveru<input name="server" maxlength="100" required placeholder="Např. GitHub Enterprise"></label>
              <label>Adresa serveru (volitelná)<input name="endpoint" type="url" maxlength="512" placeholder="https://github.example.com">
                <small>Bez hesla a parametrů. Adresa slouží k identifikaci služby.</small></label>
              <div class="pair">
                <label>Název přístupu<input name="display" required maxlength="120" placeholder="Např. Čtení repozitářů"></label>
                <label>Prostředí<select name="environment"><option value="Dev">Vývoj</option><option>Sandbox</option>
                <option>Staging</option><option value="Prod">Produkce</option><option value="ProdAdmin">Produkce · správce</option>
                <option value="LocalTest">Lokální test</option></select></label>
              </div>
              <label>Oprávnění<input name="permissions" required maxlength="512" placeholder="Např. repo:read, issues:write">
              <small>Popište skutečná oprávnění údaje oddělená čárkou. Jejich rozsah určuje poskytovatel.</small></label>
            </div>
            <div class="phase stack" hidden>
              <h2 tabindex="-1">Kdo může údaj použít?</h2>
              <div class="pair">
                <label>Spárovaný klient<select name="client" required>{(clients.Length == 1 ? "" : "<option value=''>Vyberte klienta</option>")}{string.Concat(paired)}</select></label>
                <label>Schválení<select name="approvalMode"><option value="Manual">Ručně</option>
                <option value="Identity">S ověřením identity</option><option value="Auto">Automaticky</option></select></label>
              </div>
              {(clients.Length == 0 ? "<p>Nejdřív spárujte klienta přes ikonu u hodin nebo CLI. Pak obnovte stránku.</p>" : "")}
              <small id="policyNote"></small>
              <label>Předání do procesu<select name="delivery" required>
                <option value="">Vyberte způsob použití</option>
                <option value="custom">Spustit konkrétní program</option>
                <option value="check">Pouze otestovat předání</option>
              </select></label>
              <fieldset id="program" class="stack" hidden disabled>
                <label>Úplná cesta k programu<input name="executable" required maxlength="1024" placeholder="{(OperatingSystem.IsWindows() ? @"C:\Tools\report.exe" : "/usr/local/bin/report")}"></label>
                <label>Pevné argumenty (každý na nový řádek)<textarea rows="3" name="arguments" placeholder="--read-only"></textarea></label>
                <small>Zvolte důvěryhodný program. Argumenty jsou veřejná konfigurace, nepatří do nich hesla ani tokeny.
                {(editing ? "" : "Přidání programu vyžaduje ověření identity v systému.")}</small>
              </fieldset>
              <small id="checkNote" hidden>Test pouze zkontroluje přítomnost proměnných v procesu. Ke službě se nepřipojí.</small>
            </div>
            <div class="phase stack" hidden>
              <h2 tabindex="-1">Uložení do trezoru</h2>
              <div id="review"></div>
              <label>Typ údaje<select name="kind">{KindOptions()}</select></label>
              <small id="variables"></small>
              {CredentialFields()}
              <details><summary>Omezit platnost údaje</summary><label>Platnost v sekundách<input type="number" name="ttl" min="60" max="2592000" placeholder="Bez omezení ze strany brokeru"></label></details>
              <label><input type="checkbox" name="confirm" required value="yes">Zkontroloval jsem klienta, program a pravidla přístupu</label>
            </div>
            <div class="wizardActions"><a href="#profiles" class="button">Zrušit</a>
              <button type="button" id="back" hidden>Zpět</button>
              <button type="button" id="next" class="primary">Pokračovat</button>
              <button type="submit" class="primary" hidden>Uložit přístup</button>
            </div>
            </form></article></section>
            """;
    }
}
