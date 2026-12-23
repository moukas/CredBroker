using static CredentialBroker.Contracts.UiLanguage;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    static string VaultState(VaultItem item, DateTimeOffset now)
    {
        if (item.Missing) return "missing";
        if (item.Disabled) return "disabled";
        if (item.ExpiresAt is not { } end) return "unknown";
        if (end <= now) return "expired";
        var lifetime = end - item.UpdatedAt;
        var warning = TimeSpan.FromMinutes(lifetime.TotalMinutes switch
        {
            <= 15 => 5, <= 60 => 15, <= 480 => 60, <= 1440 => 240,
            <= 10080 => 1440, <= 43200 => 10080, _ => 20160
        });
        return end - now <= warning ? "soon" : "valid";
    }

    public static object[] ExpiryNotices(VaultItem[] items, DateTimeOffset now)
    {
        return items.Where(i => VaultState(i, now) is "soon" or "expired").OrderBy(i => i.ExpiresAt).Select(item =>
        {
            var end = item.ExpiresAt!.Value;
            var critical = (end - item.UpdatedAt).TotalMinutes switch
            {
                <= 15 => 1, <= 60 => 5, <= 480 => 15, <= 1440 => 60,
                <= 10080 => 240, <= 43200 => 1440, _ => 4320
            };
            var stage = end <= now ? "expired" : end - now <= TimeSpan.FromMinutes(critical) ? "critical" : "soon";
            var profile = item.Profiles.FirstOrDefault();
            return (object)new { key = item.Revision + stage, stage, expires = end.ToLocalTime().ToString("dd.MM. HH:mm:ss"),
                label = profile == null ? T("Samostatný údaj") : $"{profile.ServerId} · {profile.DisplayName} · {profile.Environment}" };
        }).ToArray();
    }

    static string VaultView(VaultItem[] items, AccessInventory access, string csrf, AuditSummary[] audit, bool advanced)
    {
        var now = DateTimeOffset.UtcNow;
        var states = new Dictionary<string, string> {
            ["soon"] = T("Brzy vyprší"), ["expired"] = T("Expirováno"), ["valid"] = T("Platný"),
            ["unknown"] = T("Platnost neznámá"), ["disabled"] = T("Vypnuto"), ["missing"] = T("Chybí údaj")
        };
        var kinds = CredentialCatalog.Kinds.ToDictionary(k => k.Kind, k => T(k.Label));
        kinds["imported"] = T("Samostatná hodnota");
        var stored = items.Count(v => !v.Missing);
        var body = new StringBuilder($"""
            <section id="overview" class="view" hidden><article class="panel" id="vaultOverview">
            <h2>{T("Stav trezoru")}</h2><p>{T("Uložené údaje")} · {stored}</p><div class="vaultCounts">
            {string.Concat(states.Select(s => $"<a href='#vault' data-filter='{s.Key}'><strong>{items.Count(i => VaultState(i, now) == s.Key)}</strong>{s.Value}</a>"))}
            </div><a class="button" href="#vault">{T("Otevřít trezor")}</a></article></section>
            <section id="vault" class="view" hidden>
            <div class="vaultFilters">
              <input id="vaultQuery" type="search" aria-label="{T("Hledat v trezoru")}" placeholder="{T("Služba, název, alias nebo host")}">
              <select id="vaultEnv" aria-label="{T("Prostředí")}"><option value="">{T("Všechna prostředí")}</option>
              {string.Concat(Enum.GetValues<BrokerEnvironment>().Select(e => $"<option value='{e}'>{(e == BrokerEnvironment.ProdAdmin ? T("Produkce · správce") : e == BrokerEnvironment.Prod ? T("Produkce") : e == BrokerEnvironment.Dev ? T("Vývoj") : e.ToString())}</option>"))}</select>
              <select id="vaultKind" aria-label="{T("Typ údaje")}"><option value="">{T("Všechny typy")}</option>
              {string.Concat(kinds.Select(k => $"<option value='{H(k.Key)}'>{H(k.Value)}</option>"))}</select>
              <select id="vaultState" aria-label="{T("Stav údaje")}"><option value="">{T("Všechny stavy")}</option>
              {string.Concat(states.Select(s => $"<option value='{s.Key}'>{s.Value}</option>"))}</select>
            </div>
            <article id="vaultEditor" class="panel editor" hidden>
            <h2>{T("Upravit přístup")}</h2>
            <form method="post" action="/manage/vault-edit" class="stack">{Hidden(csrf)}
              <input type="hidden" name="id"><input type="hidden" name="version">
              <label>{T("Název přístupu")}<input name="display" maxlength="160" required></label>
              <label>{T("Host nebo URL")}<input name="endpoint" maxlength="512"></label>
              <label>{T("Další názvy služby")}<input name="aliases" maxlength="1024"></label>
              <label>{T("K čemu slouží")}<input name="purpose" maxlength="320"></label>
              <label>{T("Oprávnění oddělená čárkou")}<input name="permissions" maxlength="512"></label>
              <label>{T("Schválení")}<select name="mode"><option value="Manual">{T("Ručně")}</option>
                <option value="Identity">{T("S ověřením identity")}</option><option value="Auto">{T("Automaticky")}</option></select></label>
              <small>{T("Změna adresy nebo režimu může vyžadovat systémové ověření. Hodnota zůstane v trezoru.")}</small>
              <label><input type="checkbox" name="confirm" required value="yes">{T("Zrušit související oprávnění a zastavit běžící úlohy profilu")}</label>
              <div><button class="primary">{T("Uložit změny")}</button> <button type="button" id="cancelEdit">{T("Zrušit")}</button></div>
            </form></article>
            <div class="panel vaultList">
            <div class="vaultGrid vaultHead"><span>{T("Služba a přístup")}</span><span>{T("Prostředí")}</span><span>{T("Typ")}</span><span>{T("Stav a platnost")}</span></div>
            <div id="vaultRows">
            """);
        foreach (var item in items.OrderBy(i => i.ExpiresAt ?? DateTimeOffset.MaxValue).ThenBy(i => i.Reference))
        {
            var profiles = item.Profiles;
            var state = VaultState(item, now);
            var active = access.Grants.Where(g => g.ParentConsentId == null && g.State == GrantState.Active &&
                g.ExpiresAt > now && profiles.Any(p => p.Id == g.ResourceId)).ToArray();
            var first = profiles.FirstOrDefault();
            var title = first == null ? item.Reference : first.ServerId + " · " + first.DisplayName;
            var envs = profiles.Select(p => p.Environment).Distinct().ToArray();
            var source = item.ExpirySource switch { "jwt" => T("JWT · neověřený exp"), "certificate" => T("Certifikát"), "manual" => T("Zadaný limit"), _ => "" };
            var identity = profiles.Any(p => p.ApprovalMode == ApprovalMode.Identity) ? "yes" : "no";
            var deadline = item.ExpiresAt is { } end ? $"<small>{end.ToLocalTime():dd.MM.yyyy HH:mm:ss} {source}</small><small class='countdown' data-expiry='{end:O}'></small>" : "";
            var find = string.Join(" ", profiles.Select(p => $"{p.ServerId} {p.DisplayName} {p.Endpoint} {p.Purpose} {string.Join(" ",p.Aliases ?? [])} {string.Join(" ",p.Permissions ?? [])}"));
            body.Append($"""
                <details class="vaultRow" data-find="{H(find + " " + item.Reference + " " + item.Owner)}" data-kind="{H(item.Kind)}"
                    data-env="{string.Join(" ", envs)}" data-state="{state}" data-ref="{H(item.Reference)}"
                    data-owner="{H(item.Owner)}" data-revision="{item.Revision}" data-identity="{identity}" data-title="{H(title)}">
                  <summary class="vaultGrid"><span><b>{H(title)}</b>
                    <small>{(profiles.Length > 1 ? $"{T("Sdíleno")} · {profiles.Length} {T("profilů")}" : first == null ? T("Bez profilu") : H(first.Endpoint))}</small></span>
                    <span>{(envs.Length == 0 ? "—" : string.Join(" ", envs.Select(Env)))}</span>
                    <span>{H(kinds.GetValueOrDefault(item.Kind, item.Kind))}{(item.ImportOrigin == "model" ? $"<small class='exposure'>{T("Doporučena výměna")}</small>" : "")}</span>
                    <span><b class="stateLabel">{states[state]}</b>{deadline}</span>
                  </summary>
                  <div class="vaultBody">
                """);
            foreach (var p in profiles)
                body.Append($"""
                    <div class="entry"><div class="line"><h3>{H(p.ServerId)} · {H(p.DisplayName)}</h3>{Env(p.Environment)}</div>
                    <p>{H(p.Purpose)} {H(p.Endpoint)}</p><p>{Approval(p.ApprovalMode)} · {H(string.Join(", ",p.Permissions ?? []))}</p>
                    <small>{H(string.Join(", ",p.Aliases ?? []))}</small>
                    {(p.RequiresMigration ? "<strong>⚠ " + T("Nutná migrace – předání do procesu je blokováno.") + "</strong>" : "")}
                    {(p.CheckOnly ? $"<strong>{T("Pouze test předání")}</strong>" : "")}
                    <button class="editVault" data-profile="{H(JsonSerializer.Serialize(p, BrokerJson.Options))}">{T("Upravit přístup")}</button>
                    {(advanced ? $"<button class='editProfile' data-resource='{H(p.Id)}'>{T("Pokročilá nastavení")}</button>" : "")}</div>
                    """);
            if (item.ImportOrigin == "model")
                body.Append($"<p class='exposure'>{T("Hodnota prošla přes AI. Vyměňte ji u poskytovatele a nahraďte ji v trezoru.")}</p>");
            else if (item.ImportOrigin == "dotenv")
                body.Append($"<p class='exposure'>{T("Import z .env · Pokud hodnotu viděl model nebo byla v Gitu, vyměňte ji.")}</p>");
            else if (item.ImportOrigin == "generated")
                body.Append($"<small>{T("Vygenerováno v brokeru · Nastavení v cílové službě ověřte samostatně.")}</small>");
            body.Append($"<p>{T("Aktivní přístupy")} · {active.Length}</p>");
            foreach (var grant in active)
            {
                var session = access.Sessions.FirstOrDefault(s => s.Id == grant.SessionId);
                body.Append($"<p>{H(Client(grant.PrincipalId))} · {H(session?.ConversationId ?? Short(grant.SessionId))} · do {Time(grant.ExpiresAt)} <a class='button' href='#access'>{T("Konverzace")}</a></p>");
            }
            body.Append($"<small>{T("Vlastník")} · {H(item.Owner)} · {T("Odkaz")} <code>{H(item.Reference)}</code></small>");
            if (!item.Missing)
            {
                body.Append($"<p>{T("Poslední uložení")} · {item.UpdatedAt.ToLocalTime():dd.MM.yyyy HH:mm}</p>");
                body.Append($"<details class='changes'><summary>{T("Historie změn")}</summary>");
                if (item.History.Length == 0) body.Append($"<p>{T("Starší záznam bez historie.")}</p>");
                foreach (var change in item.History.Reverse())
                {
                    var action = change.Action switch { "create" => T("Vytvořeno"), "replace" => T("Nahrazeno"),
                        "disable" => T("Deaktivováno"), "enable" => T("Aktivováno"), _ => H(change.Action) };
                    body.Append($"<p>{change.At.ToLocalTime():dd.MM.yyyy HH:mm:ss} · {action} · {H(change.Actor)}</p>");
                }
                foreach (var edit in audit.Where(e => e.EventType == "registry.replace" && profiles.Any(p => p.Id == e.ResourceId)))
                    body.Append($"<p>{edit.Timestamp.ToLocalTime():dd.MM.yyyy HH:mm:ss} · {T("Profil upraven")} · {H(edit.PrincipalId)}</p>");
                body.Append("</details>");
            }
            if (item.Revocation is { } job)
                body.Append(job.Completed ? $"<strong>{T("Odvolání potvrzeno poskytovatelem")}</strong>" :
                    $"<strong>{T("Čeká na odvolání")} · {job.Attempts} · {Time(job.Due)}</strong>");
            body.Append($"<div class='vaultActions'><button {(item.Revocation is { Completed: false } ? "disabled" : "")} class='primary replaceSecret'>{(item.Missing ? T("Doplnit údaj") : T("Nahradit údaj"))}</button>");
            if (!item.Missing)
            {
                body.Append($"""
                    <form action="/manage/vault" method="post" data-identity="{identity}">{Hidden(csrf)}
                    <input type="hidden" name="id" value="{H(item.Reference)}"><input type="hidden" name="revision" value="{item.Revision}">
                    <input type="hidden" name="confirm" value="yes">
                    {(item.Disabled || state == "expired" ? "" : $"<button name='operation' value='check'>{T("Ověřit místně")}</button>")}
                    {(item.Provider != null && !item.Disabled && state != "expired" ? $"<button name='operation' value='verify' data-provider='{item.Provider}'>{T("Ověřit u")} {item.Provider}</button>" : "")}
                    {(item.Revocation is { Completed: false } ? $"<button name='operation' value='remote-cancel'>{T("Zastavit pokusy")}</button>" :
                        item.RevocationEndpoint != null && item.Revocation == null ? $"<button class='danger' name='operation' value='remote-revoke'>{T("Odvolat u poskytovatele")} · {H(item.RevocationEndpoint)}</button>" : "")}
                    <button {(item.Revocation != null ? "disabled" : "")} name="operation" value="{(item.Disabled ? "enable" : "disable")}">{(item.Disabled ? T("Aktivovat") : T("Deaktivovat"))}</button>
                    <button {(item.Revocation is { Completed: false } ? "disabled" : "")} class="danger" name="operation" value="delete">{T("Odstranit údaj")}</button>
                    </form>
                    """);
            }
            body.Append("</div></div></details>");
        }
        body.Append("""
            </div><p id="vaultEmpty" hidden></p></div>
            """);
        return body.ToString();
    }
}
