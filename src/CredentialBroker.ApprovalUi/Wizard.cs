using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    static string Wizard(IEnumerable<ResourceView> profiles, ClientView[] clients, string csrf, bool editing)
    {
        var servers = profiles.GroupBy(p => p.ServerId, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key)
            .Select(g =>
            {
                var endpoints = g.Select(p => p.Endpoint).Distinct().ToArray();
                return $"<option value='{H(g.Key)}' data-endpoint='{H(endpoints.Length == 1 ? endpoints[0] : "")}'></option>";
            });
        var ids = clients.Select(c => c.ClientId).Distinct().Order().ToArray();
        return $"""
            <section id="create" class="view" hidden>
            <form id="wizard" autocomplete="off" method="post" enctype="multipart/form-data" action="/manage/create">
            {Hidden(csrf)}
            <article class="panel stack">
              <h2>Jak přístup poznáte v chatu</h2>
              <div class="pair">
                <label>Služba<input list="services" name="server" maxlength="100" required placeholder="Jira"></label>
                <datalist id="services">{string.Concat(servers)}</datalist>
                <label>Prostředí<select name="environment"><option value="Dev">Vývoj</option><option>Sandbox</option>
                <option>Staging</option><option value="Prod">Produkce</option><option value="ProdAdmin">Produkce · správce</option>
                <option value="LocalTest">Lokální test</option></select></label>
              </div>
              <div class="pair">
                <label>Název přístupu<input name="display" required maxlength="120" placeholder="Čtení tiketů"></label>
                <label>Host nebo URL<input name="endpoint" maxlength="512" placeholder="firma.atlassian.net"></label>
              </div>
              <label>K čemu slouží<input name="purpose" maxlength="320" placeholder="Čtení tiketů projektu ABC, bez změn a komentářů"></label>
              <div class="pair">
                <label>Další názvy služby<input name="aliases" maxlength="1024" placeholder="atlassian, firemní jira"></label>
                <label>Oprávnění (scopes)<input name="permissions" maxlength="512" placeholder="read:jira-work, read:user"></label>
              </div>
              <small>Chat tyto údaje uvidí. Vyplňte jen veřejné popisy bez hesel. Názvy a oprávnění oddělte čárkami.</small>
              <div id="review" hidden><b>Příklad žádosti v chatu</b><p id="chatExample"></p></div>
              <h2>Přihlašovací údaj</h2>
              <div class="secretRow">
                <label>Typ<select name="kind">{KindOptions()}</select></label>
                {CredentialFields()}
              </div>
              <small id="variables"></small>
            </article>
            <article class="panel stack">
              <h2>Použití a schvalování</h2>
              <label>Klient<select name="client" required>{(ids.Length == 1 ? "" : "<option value=''>Vyberte klienta</option>")}{string.Concat(ids.Select(id => $"<option>{H(id)}</option>"))}</select></label>
              {(ids.Length == 0 ? "<p>Spárujte klienta přes ikonu u hodin nebo CLI a obnovte stránku.</p>" : "")}
              <label>Schválení<select name="approvalMode"><option value="Manual">Ručně</option>
                <option value="Identity">S ověřením identity</option><option value="Auto">Automaticky</option></select></label>
              <small id="policyNote"></small>
              <label>Předání do procesu<select name="delivery" required>
                <option value="">Vyberte způsob použití</option>
                <option value="custom">Spustit konkrétní program</option>
                <option value="check">Pouze otestovat předání</option>
              </select></label>
              <fieldset id="program" class="stack" hidden disabled>
                <label>Cesta k programu<input name="executable" required maxlength="1024" placeholder="{(OperatingSystem.IsWindows() ? @"C:\Tools\report.exe" : "/usr/local/bin/report")}"></label>
                <label>Argumenty po řádcích<textarea rows="2" name="arguments" placeholder="--read-only"></textarea></label>
                <small>Pouze důvěryhodné programy. Argumenty nesmí obsahovat tajné hodnoty.
                {(editing ? "" : "Nový program vyžaduje ověření identity.")}</small>
              </fieldset>
              <small id="checkNote" hidden>Pouze ověří přítomnost hodnot. Nepřipojí se ke službě.</small>
              <details><summary>Omezit platnost údaje</summary><label>Platnost v sekundách<input type="number" name="ttl" min="60" max="2592000" placeholder="Bez omezení"></label></details>
              <label><input type="checkbox" name="confirm" required value="yes">Potvrzuji přístup pro zvoleného klienta</label>
              <div class="wizardActions"><button type="submit" class="primary">Uložit přístup</button><a href="#profiles" class="button">Zrušit</a></div>
            </article>
            </form></section>
            """;
    }
}
