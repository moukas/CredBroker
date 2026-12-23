using static CredentialBroker.Contracts.UiLanguage;
using System.Net;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using static CredentialBroker.ApprovalUi.Icons;

internal static partial class Dashboard
{
    static string H(string? text) => WebUtility.HtmlEncode(text ?? "");
    static string Client(string principal) => principal.Split("|client:").Last().Split("|scope:")[0];
    internal static string RequestTitle(PendingRequestView r) => r.Proposal is { } p
        ? $"{(p.Replace ? T("Nahradit") : T("Vytvořit"))} · {p.Service} · {p.Name}"
        : r.ResourceDisplayName;
    static string Short(string? id) => id is { Length: > 9 } ? id[^8..] : id ?? "—";
    static string Time(DateTimeOffset date) => $"<time datetime='{date:O}'>{date.ToLocalTime():dd.MM. HH:mm:ss}</time>";
    static string Env(BrokerEnvironment env) => $"<span class='tag {env}'>{env switch {
        BrokerEnvironment.ProdAdmin => T("Produkce · správce"), BrokerEnvironment.Prod => T("Produkce"), BrokerEnvironment.Dev => T("Vývoj"), BrokerEnvironment.LocalTest => T("Lokální"),
        _ => env.ToString() }}</span>";
    static string Approval(ApprovalMode mode) => mode switch
    {
        ApprovalMode.Identity => T("Ověření identity"),
        ApprovalMode.Auto => T("Automaticky"),
        _ => T("Ruční schválení")
    };
    static string Hidden(string csrf) => $"<input type='hidden' name='csrf' value='{H(csrf)}'>";
    static string KindOptions(bool process = false) => string.Join("", CredentialCatalog.Kinds.Where(k => !process || CredentialCatalog.AllowsProcess(k.Kind)).Select(k =>
        $"<option value='{H(k.Kind)}' data-process='{(CredentialCatalog.AllowsProcess(k.Kind) ? "yes" : "no")}' data-fields='{H(JsonSerializer.Serialize(k.Fields.Select(f => f with { Label = T(f.Label) }), new JsonSerializerOptions(JsonSerializerDefaults.Web)))}'>{H(T(k.Label))}</option>"));

    internal static bool Desktop { get; set; }
    static string CredentialFields()
    {
        if (Desktop) return $"<p class='hint'>{T("Hodnotu zadáte po potvrzení v samostatném okně systému.")}</p>";
        var result = new StringBuilder();
        foreach (var (kind, index) in CredentialCatalog.Kinds.Select((kind, index) => (kind, index)))
        {
            result.Append($"<fieldset class='credential-fields stack' data-kind='{H(kind.Kind)}'{(index == 0 ? "" : " hidden disabled")}><legend>{H(T(kind.Label))}</legend>");
            foreach (var field in kind.Fields)
            {
                var name = H(field.Name);
                var binary = field.Name.EndsWith("Base64", StringComparison.OrdinalIgnoreCase);
                var label = H(T(field.Label)) + (field.Optional ? $" {T("(volitelné)")}" : "");
                var input = field.Multiline
                    ? $"<textarea name='field.{name}' rows='4' autocomplete='off' spellcheck='false'></textarea>"
                    : $"<input name='field.{name}' type='{(field.Name is "username" or "clientId" ? "text" : "password")}' autocomplete='new-password' spellcheck='false'>";
                result.Append($"<label>{label}{input}</label>");
                if (field.Multiline || binary)
                    result.Append($"<label class='file-label'>{T("Načíst")} {H(T(field.Label))} {T("ze souboru")}<input type='file' name='file.{name}'><small>{(binary ? T("Binární soubor se převede na Base64.") : T("Textový soubor v UTF-8."))} {T("Použijte text nebo soubor.")}</small></label>");
            }
            result.Append("</fieldset>");
        }
        return result.ToString();
    }
    static string Empty(string title, string hint, string icon = "inbox") =>
        $"<div class='empty'><span>{Icon(icon)}</span><h3>{H(title)}</h3><p>{H(hint)}</p></div>";
    static string Head(string title) => $"""
        <!doctype html><html lang="{UiLanguage.Code}"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{H(title)} · Credential Broker</title><link rel="stylesheet" href="/dashboard.css">
        <script defer src="/dashboard.js"></script></head>
        """;
    public static string Offline(string message) => Head(T("Připojení")) + $"""
        <body class="offline"><main class="panel">{Empty(T("Připojení se nezdařilo"), message, "warning")}
        <a class="button primary" href="/">{T("Připojit znovu")}</a></main></body></html>
        """;

    public static string Render(AdminSnapshot snapshot, ClientView[] clients, AuditSummary[] audit,
        string csrf, RegistryDocument? settings, VaultItem[] vault, bool advanced, SecurityStatus? security = null, BackupStatus? backups = null)
    {
        var access = snapshot.Access;
        var count = snapshot.Pending.Count;
        var grants = access.Grants.Where(g => g.ParentConsentId == null).ToArray();
        var jobs = access.Executions.Count(e => e.State is ExecutionState.Running or ExecutionState.Starting);
        var body = new StringBuilder();
        void Nav(string id, string label, string icon, string badge = "") =>
            body.Append($"<a href='#{id}'>{Icon(icon)}{label}{badge}</a>");
        if (settings != null)
        {
            body.Append(Head(T("Správa přístupů")));
            body.Append($"""
                <body><aside><a class="brand" href="#requests"><span>{Icon("shield")}</span>Credential Broker</a>
                <button id="menu" aria-label="{T("Navigace")}" aria-expanded="false">{Icon("menu")}</button>
                <nav><small>{T("Provoz")}</small>
                """);
            Nav("overview", T("Přehled"), "pulse");
            Nav("requests", T("Žádosti"), "inbox", $"<b data-count='pending'>{count}</b>");
            Nav("access", T("Konverzace"), "key");
            Nav("audit", T("Historie"), "history");
            body.Append($"<small>{T("Správa")}</small>");
            Nav("vault", T("Trezor"), "vault");
            Nav("clients", T("Aplikace"), "clients");
            Nav("backups", B("Zálohy", "Backups"), "shield");
            Nav("settings", T("Nastavení"), "settings");
            body.Append($"""
                <form method="post" action="/manage/language" class="language">{Hidden(csrf)}
                    <input type="hidden" name="confirm" value="yes">
                    <input type="hidden" name="language" value="{(UiLanguage.Code == "cs" ? "en" : "cs")}">
                    <button id="uiLanguage" type="submit" lang="{(UiLanguage.Code == "cs" ? "en" : "cs")}">{(UiLanguage.Code == "cs" ? "English" : "Čeština")}</button>
                </form>
                </nav><footer>{Icon("shield")}<div>{T("Lokální režim")}<small>{T("Osobní použití · v0.3")}</small></div></footer></aside>
                <main><header><div><h1 id="heading">{T("Žádosti o přístup")}</h1><p id="subtitle">{T("Zkontrolujte cíl, oprávnění a dobu platnosti.")}</p></div>
                <div class="sync"><a class="button primary" href="#create" id="addAccess">{T("＋ Přidat přístup")}</a><span id="connection"><i></i> {T("Připojeno")}</span>
                {(Desktop ? $"<button id='lockDesktop'>{T("Zamknout")}</button>" : "")}<button id="refresh" title="{T("Aktualizovat")}" aria-label="{T("Aktualizovat")}">{Icon("refresh")}</button></div></header>
                <div id="feedback" role="status" hidden></div>
                """);
        }
        body.Append("<div id='metrics' class='metrics'>");
        void Metric(string target, string icon, string text, string name, int number) =>
            body.Append($"<a href='#{target}'><span class='tile {name}'>{Icon(icon)}</span><span>{text}<strong data-count='{name}'>{number}</strong></span></a>");
        Metric("requests", "inbox", T("Ke schválení"), "pending", count);
        Metric("access", "key", T("Platná oprávnění"), "grants", grants.Length);
        Metric("access", "clients", T("Otevřené relace"), "sessions", access.Sessions.Length);
        Metric("access", "pulse", T("Běžící procesy"), "jobs", jobs);
        body.Append($"""
            </div><section id="requests" class="view">
            <div class="toolbar"><h2>{T("Fronta žádostí")}</h2><div class="filters">
            <label class="search">{Icon("search")}<input type="search" id="search" aria-label="{T("Hledat žádosti")}" placeholder="{T("Klient, projekt nebo profil")}"></label>
            <select id="env" aria-label="{T("Prostředí")}"><option value="">{T("Všechna prostředí")}</option>
            <option value="Prod">{T("Produkce")}</option><option value="ProdAdmin">{T("Produkce · správce")}</option><option>Sandbox</option><option>Staging</option>
            <option value="Dev">{T("Vývoj")}</option><option value="LocalTest">{T("Lokální")}</option></select></div></div>
            <noscript>{T("Pro správu fronty zapněte JavaScript a obnovte stránku.")}</noscript>
            <div class="workspace"><div class="panel" id="queue">
            <div class="queuehead"><b id="matches">{count} {T("ve frontě")}</b><button id="order">{T("Nejstarší první")}</button></div>
            <div id="rows">
            """);
        foreach (var r in snapshot.Pending)
        {
            var client = Client(r.PrincipalId);
            body.Append($"""
                <button class="request" data-id="{H(r.RequestId)}" data-env="{r.Environment}"
                 data-find="{H($"{client} {r.Project} {r.ConversationId} {r.ResourceId} {RequestTitle(r)} {r.RequestId}")}">
                <span class="line">{Env(r.Environment)}<span class="age" data-date="{r.CreatedAt:O}">{Time(r.CreatedAt)}</span></span>
                <strong>{H(RequestTitle(r))}</strong>
                <span class="line"><span>{H(client)} · {H(r.Project)}</span>{Icon("arrow")}</span>
                <small>{H(r.ConversationId ?? Short(r.SessionId))} · #{H(Short(r.RequestId))}</small></button>
                """);
        }
        body.Append("</div></div><div id='details'>");
        foreach (var item in snapshot.Pending) body.Append(Detail(item, csrf));
        body.Append("</div><div id='choose' hidden>" + Empty(T("Vyberte žádost"), T("Před rozhodnutím otevřete další žádost ve frontě.")) + "</div></div><div class='panel' id='empty' hidden>");
        body.Append(Empty(T("Vše vyřízeno"), T("Nové žádosti se tu objeví automaticky."), "check"));
        body.Append($"<div class='shortcuts'><a href='#clients'>{T("Správa klientů")}</a><a href='#vault'>{T("Otevřít trezor")}</a><a href='#audit'>{T("Poslední rozhodnutí")}</a></div>");
        body.Append("</div><div class='panel' id='filtered' hidden>" +
            Empty(T("Žádná shoda"), T("Změňte vyhledávání nebo filtr prostředí."), "search") +
            $"<button id='clear'>{T("Zrušit filtry")}</button></div></section>");
        body.Append("<section id='access' class='view' hidden><div id='sessions'>");
        if (access.Sessions.Length == 0) body.Append(Empty(T("Žádné otevřené relace"), T("Relace vznikne po volání session_open."), "key"));
        var bySession = grants.ToLookup(g => g.SessionId);
        var grantById = access.Grants.ToDictionary(g => g.Id);
        var byGrant = access.Executions.ToLookup(e => grantById[e.GrantId].ParentConsentId ?? e.GrantId);
        foreach (var session in access.Sessions.OrderByDescending(s => s.CreatedAt))
        {
            body.Append($"""
                <article class="panel session" data-id="{H(session.Id)}">
                <div class="line"><h2>{H(Client(session.PrincipalId))} · {H(session.Project)}</h2><span>{T("Do")} {Time(session.ExpiresAt)}</span></div>
                <p>{H(session.ConversationId ?? Short(session.Id))} · {(session.VerifiedConversation ? T("Vyhrazený token") : T("Jednorázový přístup"))}</p>
                """);
            if (!bySession[session.Id].Any()) body.Append($"<p>{T("Bez platných oprávnění")}</p>");
            foreach (var grant in bySession[session.Id])
            {
                body.Append($"""
                    <div class="entry"><h3>{H(grant.ResourceId)}</h3>
                    <p>{(grant.IsConsent ? T("Pro konverzaci") : T("Jednorázové"))} · {H(string.Join(", ",grant.Operations))} · {T("Do")} {Time(grant.ExpiresAt)}</p>
                    """);
                foreach (var job in byGrant[grant.Id].OrderByDescending(j => j.CreatedAt))
                    body.Append($"<div class='job'>{Icon("pulse")}<code>{H(Short(job.Id))}</code> {Job(job.State)} · {Time(job.CreatedAt)}</div>");
                body.Append(Confirm("revoke", grant.Id, T("Odvolat přístup"), T("Zastavit související procesy"), csrf) + "</div>");
            }
            body.Append("</article>");
        }
        body.Append("</div></section>");
        body.Append(VaultView(vault, access, csrf, audit, advanced));
        var linked = vault.SelectMany(v => v.Profiles).Select(p => p.Id).ToHashSet();
        body.Append("<div id='profiles'><div id='servers'>");
        foreach (var group in snapshot.Profiles.Where(p => !linked.Contains(p.Id)).GroupBy(p => p.ServerId))
        {
            body.Append($"<article class='panel'><h2>{Icon("servers")}{H(group.Key)}</h2>");
            foreach (var p in group)
                body.Append($"""
                    <div class="entry"><div class="line"><h3>{H(p.DisplayName)}</h3>{Env(p.Environment)}</div>
                    {(p.RequiresMigration ? "<strong>⚠ " + T("Nutná migrace – předání do procesu je blokováno.") + "</strong>" : "")}
                    <p>{H(p.Endpoint)} · {H(p.CredentialKind)} · {Approval(p.ApprovalMode)}</p>
                    {(string.IsNullOrEmpty(p.Purpose) ? "" : $"<p>{H(p.Purpose)}</p>")}
                    {(p.Aliases is { Length: > 0 } ? $"<small>{T("Další názvy služby")} · {H(string.Join(", ", p.Aliases))}</small>" : "")}
                    {(p.Permissions is { Length: > 0 } ? $"<p>{H(string.Join(", ", p.Permissions))}</p>" : "")}
                    {(p.CheckOnly ? $"<strong>{T("Pouze test předání")}</strong>" : "")}
                    <details><summary>{T("Technické údaje")}</summary><code>{H(p.Id)}</code><p>{H(string.Join(", ",p.AllowedOperations))}</p>
                    <small>{(p.ProcessExecutionImplemented ? T("Proces dostupný") : T("Proces není dostupný na této platformě"))} {H(p.CredentialFields is { } fields ? string.Join(", ", fields.Select(f => f.EnvironmentVariable)) : p.ScriptMode ?? p.EnvironmentVariable)}</small></details>
                    <button class="editProfile" data-resource="{H(p.Id)}">{T("Upravit profil")}</button></div>
                    """);
            body.Append("</article>");
        }
        body.Append("</div></div>");
        if (settings != null) body.Append(VaultImport(csrf));
        body.Append("</section>");
        body.Append("<section class='view' id='clients' hidden><div class='panel' id='paired'>");
        if (clients.Length == 0) body.Append(Empty(T("Žádní klienti"), $"{T("Ve Windows použijte nabídku ikony v oznamovací oblasti. V terminálu spusťte CredentialBroker.Cli client pair")} <id>.", "clients"));
        foreach (var c in clients)
            body.Append($"<div class='entry'><h3>{H(c.ClientId)}{(c.CodexThreads ? " · Codex" : c.ThreadHost == null ? "" : " · " + ThreadHosts.Display(c.ThreadHost))}</h3><code>{H(c.PeerIdentity)}</code><p>{T("Spárován")} {Time(c.PairedAt)}</p>" +
                Confirm("unpair", c.ClientId, T("Zrušit párování"), T("Ukončit všechny relace klienta"), csrf) + "</div>");
        body.Append("</div></section>");
        body.Append("<section class='view' id='audit' hidden><div class='panel' id='events'>");
        if (audit.Length == 0) body.Append(Empty(T("Historie je prázdná"), T("Události se zobrazí po první akci."), "history"));
        foreach (var evt in audit)
            body.Append($"""
                <div class="event">{Time(evt.Timestamp)}<div><b title="{H(evt.EventType)}">{Event(evt.EventType)}</b><small>{H(Client(evt.PrincipalId ?? ""))} · {H(Short(evt.RequestId ?? evt.SessionId))}</small></div>
                <span>{H(evt.ResourceId ?? "—")}</span><code>{Decision(evt.Decision)}</code></div>
                """);
        body.Append("</div></section>");
        if (settings != null) body.Append(BackupPanel(backups, csrf));
        if (settings != null) body.Append(Wizard(snapshot.Profiles, clients, csrf, settings.Json.Length > 0) + Editor(settings, csrf, security!) + "</main></body></html>");
        return body.ToString();
    }

    static string Event(string name) => name switch
    {
        "access.request" => T("Žádost o přístup"), "access.approve" => T("Schválení"), "access.deny" => T("Zamítnutí"),
        "access.release" => T("Odvolání"), "execution.start" => T("Start procesu"), "execution.complete" => T("Konec procesu"),
        "vault.verify" => T("Ověření u služby"), "vault.check" => T("Kontrola údaje"), "vault.delete" => T("Smazání údaje"),
        "vault.disable" => T("Deaktivace údaje"), "vault.enable" => T("Aktivace údaje"),
        "credential.create" => T("Návrh nového údaje"), "credential.replace" => T("Návrh výměny"),
        "access.create" => T("Vytvoření přístupu"), "session.open" => T("Začátek relace"), "session.close" => T("Konec relace"), "secret.put" => T("Zápis do trezoru"),
        "client.revoke" => T("Zrušení párování"), "registry.replace" => T("Změna registru"), "secret.generate" => T("Vytvoření údaje"),
        _ => H(name)
    };

    static string Decision(string name) => name switch
    {
        "approved" => T("Povoleno"), "pending" => T("Čeká"), "denied" => T("Zamítnuto"), "revoked" => T("Odvoláno"),
        "running" => T("Běží"), "completed" => T("Hotovo"), "failed" => T("Chyba"), "cancelled" => T("Zrušeno"),
        "updated" => T("Změněno"), "stored" => T("Uloženo"), "opened" => T("Otevřeno"), "closed" => T("Uzavřeno"),
        "created" => T("Vytvořeno"), _ => H(name)
    };

    static string Job(ExecutionState state) => state switch
    {
        ExecutionState.Starting => T("Spouští se"), ExecutionState.Running => T("Běží"), ExecutionState.Completed => T("Dokončeno"),
        ExecutionState.Cancelled => T("Zastaveno"), _ => T("Selhalo")
    };

    static string Confirm(string action, string id, string label, string hint, string csrf) => $"""
        <form class="confirm" method="post" action="/manage/{action}">{Hidden(csrf)}
        <input type="hidden" name="id" value="{H(id)}">
        <label><input required type="checkbox" name="confirm" value="yes">{H(hint)}</label>
        <button class="danger">{H(label)}</button></form>
        """;

    static string Detail(PendingRequestView r, string csrf)
    {
        if (r.Proposal != null) return ProposalDetail(r, csrf);
        var path = Uri.EscapeDataString(r.RequestId);
        var identity = r.ApprovalMode == ApprovalMode.Identity;
        var conversation = r.Reusable && r.VerifiedConversation && r.Environment != BrokerEnvironment.ProdAdmin;
        var extra = conversation ? """<button type="submit" class="secondary" name="reusable" value="true">Povolit pro konverzaci</button>""" : "";
        var ttl = r.RequestedTtlSeconds;
        return $"""
            <article hidden class="panel detail" data-id="{H(r.RequestId)}">
            <div class="line"><small>{T("Detail žádosti · #")}{H(Short(r.RequestId))}</small>{Env(r.Environment)}</div>
            <h2>{H(RequestTitle(r))}</h2>
            <p class="endpoint">{H(r.Endpoint ?? r.ResourceId)}</p>
            <div class="identity"><span class="avatar">{Icon("clients")}</span><div><b>{H(Client(r.PrincipalId))}</b>
            <small>{T("Projekt od klienta")} · {H(r.Project)}</small></div></div>
            <dl>
            <dt>{T("Konverzace")}</dt><dd>{H(r.ConversationId ?? T("Bez označení"))}<small>{(r.VerifiedConversation ? T("Vyhrazený token") : T("Neověřené označení"))}</small></dd>
            <dt>{T("Operace")}</dt><dd><code>{H(string.Join(", ", r.Operations))}</code></dd>
            <dt>{T("Oprávnění profilu")}</dt><dd>{H(r.Permissions?.Length > 0 ? string.Join(", ", r.Permissions) : T("Neuvedeno"))}</dd>
            <dt>{T("Předání")}</dt><dd>{H(r.ScriptMode != null ? "PowerShell · " + r.ScriptMode : r.Delivery == DeliveryMode.ProcessEnv ? T("Proměnná procesu") : r.Delivery.ToString())}</dd>
            <dt>{T("Schválení")}</dt><dd>{Approval(r.ApprovalMode)}</dd>
            <dt>{T("Typ údaje")}</dt><dd>{H(r.CredentialKind)}</dd>
            <dt>{T("Proměnné prostředí")}</dt><dd>{H(string.Join(", ", r.EnvironmentVariables ?? []))}</dd>
            <dt>{(r.Delivery == DeliveryMode.ApiConnector ? T("Cíl API") : r.Delivery == DeliveryMode.SshBroker ? "SSH" : T("Spouštěný program"))}</dt><dd>{H(r.Workload ?? T("Není k dispozici"))}</dd>
            </dl>
            <div class="reason"><small>{T("Důvod uvedený agentem · neověřeno")}</small>{H(string.IsNullOrWhiteSpace(r.Reason) ? T("Bez uvedení důvodu") : r.Reason)}</div>
            <details><summary>{T("Technické údaje")}</summary><dl>
            <dt>{T("Zdroj")}</dt><dd>{H(r.ResourceId)}</dd><dt>{T("Žádost")}</dt><dd>{H(r.RequestId)}</dd>
            <dt>{T("Klient a identita")}</dt><dd>{H(r.PrincipalId)}</dd><dt>{T("Relace")}</dt><dd>{H(r.SessionId)}</dd>
            <dt>{T("Verze profilu")}</dt><dd>{H(r.Version)}</dd><dt>{T("Přijato")}</dt><dd>{Time(r.CreatedAt)}</dd>
            </dl></details>
            <form class="decision" data-identity="{(identity ? "yes" : "no")}" action="/approve/{path}" method="post">{Hidden(csrf)}
            <div class="line"><label for="ttl-{path}">{T("Platnost v sekundách")}</label>
            <input id="ttl-{path}" type="number" name="ttlSeconds" required min="1" max="{ttl}" value="{ttl}"></div>
            <small>{T("Nejvýše")} {ttl} s{(r.Deadline is { } end ? $" · {T("nejdéle do")} " + Time(end) : "")}</small>
            <div class="actions"><button type="submit" class="primary">{Icon("check")}{(identity ? T("Ověřit a povolit jednou") : T("Povolit jednou"))}</button>{extra}</div>
            {(conversation ? $"<small>{T("Pro konverzaci lze stejný profil použít opakovaně do konce platnosti.")}</small>" : "")}
            </form>
            <form class="deny" action="/deny/{path}" method="post">{Hidden(csrf)}
            <input name="reason" placeholder="{T("Důvod (volitelný)")}" aria-label="{T("Důvod zamítnutí")}" maxlength="300">
            <button type="submit" class="danger">{Icon("x")}{T("Zamítnout")}</button></form></article>
            """;
    }

    static string Editor(RegistryDocument settings, string csrf, SecurityStatus security)
    {
        var registry = settings.Revision.Length == 0
            ? $"<p>{T("Pokročilý editor příkazů a celého registru je vypnutý. Běžné úpravy najdete v")} <a class='button' href='#vault'>{T("Trezoru")}</a>{T(". Návrhy z chatu schvalujete v Žádostech. Pro ruční úpravy JSON spusťte broker s")} <code>CB_EDIT_REGISTRY=1</code>.</p>"
            : $"""
                <form id="profileEditor" class="stack">
                <label>{T("Profil")}<select id="resource"></select></label>
                <label>{T("Název profilu")}<input name="display" required maxlength="160"></label>
                <label>{T("Další názvy služby")}<input name="aliases" maxlength="1024" placeholder="{T("Názvy oddělené čárkou")}"></label>
                <label>{T("K čemu slouží")}<input name="purpose" maxlength="320"><small>{T("Popis a další názvy uvidí klienti v chatu. Nezadávejte tajné hodnoty.")}</small></label>
                <label>{T("Maximální platnost v sekundách")}<input name="ttl" type="number" min="1" max="86400" placeholder="{T("Podle prostředí")}"></label>
                <label>{T("Povolení klienti")}<input name="clients" placeholder="{T("ID oddělená čárkou")}"><small>{T("Prázdný seznam povolí všechny spárované klienty.")}</small></label>
                <label>{T("Deklarovaná oprávnění")}<input name="scopes" placeholder="{T("např. repo.read, issues.read")}"><small>{T("Skutečná oprávnění měňte u poskytovatele tokenu.")}</small></label>
                <label>{T("Způsob předání")}<select name="bindingMode"><option value="legacy">{T("Původní odkazy na proměnné")}</option><option value="typed">{T("Typovaný údaj")}</option></select></label>
                <div id="typedProfile" class="stack" hidden>
                <label>{T("Typ údaje")}<select name="credentialKind">{KindOptions()}</select></label>
                <label>{T("Odkaz v trezoru")}<input name="credentialReference" placeholder="{T("např. demo/prod/read/account")}"></label>
                <div><small>{T("Předané proměnné prostředí")}</small><ul id="fieldMapping"></ul></div>
                <small>{T("Použití typovaného údaje nahradí původní statické a dynamické vazby profilu.")}</small>
                </div>
                <div id="bindings" class="stack"></div>
                <label>{T("Prostředí")}<select name="environment">
                    <option value="LocalTest">{T("Lokální")}</option><option value="Dev">{T("Vývoj")}</option>
                    <option>Sandbox</option><option>Staging</option><option value="Prod">{T("Produkce")}</option>
                    <option value="ProdAdmin">{T("Produkce · správce")}</option></select></label>
                <label>{T("Schválení přístupu")}<select name="approvalMode">
                    <option value="Auto">{T("Automaticky")}</option><option value="Manual">{T("Ručně")}</option>
                    <option value="Identity">{T("S ověřením identity")}</option></select></label>
                <small id="approvalHint"></small>
                <button class="secondary">{T("Připravit změny")}</button></form>
                <p id="changes" role="status"></p>
                <p>{T("Zadávejte pouze odkazy na trezor. Změny profilů zruší jejich žádosti, oprávnění a běžící úlohy. Záloha se uloží s příponou .previous.")}</p>
                <form method="post" action="/manage/settings" class="stack">{Hidden(csrf)}
                <input type="hidden" name="id" value="{H(settings.Revision)}">
                <details id="advanced"><summary>{T("Pokročilá konfigurace JSON")}</summary>
                <textarea aria-label="{T("Konfigurace JSON")}" name="json" rows="20" spellcheck="false" required>{H(settings.Json)}</textarea></details>
                <label><input required type="checkbox" name="confirm" value="yes">{T("Zkontroloval jsem příkazy a změny přístupů")}</label>
                <button class="primary">{T("Ověřit a uložit")}</button></form>
                """;
        return $"""
            <section id="settings" class="view" hidden>{SecurityPanel(security, csrf)}<article class="panel editor"><h2>{Icon("settings")}{T("Registr profilů")}</h2>
            {registry}</article><article class="panel editor"><h2>{T("Bezpečnost místní správy")}</h2>
            <p>{T("Správa je určena pro důvěryhodný účet. Zapněte ověření při otevření, pokud má zamknutí vyžadovat nové přihlášení. Pro citlivou produkci použijte oddělený účet pro agenta.")}</p></article></section>
            """;
    }
    static string VaultImport(string csrf) => $"""
            <details id="vaultImport" class="panel editor"><summary>{T("Samostatný import do trezoru")}</summary>
            <h2 id="importTitle">{T("Samostatný údaj")}</h2>
            <p>{T("Uloženou hodnotu nelze znovu zobrazit. Výměna zruší související přístupy a zastaví procesy. Původní token odvolejte také u poskytovatele.")}</p>
            <form id="credentialForm" class="stack" autocomplete="off" method="post" enctype="multipart/form-data" action="/manage/credential">{Hidden(csrf)}
            <label>{T("Odkaz v trezoru")}<input name="id" required placeholder="{T("např. demo/prod/read/account")}"></label>
            <label>{T("Projekt vlastníka")}<input name="owner" required maxlength="80" pattern="[A-Za-z0-9._\-]+" placeholder="{T("např. demo")}"></label>
            <label>{T("Typ údaje")}<select name="kind">{KindOptions()}</select></label>
            {CredentialFields()}
            <small>{T("Celkový limit hodnot je 24 KiB v UTF-8 včetně Base64.")}</small>
            <label>{T("Platnost do (volitelná)")}<input name="expiry" type="datetime-local"></label>
            <label><input type="checkbox" required name="confirm" value="yes">{T("Potvrzuji uložení a případné nahrazení údaje")}</label>
            <button class="primary">{T("Uložit typovaný údaj")}</button></form>
            <details class="legacy-secret"><summary>{T("Původní zápis jedné tajné hodnoty")}</summary>
            <form class="stack" autocomplete="off" method="post" action="/manage/secret">{Hidden(csrf)}
            <label>{T("Odkaz v trezoru")}<input name="id" required placeholder="{T("např. demo/prod/read/token")}"></label>
            <label>{T("Projekt vlastníka")}<input name="owner" required maxlength="80" pattern="[A-Za-z0-9._\-]+" placeholder="{T("např. demo")}"></label>
            <label>{T("Platnost do (volitelná)")}<input name="expiry" type="datetime-local"></label>
            {(Desktop ? $"<small>{T("Novou hodnotu zadáte v samostatném okně.")}</small>" : $"<label>{T("Nová tajná hodnota")}<input name='value' required type='password' autocomplete='new-password'></label>")}
            <label><input type="checkbox" required name="confirm" value="yes">{T("Potvrzuji uložení a případné nahrazení hodnoty")}</label>
            <button class="primary">{T("Uložit do trezoru")}</button></form></details><button type="button" id="cancelImport">{T("Zavřít")}</button></details>
            """;
}
