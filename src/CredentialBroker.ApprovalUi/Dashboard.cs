using System.Net;
using System.Text;
using CredentialBroker.Contracts;

internal static class Dashboard
{
    private static string H(string? text) => WebUtility.HtmlEncode(text ?? "");

    public static string Render(AccessInventory inventory, ResourceView[] profiles, ClientView[] clients, string csrf, RegistryDocument settings, AuditSummary[] audit)
    {
        var html = new StringBuilder();
        var hidden = $"<input type='hidden' name='csrf' value='{H(csrf)}'>";
        string ActionForm(string action, string id, string label) =>
            $"<form method='post' action='/manage/{action}'>{hidden}<input type='hidden' name='id' value='{H(id)}'>" +
            $"<label><input required type='checkbox' name='confirm' value='yes'> Stop affected work</label><button class='deny'>{label}</button></form>";
        html.Append("<h2 id='access'>Conversations &amp; processes</h2><section class='card'>");
        if (inventory.Sessions.Length == 0) html.Append("No open sessions.");
        foreach (var session in inventory.Sessions)
        {
            html.Append($"<div class='entry'><strong>{H(session.ConversationId ?? session.Id)}</strong> · " +
                $"{(session.VerifiedConversation ? "Dedicated token" : "Unverified · single use")} · {H(session.Project)}" +
                $"<br><small>{H(session.PrincipalId)} · expires {session.ExpiresAt:u}</small>");
            foreach (var grant in inventory.Grants.Where(g => g.SessionId == session.Id && g.ParentConsentId == null))
            {
                html.Append($"<p><b>{H(grant.ResourceId)}</b> · {(grant.IsConsent ? "Conversation" : "Single use")} · {grant.ExpiresAt:u}</p>");
                var children = inventory.Grants.Where(g => g.ParentConsentId == grant.Id).Select(g => g.Id).ToHashSet();
                foreach (var job in inventory.Executions.Where(e => e.GrantId == grant.Id || children.Contains(e.GrantId)))
                    html.Append($"<div><code>{H(job.Id)}</code> · {job.State}</div>");
                html.Append(ActionForm("revoke", grant.Id, "Revoke access"));
            }
            html.Append("</div>");
        }
        html.Append("</section><h2 id='profiles'>Servers &amp; policies</h2>");
        foreach (var server in profiles.GroupBy(r => r.ServerId))
        {
            html.Append($"<section class='card'><strong>{H(server.Key)}</strong>");
            foreach (var r in server)
                html.Append($"<div class='entry'><span class='badge {r.Environment.ToString().ToLowerInvariant()}'>{r.Environment}</span> " +
                    $"{H(r.DisplayName)} · {H(r.ProfileId)} · {H(r.Endpoint)}<br>" +
                    $"<small>{H(r.CredentialKind)} · {H(string.Join(", ", r.AllowedOperations))} · {r.ApprovalMode} · " +
                    $"Declared permissions {H(string.Join(", ", r.Permissions ?? []))} · {H(r.Version[..12])}</small></div>");
            html.Append("</section>");
        }
        html.Append("<h2 id='clients'>Paired clients</h2><section class='card'>");
        if (clients.Length == 0) html.Append("Pair a client using the admin CLI.");
        foreach (var c in clients)
            html.Append($"<div class='entry'><strong>{H(c.ClientId)}</strong> · {H(c.PeerIdentity)} · {c.PairedAt:u}" +
                ActionForm("unpair", c.ClientId, "Unpair client") + "</div>");
        html.Append($"""
            </section><h2 id="vault">Vault</h2><section class="card">
            <details><summary>Import or rotate a credential</summary>
            <p>Replacing a value invalidates pending requests and stops managed jobs for affected profiles. Revoke old tokens at the provider separately.</p>
            <form method="post" autocomplete="off" action="/manage/secret">{hidden}
            <input name="id" required placeholder="Vault reference"><input name="owner" required placeholder="Owner project">
            <input name="value" required type="password" autocomplete="new-password" placeholder="New secret">
            <label><input type="checkbox" required name="confirm" value="yes"> Confirm replacement</label>
            <button class="approve">Save credential</button></form></details></section>
            """);
        html.Append("<h2 id='settings'>Registry settings</h2><section class='card'>");
        if (settings.Revision.Length == 0)
            html.Append("Registry editing disabled. Start BrokerHost with CB_EDIT_REGISTRY=1 to enable local editing.");
        else
            html.Append($"""
                <details><summary>Edit servers, profiles and policies</summary>
                <p>Use vault references only. Changes affect registered commands and credential access. Changed and deleted profiles lose existing approvals and managed jobs. A backup is saved as .previous.</p>
                <form method="post" action="/manage/settings">{hidden}
                <input type="hidden" name="id" value="{H(settings.Revision)}">
                <textarea style="width:100%" name="json" rows="24" spellcheck="false" required>{H(settings.Json)}</textarea>
                <label><input required type="checkbox" name="confirm" value="yes"> I reviewed the commands and access changes</label>
                <button class="approve">Validate and apply</button></form></details>
                """);
        html.Append("</section><h2 id='audit'>Recent audit events</h2><section class='card'>");
        if (audit.Length == 0) html.Append("No recent events.");
        foreach (var row in audit)
            html.Append($"<div class='entry'><small>{row.Timestamp:u}</small> · {H(row.EventType)} · {H(row.ResourceId)} · {H(row.Decision)}</div>");
        html.Append("</section>");
        return html.ToString();
    }
}
