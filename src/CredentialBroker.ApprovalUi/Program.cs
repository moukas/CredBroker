using System.Net;
using System.Security.Cryptography;
using System.Text;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;

var builder = WebApplication.CreateBuilder(args);
var port = int.TryParse(Environment.GetEnvironmentVariable("CB_UI_PORT"), out var configuredPort) ? configuredPort : 17643;
var originUrl = $"http://127.0.0.1:{port}";
builder.WebHost.UseUrls(originUrl);
var app = builder.Build();

var home = BrokerPaths.ResolveHome();
var adminToken = Environment.GetEnvironmentVariable("CB_ADMIN_TOKEN");
var admin = new LocalRpcClient(TransportEndpoints.Admin(home), "local-approval-ui", adminToken: adminToken);
var csrfToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

app.Use(async (context, next) =>
{
    if (!string.Equals(context.Request.Host.Value, $"127.0.0.1:{port}", StringComparison.Ordinal))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    // A no-referrer document submits HTML forms with Origin: null in Chromium.
    // Preserve the local origin for same-origin posts and suppress external referrers.
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    context.Response.Headers["Cache-Control"] = "no-store";
    await next();
});

app.MapGet("/", async () =>
{
    try
    {
        var pending = await admin.CallAsync<List<PendingRequestView>>("admin.requests.pending");
        var inventory = await admin.CallAsync<AccessInventory>("admin.access.list");
        var profiles = await admin.CallAsync<ResourceView[]>("admin.resources.list");
        var clients = await admin.CallAsync<ClientView[]>("admin.clients.list");
        var settings = await admin.CallAsync<RegistryDocument>("admin.settings");
        var audit = await admin.CallAsync<AuditSummary[]>("admin.audit");
        return Results.Content(RenderPage(pending, csrfToken, inventory, profiles, clients, settings, audit), "text/html; charset=utf-8");
    }
    catch (Exception ex)
    {
        return Results.Content(RenderError(ex.Message), "text/html; charset=utf-8", statusCode: 503);
    }
});

app.MapPost("/approve/{requestId}", async (string requestId, HttpRequest request) =>
{
    var form = await request.ReadFormAsync();
    if (!IsValidApprovalPost(request, form["csrf"].FirstOrDefault(), csrfToken))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    int? ttl = null;
    if (int.TryParse(form["ttlSeconds"].FirstOrDefault(), out var parsed) && parsed > 0)
        ttl = parsed;

    await admin.CallAsync<GrantRecord>(
        "admin.request.approve",
        new ApproveRequestInput(requestId, ttl, Environment.UserName, form["reusable"] == "true"));

    return Results.Redirect("/");
});

app.MapPost("/deny/{requestId}", async (string requestId, HttpRequest request) =>
{
    var form = await request.ReadFormAsync();
    if (!IsValidApprovalPost(request, form["csrf"].FirstOrDefault(), csrfToken))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    var reason = form["reason"].FirstOrDefault();

    await admin.CallAsync<SimpleStatusOutput>(
        "admin.request.deny",
        new DenyRequestInput(requestId, reason, Environment.UserName));

    return Results.Redirect("/");
});

app.MapGet("/api/pending", async () =>
    Results.Ok(await admin.CallAsync<List<PendingRequestView>>("admin.requests.pending")));

app.MapPost("/manage/{action}", async (string action, HttpRequest request) =>
{
    var form = await request.ReadFormAsync();
    if (!IsValidApprovalPost(request, form["csrf"], csrfToken))
        return Results.StatusCode(403);
    var id = form["id"].ToString();
    if (form["confirm"] != "yes") return Results.BadRequest("Confirmation required.");
    switch (action)
    {
        case "revoke":
            await admin.CallAsync<SimpleStatusOutput>("admin.grant.revoke", new RevokeGrantInput(id));
            break;
        case "unpair":
            await admin.CallAsync<SimpleStatusOutput>("admin.client.revoke", new RevokeClientInput(id));
            break;
        case "settings":
            try
            {
                await admin.CallAsync<SimpleStatusOutput>("admin.settings.save", new RegistryDocument(id, form["json"].ToString()));
            }
            catch (Exception)
            {
                return Results.BadRequest("Could not save. Reload, validate the JSON and check the registry permissions.");
            }
            break;
        case "secret":
            if (string.IsNullOrWhiteSpace(form["value"])) return Results.BadRequest("Missing credential.");
            await admin.CallAsync<SimpleStatusOutput>("admin.secret.put",
                new SecretPutInput(id, form["value"].ToString(), form["owner"].ToString()));
            break;
        default: return Results.NotFound();
    }
    return Results.Redirect("/");
});

app.Run();

static string RenderPage(IReadOnlyList<PendingRequestView> pending, string csrfToken, AccessInventory inventory, ResourceView[] profiles, ClientView[] clients, RegistryDocument settings, AuditSummary[] audit)
{
    var body = new StringBuilder();

    if (pending.Count == 0)
    {
        body.Append("<div class='empty'>No pending access requests.</div>");
    }
    else
    {
        foreach (var item in pending)
        {
            var envClass = item.Environment.ToString().ToLowerInvariant();
            body.Append($"""
<section class="card">
  <div class="row">
    <span class="badge {envClass}">{H(item.Environment.ToString())}</span>
    <code>{H(item.RequestId)}</code>
  </div>
  <h2>{H(item.ResourceDisplayName)}</h2>
  <dl>
    <dt>Resource</dt><dd><code>{H(item.ResourceId)}</code></dd>
    <dt>Client</dt><dd>{H(item.PrincipalId)}</dd>
    <dt>Conversation</dt><dd>{H(item.ConversationId ?? "—")} · {(item.VerifiedConversation ? "Dedicated token" : "Unverified label")}</dd>
    <dt>Target</dt><dd>{H(item.Endpoint ?? "Local")} · {H(item.ProfileId ?? item.ResourceId)}</dd>
    <dt>Project (unverified)</dt><dd>{H(item.Project)}</dd>
    <dt>Operations</dt><dd>{H(string.Join(", ", item.Operations))}</dd>
    <dt>Delivery</dt><dd>{H(item.Delivery.ToString())} {H(item.ScriptMode == null ? "" : "· PowerShell " + item.ScriptMode)}</dd>
    <dt>Workload</dt><dd><code>{H(item.Workload ?? "Unavailable")}</code></dd>
    <dt>Declared scopes</dt><dd>{H(string.Join(", ", item.Permissions ?? []))}</dd>
    <dt>Requested TTL</dt><dd>{item.RequestedTtlSeconds} s</dd>
    <dt>Created</dt><dd>{H(item.CreatedAt.ToString("u"))}</dd>
  </dl>
  <div class="reason"><strong>Agent-provided reason (untrusted):</strong><br>{H(item.Reason ?? "(none)")}</div>
  <div class="actions">
    <form method="post" action="/approve/{Uri.EscapeDataString(item.RequestId)}">
      <input type="hidden" name="csrf" value="{H(csrfToken)}">
      <input name="ttlSeconds" type="number" min="1" max="{item.RequestedTtlSeconds}" value="{item.RequestedTtlSeconds}">
      <button class="approve" type="submit">Approve once</button>
      {(item.Reusable && item.VerifiedConversation ? "<button class='approve' type='submit' name='reusable' value='true'>Approve for conversation</button>" : "")}
    </form>
    <form method="post" action="/deny/{Uri.EscapeDataString(item.RequestId)}">
      <input type="hidden" name="csrf" value="{H(csrfToken)}">
      <input name="reason" placeholder="Optional reason">
      <button class="deny" type="submit">Deny</button>
    </form>
  </div>
</section>
""");
        }
    }

    return $$"""
<!doctype html>
<html>
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Credential Broker Approval</title>
<style>
* {box-sizing:border-box} nav {display:flex;flex-wrap:wrap;gap:16px;margin:18px 0}
a {color:#11685c;text-decoration:none;font-weight:600} h1 {letter-spacing:-1px}
h2 {font-size:20px;margin-top:28px} small, .muted {color:#59636e}
.entry {padding:14px 0;border-bottom:1px solid #e6e9ed;overflow-wrap:anywhere}
.entry:last-child {border:0} form {flex-wrap:wrap;align-items:center}
input {min-width:0;max-width:100%} .entry form {margin-top:8px}
@media(max-width:600px){.row{flex-wrap:wrap} body dl{grid-template-columns:1fr} dd{overflow-wrap:anywhere} }
body { font-family: Segoe UI, sans-serif; max-width: 980px; margin: 32px auto; padding: 0 18px; background: #f5f6f8; color: #1f2328; }
header { margin-bottom: 24px; }
.warning { background: #fff3cd; border: 1px solid #e7c75b; padding: 12px 16px; border-radius: 8px; }
.card { background: white; border: 1px solid #d8dee4; border-radius: 10px; padding: 18px; margin: 16px 0; box-shadow: 0 1px 2px rgba(0,0,0,.04); }
.row { display:flex; justify-content:space-between; gap:12px; align-items:center; }
.badge { padding: 4px 8px; border-radius: 999px; font-weight: 600; background: #ddd; }
.badge.prod { background:#ffd8d8; } .badge.staging { background:#ffe7bf; } .badge.dev { background:#d9ecff; } .badge.localtest { background:#dcf4e4; }
dl { display:grid; grid-template-columns: 150px 1fr; gap:7px 12px; }
dt { color:#59636e; } dd { margin:0; }
.reason { background:#f6f8fa; padding:10px; border-radius:6px; margin:12px 0; }
.actions { display:flex; gap:12px; flex-wrap:wrap; }
form { display:flex; gap:8px; }
input { padding:8px; border:1px solid #c6ccd2; border-radius:6px; }
button { padding:8px 14px; border:0; border-radius:6px; cursor:pointer; font-weight:600; }
.approve { background:#2da44e; color:white; } .deny { background:#cf222e; color:white; }
.empty { background:white; padding:24px; border-radius:10px; }
code { word-break: break-all; }
</style>
</head>
<body>
<header>
<h1>Credential Broker</h1>
<nav><a href="#requests">Requests ({{pending.Count}})</a><a href="#access">Access ({{inventory.Sessions.Length}} sessions)</a><a href="#profiles">Profiles ({{profiles.Length}})</a><a href="#clients">Clients</a><a href="#vault">Vault</a><a href="#settings">Settings</a><a href="#audit">Audit</a><a href="/">Refresh</a></nav>
<div class="warning"><strong>Prototype only.</strong> Loopback binding is not strong approver authentication. A production profile needs a separate trust boundary and verified user presence.</div>
</header>
<h2 id="requests">Pending requests</h2>
{{body}}
{{Dashboard.Render(inventory, profiles, clients, csrfToken, settings, audit)}}
</body>
</html>
""";
}

static string RenderError(string message) => $$"""
<!doctype html><html><body style="font-family:Segoe UI,sans-serif;max-width:800px;margin:40px auto">
<h1>Credential Broker Approval</h1>
<p>Broker is unavailable.</p>
<pre>{{H(message)}}</pre>
</body></html>
""";

static string H(string value) => WebUtility.HtmlEncode(value);

bool IsValidApprovalPost(HttpRequest request, string? suppliedToken, string expectedToken)
{
    var origin = request.Headers["Origin"].FirstOrDefault();
    if (!string.Equals(origin, originUrl, StringComparison.Ordinal))
        return false;

    var fetchSite = request.Headers["Sec-Fetch-Site"].FirstOrDefault();
    if (fetchSite is not null && !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
        return false;

    if (string.IsNullOrEmpty(suppliedToken))
        return false;

    var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedToken));
    var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedToken));
    return CryptographicOperations.FixedTimeEquals(suppliedHash, expectedHash);
}
