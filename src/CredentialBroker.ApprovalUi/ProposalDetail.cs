using static CredentialBroker.Contracts.UiLanguage;
using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    static string ProposalDetail(PendingRequestView r, string csrf)
    {
        var p = r.Proposal!;
        var id = H(r.RequestId);
        var source = p.Source == "generate" ? $"{T("Vygenerovat heslo")} · {p.Length} {T("znaků")} · {(p.Policy == "strong" ? T("včetně symbolů") : T("písmena a číslice"))}"
            : p.Selection is { } sel ? $"{H(sel.File)} · {T("řádek")} {sel.Line}{T(", sloupec")} {sel.Column} · {sel.Count} {T("znaků")}"
            : $"{T("Importovat z .env")} · {H(p.EnvKey)}";
        var file = Desktop && (p.Selection != null || p.Source == "dotenv" && !p.ConfiguredFile)
            ? $"<small>{T("Soubor vyberete v samostatném okně. Zkontrolujte název a umístění hodnoty.")}</small>"
            : p.Selection is { } location ? $"""
            <label>{T("Vyberte soubor")} {H(location.File)} {T("z projektu")}
              <input type="file" required data-project-file="{H(location.File)}" data-line="{location.Line}" data-column="{location.Column}" data-count="{location.Count}">
              <small>{T("Zkontrolujte pozici v editoru. UTF-8, max. 8 MiB. Prohlížeč předá brokeru jen vyznačenou část řádku. Soubor zůstane beze změny.")}</small>
            </label>
            """ : p.Source != "dotenv" ? "" : p.ConfiguredFile
            ? $"<p>{T("Broker načte vybranou proměnnou z místního souboru CB_ENV_FILE pro tuto aplikaci.")}</p>"
            : $"<label>{T("Vyberte místní soubor .env")}<input type='file' name='dotenv' required><small>{T("Lokální broker přečte soubor a uloží jen zvolený údaj. Soubor zůstane beze změny.")}</small></label>";
        var target = p.Replace
            ? $"<p>{T("Profil")} · {H(r.ResourceId)} · {H(r.Endpoint ?? p.Service)}</p><p>{T("Program")} · {H(r.Workload)} · {Approval(r.ApprovalMode)}</p><p class='exposure'>{T("Původní hodnota bude nahrazena. Stávající oprávnění a úlohy skončí. Ověřte nastavení nové hodnoty v cílové službě.")}</p>"
            : $"""
              <label>{T("Program, který smí údaj použít")}<input name="executable" placeholder="{T("Úplná cesta na tomto počítači")}"></label>
              <label>{T("Pevné argumenty po řádcích")}<textarea name="arguments" rows="2"></textarea></label>
              <small>{T("Zadejte pouze důvěryhodný program. Do argumentů nepatří hesla. Chat dostane jen stav a návratový kód.")}</small>
              <label><input type="checkbox" name="checkOnly" value="yes">{T("Pouze otestovat předání bez vlastního programu")}</label>
              """;
        return $"""
            <article hidden class="panel detail proposal" data-id="{id}">
              <div class="line"><small>{T("Zápis do trezoru · #")}{H(Short(r.RequestId))}</small>{Env(r.Environment)}</div>
              <h2>{H(RequestTitle(r))}</h2>
              <dl><dt>{T("Aplikace")}</dt><dd>{H(Client(r.PrincipalId))}</dd><dt>{T("Projekt")}</dt><dd>{H(r.Project)}</dd>
              <dt>{T("Konverzace")}</dt><dd>{H(r.ConversationId ?? T("Bez označení"))} · {(r.VerifiedConversation ? T("ověřená") : T("neověřená"))}</dd>
              <dt>{T("Zdroj")}</dt><dd>{source}</dd><dt>{T("Předání")}</dt><dd>{H(r.CredentialKind)} → {H(string.Join(", ", r.EnvironmentVariables ?? []))}</dd>
              <dt>{T("Rozhodnout do")}</dt><dd>{Time(r.Deadline!.Value)}</dd></dl>
              <div class="reason"><small>{T("Popis od agenta · neověřeno")}</small>{H(r.Reason ?? T("Bez popisu"))}</div>
              {(p.ModelExposed ? $"<p class='exposure'>{T("Považujte hodnotu za prozrazenou. Vyměňte ji u poskytovatele a odstraňte ji ze zdrojového souboru.")}</p>" : "")}
              <form class="stack" action="/proposal/{id}" method="post" enctype="multipart/form-data">
                {Hidden(csrf)}{file}{target}
                <label><input type="checkbox" name="confirm" required value="yes">{T("Potvrzuji zápis do trezoru. Program se nyní nespustí.")}</label>
                <button class="primary">{T("Schválit zápis")}</button>
              </form>
              <form class="deny" action="/deny/{id}" method="post">{Hidden(csrf)}
                <button class="danger">{T("Zamítnout")}</button></form>
            </article>
            """;
    }
}
