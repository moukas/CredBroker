using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    static string ProposalDetail(PendingRequestView r, string csrf)
    {
        var p = r.Proposal!;
        var id = H(r.RequestId);
        var source = p.Source == "generate" ? $"Vygenerovat heslo · {p.Length} znaků · {(p.Policy == "strong" ? "včetně symbolů" : "písmena a číslice")}"
            : p.Selection is { } sel ? $"{H(sel.File)} · řádek {sel.Line}, sloupec {sel.Column} · {sel.Count} znaků"
            : $"Importovat z .env · {H(p.EnvKey)}";
        var file = Desktop && (p.Selection != null || p.Source == "dotenv" && !p.ConfiguredFile)
            ? "<small>Soubor vyberete v samostatném okně. Zkontrolujte název a umístění hodnoty.</small>"
            : p.Selection is { } location ? $"""
            <label>Vyberte soubor {H(location.File)} z projektu
              <input type="file" required data-project-file="{H(location.File)}" data-line="{location.Line}" data-column="{location.Column}" data-count="{location.Count}">
              <small>Zkontrolujte pozici v editoru. UTF-8, max. 8 MiB. Prohlížeč předá brokeru jen vyznačenou část řádku. Soubor zůstane beze změny.</small>
            </label>
            """ : p.Source != "dotenv" ? "" : p.ConfiguredFile
            ? "<p>Broker načte vybranou proměnnou z místního souboru CB_ENV_FILE pro tuto aplikaci.</p>"
            : "<label>Vyberte místní soubor .env<input type='file' name='dotenv' required><small>Lokální broker přečte soubor a uloží jen zvolený údaj. Soubor zůstane beze změny.</small></label>";
        var target = p.Replace
            ? $"<p>Profil · {H(r.ResourceId)} · {H(r.Endpoint ?? p.Service)}</p><p>Program · {H(r.Workload)} · {Approval(r.ApprovalMode)}</p><p class='exposure'>Původní hodnota bude nahrazena. Stávající oprávnění a úlohy skončí. Ověřte nastavení nové hodnoty v cílové službě.</p>"
            : """
              <label>Program, který smí údaj použít<input name="executable" placeholder="Úplná cesta na tomto počítači"></label>
              <label>Pevné argumenty po řádcích<textarea name="arguments" rows="2"></textarea></label>
              <small>Zadejte pouze důvěryhodný program. Do argumentů nepatří hesla. Chat dostane jen stav a návratový kód.</small>
              <label><input type="checkbox" name="checkOnly" value="yes">Pouze otestovat předání bez vlastního programu</label>
              """;
        return $"""
            <article hidden class="panel detail proposal" data-id="{id}">
              <div class="line"><small>Zápis do trezoru · #{H(Short(r.RequestId))}</small>{Env(r.Environment)}</div>
              <h2>{H(r.ResourceDisplayName)}</h2>
              <dl><dt>Aplikace</dt><dd>{H(Client(r.PrincipalId))}</dd><dt>Projekt</dt><dd>{H(r.Project)}</dd>
              <dt>Konverzace</dt><dd>{H(r.ConversationId ?? "Bez označení")} · {(r.VerifiedConversation ? "ověřená" : "neověřená")}</dd>
              <dt>Zdroj</dt><dd>{source}</dd><dt>Předání</dt><dd>{H(r.CredentialKind)} → {H(string.Join(", ", r.EnvironmentVariables ?? []))}</dd>
              <dt>Rozhodnout do</dt><dd>{Time(r.Deadline!.Value)}</dd></dl>
              <div class="reason"><small>Popis od agenta · neověřeno</small>{H(r.Reason ?? "Bez popisu")}</div>
              {(p.ModelExposed ? "<p class='exposure'>Považujte hodnotu za prozrazenou. Vyměňte ji u poskytovatele a odstraňte ji ze zdrojového souboru.</p>" : "")}
              <form class="stack" action="/proposal/{id}" method="post" enctype="multipart/form-data">
                {Hidden(csrf)}{file}{target}
                <label><input type="checkbox" name="confirm" required value="yes">Potvrzuji zápis do trezoru. Program se nyní nespustí.</label>
                <button class="primary">Schválit zápis</button>
              </form>
              <form class="deny" action="/deny/{id}" method="post">{Hidden(csrf)}
                <button class="danger">Zamítnout</button></form>
            </article>
            """;
    }
}
