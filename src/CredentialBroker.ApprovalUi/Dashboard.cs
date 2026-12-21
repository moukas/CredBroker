using System.Net;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using static CredentialBroker.ApprovalUi.Icons;

internal static partial class Dashboard
{
    static string H(string? text) => WebUtility.HtmlEncode(text ?? "");
    static string Client(string principal) => principal.Split("|client:").Last().Split("|scope:")[0];
    static string Short(string? id) => id is { Length: > 9 } ? id[^8..] : id ?? "—";
    static string Time(DateTimeOffset date) => $"<time datetime='{date:O}'>{date.ToLocalTime():dd.MM. HH:mm:ss}</time>";
    static string Env(BrokerEnvironment env) => $"<span class='tag {env}'>{env switch {
        BrokerEnvironment.ProdAdmin => "Produkce · správce", BrokerEnvironment.Prod => "Produkce", BrokerEnvironment.Dev => "Vývoj", BrokerEnvironment.LocalTest => "Lokální",
        _ => env.ToString() }}</span>";
    static string Approval(ApprovalMode mode) => mode switch
    {
        ApprovalMode.Identity => "Ověření identity",
        ApprovalMode.Auto => "Automaticky",
        _ => "Ruční schválení"
    };
    static string Hidden(string csrf) => $"<input type='hidden' name='csrf' value='{H(csrf)}'>";
    static string KindOptions() => string.Join("", CredentialCatalog.Kinds.Select(k =>
        $"<option value='{H(k.Kind)}' data-fields='{H(JsonSerializer.Serialize(k.Fields, new JsonSerializerOptions(JsonSerializerDefaults.Web)))}'>{H(k.Label)}</option>"));

    internal static bool Desktop { get; set; }
    static string CredentialFields()
    {
        if (Desktop) return "<p class='hint'>Hodnotu zadáte po potvrzení v samostatném okně systému.</p>";
        var result = new StringBuilder();
        foreach (var (kind, index) in CredentialCatalog.Kinds.Select((kind, index) => (kind, index)))
        {
            result.Append($"<fieldset class='credential-fields stack' data-kind='{H(kind.Kind)}'{(index == 0 ? "" : " hidden disabled")}><legend>{H(kind.Label)}</legend>");
            foreach (var field in kind.Fields)
            {
                var name = H(field.Name);
                var binary = field.Name.EndsWith("Base64", StringComparison.OrdinalIgnoreCase);
                var label = H(field.Label) + (field.Optional ? " (volitelné)" : "");
                var input = field.Multiline
                    ? $"<textarea name='field.{name}' rows='4' autocomplete='off' spellcheck='false'></textarea>"
                    : $"<input name='field.{name}' type='{(field.Name is "username" or "clientId" ? "text" : "password")}' autocomplete='new-password' spellcheck='false'>";
                result.Append($"<label>{label}{input}</label>");
                if (field.Multiline || binary)
                    result.Append($"<label class='file-label'>Načíst {H(field.Label)} ze souboru<input type='file' name='file.{name}'><small>{(binary ? "Binární soubor se převede na Base64." : "Textový soubor v UTF-8.")} Použijte text nebo soubor.</small></label>");
            }
            result.Append("</fieldset>");
        }
        return result.ToString();
    }
    static string Empty(string title, string hint, string icon = "inbox") =>
        $"<div class='empty'><span>{Icon(icon)}</span><h3>{H(title)}</h3><p>{H(hint)}</p></div>";
    static string Head(string title) => $"""
        <!doctype html><html lang="cs"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{H(title)} · Credential Broker</title><link rel="stylesheet" href="/dashboard.css">
        <script defer src="/dashboard.js"></script></head>
        """;
    public static string Offline(string message) => Head("Připojení") + $"""
        <body class="offline"><main class="panel">{Empty("Připojení se nezdařilo", message, "warning")}
        <a class="button primary" href="/">Připojit znovu</a></main></body></html>
        """;

    public static string Render(AdminSnapshot snapshot, ClientView[] clients, AuditSummary[] audit,
        string csrf, RegistryDocument? settings, VaultItem[] vault, bool advanced, SecurityStatus? security = null)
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
            body.Append(Head("Správa přístupů"));
            body.Append($"""
                <body><aside><a class="brand" href="#requests"><span>{Icon("shield")}</span>Credential Broker</a>
                <button id="menu" aria-label="Navigace" aria-expanded="false">{Icon("menu")}</button>
                <nav><small>Provoz</small>
                """);
            Nav("overview", "Přehled", "pulse");
            Nav("requests", "Žádosti", "inbox", $"<b data-count='pending'>{count}</b>");
            Nav("access", "Konverzace", "key");
            Nav("audit", "Historie", "history");
            body.Append("<small>Správa</small>");
            Nav("vault", "Trezor", "vault");
            Nav("clients", "Aplikace", "clients");
            Nav("settings", "Nastavení", "settings");
            body.Append($"""
                </nav><footer>{Icon("shield")}<div>Lokální režim<small>Osobní použití · v0.3</small></div></footer></aside>
                <main><header><div><h1 id="heading">Žádosti o přístup</h1><p id="subtitle">Zkontrolujte cíl, oprávnění a dobu platnosti.</p></div>
                <div class="sync"><a class="button primary" href="#create" id="addAccess">＋ Přidat přístup</a><span id="connection"><i></i> Připojeno</span>
                {(Desktop ? "<button id='lockDesktop'>Zamknout</button>" : "")}<button id="refresh" title="Aktualizovat" aria-label="Aktualizovat">{Icon("refresh")}</button></div></header>
                <div id="feedback" role="status" hidden></div>
                """);
        }
        body.Append("<div id='metrics' class='metrics'>");
        void Metric(string target, string icon, string text, string name, int number) =>
            body.Append($"<a href='#{target}'><span class='tile {name}'>{Icon(icon)}</span><span>{text}<strong data-count='{name}'>{number}</strong></span></a>");
        Metric("requests", "inbox", "Ke schválení", "pending", count);
        Metric("access", "key", "Platná oprávnění", "grants", grants.Length);
        Metric("access", "clients", "Otevřené relace", "sessions", access.Sessions.Length);
        Metric("access", "pulse", "Běžící procesy", "jobs", jobs);
        body.Append($"""
            </div><section id="requests" class="view">
            <div class="toolbar"><h2>Fronta žádostí</h2><div class="filters">
            <label class="search">{Icon("search")}<input type="search" id="search" aria-label="Hledat žádosti" placeholder="Klient, projekt nebo profil"></label>
            <select id="env" aria-label="Prostředí"><option value="">Všechna prostředí</option>
            <option value="Prod">Produkce</option><option value="ProdAdmin">Produkce · správce</option><option>Sandbox</option><option>Staging</option>
            <option value="Dev">Vývoj</option><option value="LocalTest">Lokální</option></select></div></div>
            <noscript>Pro správu fronty zapněte JavaScript a obnovte stránku.</noscript>
            <div class="workspace"><div class="panel" id="queue">
            <div class="queuehead"><b id="matches">{count} ve frontě</b><button id="order">Nejstarší první</button></div>
            <div id="rows">
            """);
        foreach (var r in snapshot.Pending)
        {
            var client = Client(r.PrincipalId);
            body.Append($"""
                <button class="request" data-id="{H(r.RequestId)}" data-env="{r.Environment}"
                 data-find="{H($"{client} {r.Project} {r.ConversationId} {r.ResourceId} {r.ResourceDisplayName} {r.RequestId}")}">
                <span class="line">{Env(r.Environment)}<span class="age" data-date="{r.CreatedAt:O}">{Time(r.CreatedAt)}</span></span>
                <strong>{H(r.ResourceDisplayName)}</strong>
                <span class="line"><span>{H(client)} · {H(r.Project)}</span>{Icon("arrow")}</span>
                <small>{H(r.ConversationId ?? Short(r.SessionId))} · #{H(Short(r.RequestId))}</small></button>
                """);
        }
        body.Append("</div></div><div id='details'>");
        foreach (var item in snapshot.Pending) body.Append(Detail(item, csrf));
        body.Append("</div><div id='choose' hidden>" + Empty("Vyberte žádost", "Před rozhodnutím otevřete další žádost ve frontě.") + "</div></div><div class='panel' id='empty' hidden>");
        body.Append(Empty("Vše vyřízeno", "Nové žádosti se tu objeví automaticky.", "check"));
        body.Append("<div class='shortcuts'><a href='#clients'>Správa klientů</a><a href='#vault'>Otevřít trezor</a><a href='#audit'>Poslední rozhodnutí</a></div>");
        body.Append("</div><div class='panel' id='filtered' hidden>" +
            Empty("Žádná shoda", "Změňte vyhledávání nebo filtr prostředí.", "search") +
            "<button id='clear'>Zrušit filtry</button></div></section>");
        body.Append("<section id='access' class='view' hidden><div id='sessions'>");
        if (access.Sessions.Length == 0) body.Append(Empty("Žádné otevřené relace", "Relace vznikne po volání session_open.", "key"));
        var bySession = grants.ToLookup(g => g.SessionId);
        var grantById = access.Grants.ToDictionary(g => g.Id);
        var byGrant = access.Executions.ToLookup(e => grantById[e.GrantId].ParentConsentId ?? e.GrantId);
        foreach (var session in access.Sessions.OrderByDescending(s => s.CreatedAt))
        {
            body.Append($"""
                <article class="panel session" data-id="{H(session.Id)}">
                <div class="line"><h2>{H(Client(session.PrincipalId))} · {H(session.Project)}</h2><span>Do {Time(session.ExpiresAt)}</span></div>
                <p>{H(session.ConversationId ?? Short(session.Id))} · {(session.VerifiedConversation ? "Vyhrazený token" : "Jednorázový přístup")}</p>
                """);
            if (!bySession[session.Id].Any()) body.Append("<p>Bez platných oprávnění</p>");
            foreach (var grant in bySession[session.Id])
            {
                body.Append($"""
                    <div class="entry"><h3>{H(grant.ResourceId)}</h3>
                    <p>{(grant.IsConsent ? "Pro konverzaci" : "Jednorázové")} · {H(string.Join(", ",grant.Operations))} · Do {Time(grant.ExpiresAt)}</p>
                    """);
                foreach (var job in byGrant[grant.Id].OrderByDescending(j => j.CreatedAt))
                    body.Append($"<div class='job'>{Icon("pulse")}<code>{H(Short(job.Id))}</code> {Job(job.State)} · {Time(job.CreatedAt)}</div>");
                body.Append(Confirm("revoke", grant.Id, "Odvolat přístup", "Zastavit související procesy", csrf) + "</div>");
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
                    <p>{H(p.Endpoint)} · {H(p.CredentialKind)} · {Approval(p.ApprovalMode)}</p>
                    {(string.IsNullOrEmpty(p.Purpose) ? "" : $"<p>{H(p.Purpose)}</p>")}
                    {(p.Aliases is { Length: > 0 } ? $"<small>Další názvy služby · {H(string.Join(", ", p.Aliases))}</small>" : "")}
                    {(p.Permissions is { Length: > 0 } ? $"<p>{H(string.Join(", ", p.Permissions))}</p>" : "")}
                    {(p.CheckOnly ? "<strong>Pouze test předání</strong>" : "")}
                    <details><summary>Technické údaje</summary><code>{H(p.Id)}</code><p>{H(string.Join(", ",p.AllowedOperations))}</p>
                    <small>{(p.ProcessExecutionImplemented ? "Proces dostupný" : "Proces není dostupný na této platformě")} {H(p.CredentialFields is { } fields ? string.Join(", ", fields.Select(f => f.EnvironmentVariable)) : p.ScriptMode ?? p.EnvironmentVariable)}</small></details>
                    <button class="editProfile" data-resource="{H(p.Id)}">Upravit profil</button></div>
                    """);
            body.Append("</article>");
        }
        body.Append("</div></div>");
        if (settings != null) body.Append(VaultImport(csrf));
        body.Append("</section>");
        body.Append("<section class='view' id='clients' hidden><div class='panel' id='paired'>");
        if (clients.Length == 0) body.Append(Empty("Žádní klienti", "Ve Windows použijte nabídku ikony v oznamovací oblasti. V terminálu spusťte CredentialBroker.Cli client pair <id>.", "clients"));
        foreach (var c in clients)
            body.Append($"<div class='entry'><h3>{H(c.ClientId)}</h3><code>{H(c.PeerIdentity)}</code><p>Spárován {Time(c.PairedAt)}</p>" +
                Confirm("unpair", c.ClientId, "Zrušit párování", "Ukončit všechny relace klienta", csrf) + "</div>");
        body.Append("</div></section>");
        body.Append("<section class='view' id='audit' hidden><div class='panel' id='events'>");
        if (audit.Length == 0) body.Append(Empty("Historie je prázdná", "Události se zobrazí po první akci.", "history"));
        foreach (var evt in audit)
            body.Append($"""
                <div class="event">{Time(evt.Timestamp)}<div><b title="{H(evt.EventType)}">{Event(evt.EventType)}</b><small>{H(Client(evt.PrincipalId ?? ""))} · {H(Short(evt.RequestId ?? evt.SessionId))}</small></div>
                <span>{H(evt.ResourceId ?? "—")}</span><code>{Decision(evt.Decision)}</code></div>
                """);
        body.Append("</div></section>");
        if (settings != null) body.Append(Wizard(snapshot.Profiles, clients, csrf, settings.Json.Length > 0) + Editor(settings, csrf, security!) + "</main></body></html>");
        return body.ToString();
    }

    static string Event(string name) => name switch
    {
        "access.request" => "Žádost o přístup", "access.approve" => "Schválení", "access.deny" => "Zamítnutí",
        "access.release" => "Odvolání", "execution.start" => "Start procesu", "execution.complete" => "Konec procesu",
        "vault.verify" => "Ověření u služby", "vault.check" => "Kontrola údaje", "vault.delete" => "Smazání údaje",
        "vault.disable" => "Deaktivace údaje", "vault.enable" => "Aktivace údaje",
        "credential.create" => "Návrh nového údaje", "credential.replace" => "Návrh výměny",
        "access.create" => "Vytvoření přístupu", "session.open" => "Začátek relace", "session.close" => "Konec relace", "secret.put" => "Zápis do trezoru",
        "client.revoke" => "Zrušení párování", "registry.replace" => "Změna registru", "secret.generate" => "Vytvoření údaje",
        _ => H(name)
    };

    static string Decision(string name) => name switch
    {
        "approved" => "Povoleno", "pending" => "Čeká", "denied" => "Zamítnuto", "revoked" => "Odvoláno",
        "running" => "Běží", "completed" => "Hotovo", "failed" => "Chyba", "cancelled" => "Zrušeno",
        "updated" => "Změněno", "stored" => "Uloženo", "opened" => "Otevřeno", "closed" => "Uzavřeno",
        "created" => "Vytvořeno", _ => H(name)
    };

    static string Job(ExecutionState state) => state switch
    {
        ExecutionState.Starting => "Spouští se", ExecutionState.Running => "Běží", ExecutionState.Completed => "Dokončeno",
        ExecutionState.Cancelled => "Zastaveno", _ => "Selhalo"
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
            <div class="line"><small>Detail žádosti · #{H(Short(r.RequestId))}</small>{Env(r.Environment)}</div>
            <h2>{H(r.ResourceDisplayName)}</h2>
            <p class="endpoint">{H(r.Endpoint ?? r.ResourceId)}</p>
            <div class="identity"><span class="avatar">{Icon("clients")}</span><div><b>{H(Client(r.PrincipalId))}</b>
            <small>Projekt od klienta · {H(r.Project)}</small></div></div>
            <dl>
            <dt>Konverzace</dt><dd>{H(r.ConversationId ?? "Bez označení")}<small>{(r.VerifiedConversation ? "Vyhrazený token" : "Neověřené označení")}</small></dd>
            <dt>Operace</dt><dd><code>{H(string.Join(", ", r.Operations))}</code></dd>
            <dt>Oprávnění profilu</dt><dd>{H(r.Permissions?.Length > 0 ? string.Join(", ", r.Permissions) : "Neuvedeno")}</dd>
            <dt>Předání</dt><dd>{H(r.ScriptMode != null ? "PowerShell · " + r.ScriptMode : r.Delivery == DeliveryMode.ProcessEnv ? "Proměnná procesu" : r.Delivery.ToString())}</dd>
            <dt>Schválení</dt><dd>{Approval(r.ApprovalMode)}</dd>
            <dt>Typ údaje</dt><dd>{H(r.CredentialKind)}</dd>
            <dt>Proměnné prostředí</dt><dd>{H(string.Join(", ", r.EnvironmentVariables ?? []))}</dd>
            <dt>Spouštěný program</dt><dd>{H(r.Workload ?? "Není k dispozici")}</dd>
            </dl>
            <div class="reason"><small>Důvod uvedený agentem · neověřeno</small>{H(string.IsNullOrWhiteSpace(r.Reason) ? "Bez uvedení důvodu" : r.Reason)}</div>
            <details><summary>Technické údaje</summary><dl>
            <dt>Zdroj</dt><dd>{H(r.ResourceId)}</dd><dt>Žádost</dt><dd>{H(r.RequestId)}</dd>
            <dt>Klient a identita</dt><dd>{H(r.PrincipalId)}</dd><dt>Relace</dt><dd>{H(r.SessionId)}</dd>
            <dt>Verze profilu</dt><dd>{H(r.Version)}</dd><dt>Přijato</dt><dd>{Time(r.CreatedAt)}</dd>
            </dl></details>
            <form class="decision" data-identity="{(identity ? "yes" : "no")}" action="/approve/{path}" method="post">{Hidden(csrf)}
            <div class="line"><label for="ttl-{path}">Platnost v sekundách</label>
            <input id="ttl-{path}" type="number" name="ttlSeconds" required min="1" max="{ttl}" value="{ttl}"></div>
            <small>Nejvýše {ttl} s{(r.Deadline is { } end ? " · nejdéle do " + Time(end) : "")}</small>
            <div class="actions"><button type="submit" class="primary">{Icon("check")}{(identity ? "Ověřit a povolit jednou" : "Povolit jednou")}</button>{extra}</div>
            {(conversation ? "<small>Pro konverzaci lze stejný profil použít opakovaně do konce platnosti.</small>" : "")}
            </form>
            <form class="deny" action="/deny/{path}" method="post">{Hidden(csrf)}
            <input name="reason" placeholder="Důvod (volitelný)" aria-label="Důvod zamítnutí" maxlength="300">
            <button type="submit" class="danger">{Icon("x")}Zamítnout</button></form></article>
            """;
    }

    static string Editor(RegistryDocument settings, string csrf, SecurityStatus security)
    {
        var registry = settings.Revision.Length == 0
            ? "<p>Pokročilý editor příkazů a celého registru je vypnutý. Běžné úpravy najdete v <a class='button' href='#vault'>Trezoru</a>. Návrhy z chatu schvalujete v Žádostech. Pro ruční úpravy JSON spusťte broker s <code>CB_EDIT_REGISTRY=1</code>.</p>"
            : $"""
                <form id="profileEditor" class="stack">
                <label>Profil<select id="resource"></select></label>
                <label>Název profilu<input name="display" required maxlength="160"></label>
                <label>Další názvy služby<input name="aliases" maxlength="1024" placeholder="Názvy oddělené čárkou"></label>
                <label>K čemu slouží<input name="purpose" maxlength="320"><small>Popis a další názvy uvidí klienti v chatu. Nezadávejte tajné hodnoty.</small></label>
                <label>Maximální platnost v sekundách<input name="ttl" type="number" min="1" max="86400" placeholder="Podle prostředí"></label>
                <label>Povolení klienti<input name="clients" placeholder="ID oddělená čárkou"><small>Prázdný seznam povolí všechny spárované klienty.</small></label>
                <label>Deklarovaná oprávnění<input name="scopes" placeholder="např. repo.read, issues.read"><small>Skutečná oprávnění měňte u poskytovatele tokenu.</small></label>
                <label>Způsob předání<select name="bindingMode"><option value="legacy">Původní odkazy na proměnné</option><option value="typed">Typovaný údaj</option></select></label>
                <div id="typedProfile" class="stack" hidden>
                <label>Typ údaje<select name="credentialKind">{KindOptions()}</select></label>
                <label>Odkaz v trezoru<input name="credentialReference" placeholder="např. demo/prod/read/account"></label>
                <div><small>Předané proměnné prostředí</small><ul id="fieldMapping"></ul></div>
                <small>Použití typovaného údaje nahradí původní statické a dynamické vazby profilu.</small>
                </div>
                <div id="bindings" class="stack"></div>
                <label>Prostředí<select name="environment">
                    <option value="LocalTest">Lokální</option><option value="Dev">Vývoj</option>
                    <option>Sandbox</option><option>Staging</option><option value="Prod">Produkce</option>
                    <option value="ProdAdmin">Produkce · správce</option></select></label>
                <label>Schválení přístupu<select name="approvalMode">
                    <option value="Auto">Automaticky</option><option value="Manual">Ručně</option>
                    <option value="Identity">S ověřením identity</option></select></label>
                <small id="approvalHint"></small>
                <button class="secondary">Připravit změny</button></form>
                <p id="changes" role="status"></p>
                <p>Zadávejte pouze odkazy na trezor. Změny profilů zruší jejich žádosti, oprávnění a běžící úlohy. Záloha se uloží s příponou .previous.</p>
                <form method="post" action="/manage/settings" class="stack">{Hidden(csrf)}
                <input type="hidden" name="id" value="{H(settings.Revision)}">
                <details id="advanced"><summary>Pokročilá konfigurace JSON</summary>
                <textarea aria-label="Konfigurace JSON" name="json" rows="20" spellcheck="false" required>{H(settings.Json)}</textarea></details>
                <label><input required type="checkbox" name="confirm" value="yes">Zkontroloval jsem příkazy a změny přístupů</label>
                <button class="primary">Ověřit a uložit</button></form>
                """;
        return $"""
            <section id="settings" class="view" hidden>{SecurityPanel(security, csrf)}<article class="panel editor"><h2>{Icon("settings")}Registr profilů</h2>
            {registry}</article><article class="panel editor"><h2>Bezpečnost místní správy</h2>
            <p>Správa je určena pro důvěryhodný účet. Zapněte ověření při otevření, pokud má zamknutí vyžadovat nové přihlášení. Pro citlivou produkci použijte oddělený účet pro agenta.</p></article></section>
            """;
    }
    static string VaultImport(string csrf) => $"""
            <details id="vaultImport" class="panel editor"><summary>Samostatný import do trezoru</summary>
            <h2 id="importTitle">Samostatný údaj</h2>
            <p>Uloženou hodnotu nelze znovu zobrazit. Výměna zruší související přístupy a zastaví procesy. Původní token odvolejte také u poskytovatele.</p>
            <form id="credentialForm" class="stack" autocomplete="off" method="post" enctype="multipart/form-data" action="/manage/credential">{Hidden(csrf)}
            <label>Odkaz v trezoru<input name="id" required placeholder="např. demo/prod/read/account"></label>
            <label>Projekt vlastníka<input name="owner" required maxlength="80" pattern="[A-Za-z0-9._\-]+" placeholder="např. demo"></label>
            <label>Typ údaje<select name="kind">{KindOptions()}</select></label>
            {CredentialFields()}
            <small>Celkový limit hodnot je 24 KiB v UTF-8 včetně Base64.</small>
            <label>Platnost do (volitelná)<input name="expiry" type="datetime-local"></label>
            <label><input type="checkbox" required name="confirm" value="yes">Potvrzuji uložení a případné nahrazení údaje</label>
            <button class="primary">Uložit typovaný údaj</button></form>
            <details class="legacy-secret"><summary>Původní zápis jedné tajné hodnoty</summary>
            <form class="stack" autocomplete="off" method="post" action="/manage/secret">{Hidden(csrf)}
            <label>Odkaz v trezoru<input name="id" required placeholder="např. demo/prod/read/token"></label>
            <label>Projekt vlastníka<input name="owner" required maxlength="80" pattern="[A-Za-z0-9._\-]+" placeholder="např. demo"></label>
            <label>Platnost do (volitelná)<input name="expiry" type="datetime-local"></label>
            {(Desktop ? "<small>Novou hodnotu zadáte v samostatném okně.</small>" : "<label>Nová tajná hodnota<input name='value' required type='password' autocomplete='new-password'></label>")}
            <label><input type="checkbox" required name="confirm" value="yes">Potvrzuji uložení a případné nahrazení hodnoty</label>
            <button class="primary">Uložit do trezoru</button></form></details><button type="button" id="cancelImport">Zavřít</button></details>
            """;
}
