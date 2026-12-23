using static CredentialBroker.Contracts.UiLanguage;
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
              <h2>{T("Jak přístup poznáte v chatu")}</h2>
              <div class="pair">
                <label>{T("Služba")}<input list="services" name="server" maxlength="100" required placeholder="Jira"></label>
                <datalist id="services">{string.Concat(servers)}</datalist>
                <label>{T("Prostředí")}<select name="environment"><option value="Dev">{T("Vývoj")}</option><option>Sandbox</option>
                <option>Staging</option><option value="Prod">{T("Produkce")}</option><option value="ProdAdmin">{T("Produkce · správce")}</option>
                <option value="LocalTest">{T("Lokální test")}</option></select></label>
              </div>
              <div class="pair">
                <label>{T("Název přístupu")}<input name="display" required maxlength="120" placeholder="{T("Čtení tiketů")}"></label>
                <label>{T("Host nebo URL")}<input name="endpoint" maxlength="512" placeholder="firma.atlassian.net"></label>
              </div>
              <label>{T("K čemu slouží")}<input name="purpose" maxlength="320" placeholder="{T("Čtení tiketů projektu ABC, bez změn a komentářů")}"></label>
              <div class="pair">
                <label>{T("Další názvy služby")}<input name="aliases" maxlength="1024" placeholder="{T("atlassian, firemní jira")}"></label>
                <label>{T("Oprávnění (scopes)")}<input name="permissions" maxlength="512" placeholder="read:jira-work, read:user"></label>
              </div>
              <small>{T("Chat tyto údaje uvidí. Vyplňte jen veřejné popisy bez hesel. Názvy a oprávnění oddělte čárkami.")}</small>
              <div id="review" hidden><b>{T("Příklad žádosti v chatu")}</b><p id="chatExample"></p></div>
              <h2>{T("Přihlašovací údaj")}</h2>
              <div class="secretRow">
                <label>{T("Typ")}<select name="kind">{KindOptions()}</select></label>
                {CredentialFields()}
              </div>
              <small id="variables"></small>
            </article>
            <article class="panel stack">
              <h2>{T("Použití a schvalování")}</h2>
              <label>{T("Klient")}<select name="client" required>{(ids.Length == 1 ? "" : $"<option value=''>{T("Vyberte klienta")}</option>")}{string.Concat(ids.Select(id => $"<option>{H(id)}</option>"))}</select></label>
              {(ids.Length == 0 ? $"<p>{T("Spárujte klienta přes ikonu u hodin nebo CLI a obnovte stránku.")}</p>" : "")}
              <label>{T("Schválení")}<select name="approvalMode"><option value="Manual">{T("Ručně")}</option>
                <option value="Identity">{T("S ověřením identity")}</option><option value="Auto">{T("Automaticky")}</option></select></label>
              <small id="policyNote"></small>
              <label>{T("Způsob použití")}<select name="delivery" required>
                <option value="">{T("Vyberte způsob použití")}</option>
                <option value="teamcity.builds.latest">{T("TeamCity · poslední dokončený build")}</option>
                <option value="jira.issue.status">{T("Jira · stav úkolu")}</option>
                <option value="ssh.agent">{B("SSH · sdílený agent pro Git, SCP a terminál", "SSH · shared agent for Git, SCP and terminal")}</option>
                <option value="ssh.exec">{B("SSH · pevný příkaz", "SSH · fixed command")}</option>
                <option value="custom">{T("Spustit konkrétní program")}</option>
                <option value="check">{T("Pouze otestovat předání")}</option>
              </select></label>
              <fieldset id="sshSettings" class="stack" hidden disabled>
                <label>{B("Uživatel SSH", "SSH user")}<input name="sshUser" required maxlength="80"></label>
                <label>{B("Ověřený otisk serveru", "Verified host fingerprint")}<input name="fingerprint" required placeholder="SHA256:…" maxlength="50"></label>
                <small id="agentNote" hidden>{B("Po ověření mohou místní procesy stejného účtu až 5 minut otevírat relace pro tohoto uživatele a klíč serveru. Platí oprávnění vzdáleného účtu včetně shellu. Odvolání nezavře navázané relace.", "After verification, local processes under your account can open sessions for this user and host key for up to 5 minutes. Remote account permissions include shell access. Revocation leaves existing sessions open.")}</small>
                <label id="sshFixed">{B("Pevný vzdálený příkaz", "Fixed remote command")}<input name="sshCommand" required maxlength="512" placeholder="hostname"></label>
                <small>{B("Ověřte otisk nezávislou cestou. Příkaz je veřejný, nesmí obsahovat tajné údaje.", "Verify the fingerprint independently. Keep secrets out of the public command.")}</small>
              </fieldset>
              <fieldset id="connector" class="stack" hidden disabled>
                <label><span id="targetName"></span><input name="apiTarget" maxlength="128" required></label>
                <small>{T("Pouze čtení. Broker vrací ID a stav. Cílová služba musí podporovat HTTPS a Bearer.")}</small>
                <fieldset id="oauthSettings" class="stack" hidden disabled>
                  <label>{T("Adresa pro vydání tokenu")}<input type="url" required name="tokenEndpoint" placeholder="https://login.example.org/token"></label>
                  <label>{T("Požadované rozsahy OAuth")}<input name="oauthScope" maxlength="512"></label>
                  <fieldset id="refreshSettings" class="stack" hidden disabled>
                    <label>{T("ID veřejného klienta")}<input name="publicClient" maxlength="200" required></label>
                    <label>{T("Adresa pro odvolání tokenu (volitelná)")}<input type="url" name="revocationEndpoint" placeholder="https://login.example.org/revoke"></label>
                  </fieldset>
                </fieldset>
              </fieldset>
              <fieldset id="program" class="stack" hidden disabled>
                <label>{T("Cesta k programu")}<input name="executable" required maxlength="1024" placeholder="{(OperatingSystem.IsWindows() ? @"C:\Tools\report.exe" : "/usr/local/bin/report")}"></label>
                <label><input type="checkbox" name="restricted" value="yes">{B("Omezit proces podle možností systému", "Restrict the process using OS controls")}</label>
                <small>{B("Windows omezí zápis. Linux a macOS navíc omezí síť a přístup k souborům.", "Windows limits writes. Linux and macOS also restrict networking and file access.")}</small>
                <label>{T("Argumenty po řádcích")}<textarea rows="2" name="arguments" placeholder="--read-only"></textarea></label>
                <small>{T("Pouze důvěryhodné programy. Argumenty nesmí obsahovat tajné hodnoty.")}
                {(editing ? "" : T("Nový program vyžaduje ověření identity."))}</small>
              </fieldset>
              <small id="checkNote" hidden>{T("Pouze ověří přítomnost hodnot. Nepřipojí se ke službě.")}</small>
              <label>{T("Platnost do (volitelná)")}<input type="datetime-local" name="expiry"><small>{T("U certifikátů a JWT se použije dřívější zadaná nebo zjištěná platnost.")}</small></label>
              <label><input type="checkbox" name="confirm" required value="yes">{T("Potvrzuji přístup pro zvoleného klienta")}</label>
              <div class="wizardActions"><button type="submit" class="primary">{T("Uložit přístup")}</button><a href="#profiles" class="button">{T("Zrušit")}</a></div>
            </article>
            </form></section>
            """;
    }
}
