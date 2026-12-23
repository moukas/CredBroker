global using System.IO;
using static CredentialBroker.Contracts.UiLanguage;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;
using Microsoft.AspNetCore.Http.Features;

var testHttp = args.Contains("--test-http") && Environment.GetEnvironmentVariable("CB_TEST_HTTP") == "1"
    && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_HOME"));
Dashboard.Desktop = !testHttp;
var home = BrokerPaths.ResolveHome();
CredentialBroker.Contracts.UiLanguage.Initialize(home);
var adminToken = LocalLaunch.AdminToken();
foreach (var key in new[] { "CB_VAULT_PASSPHRASE", "CB_CLIENT_TOKEN", "CB_ENV_FILE", "CB_HA_WEBHOOK_URL",
    "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "WEBVIEW2_USER_DATA_FOLDER",
    "WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER", "WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER" })
    Environment.SetEnvironmentVariable(key, null);
var admin = new LocalRpcClient(TransportEndpoints.Admin(home), "local-approval-ui", adminToken: adminToken);
var csrfToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
var desktop = new DesktopServer(admin, csrfToken);
var builder = WebApplication.CreateBuilder(Array.Empty<string>());
builder.Services.Configure<FormOptions>(options => options.MemoryBufferThreshold = 128 * 1024);
var port = int.TryParse(Environment.GetEnvironmentVariable("CB_UI_PORT"), out var configuredPort) ? configuredPort : 17643;
var originUrl = testHttp ? $"http://127.0.0.1:{port}" : DesktopServer.Origin;
if (testHttp) builder.WebHost.UseUrls(originUrl);
else
{
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton<Microsoft.AspNetCore.Hosting.Server.IServer>(desktop);
}
var app = builder.Build();

app.Use(async (context, next) =>
{
    if (!string.Equals(context.Request.Host.Value, new Uri(originUrl).Authority, StringComparison.Ordinal))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    // A no-referrer document submits HTML forms with Origin: null in Chromium.
    // Preserve the local origin for same-origin posts and suppress external referrers.
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    context.Response.Headers["Cache-Control"] = "no-store";
    try { await next(); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        var conflict = ex is RpcCallException { Code: "stale_security" or "invalid_state" or "grant_not_found" or "session_not_found"
            or "profile_changed" or "client_not_paired" or "request_not_found" or "credential_expired" or "stale_vault" or "secret_not_found" };
        context.Response.StatusCode = conflict ? 409 : ex is RpcCallException ? 400 : 503;
        var message = ex is RpcCallException { Code: "stale_vault" or "secret_not_found" } ? T("Údaj nebo propojené profily se změnily. Otevřete položku znovu.")
            : ex is RpcCallException { Code: "invalid_expiry" } ? T("Zadejte platnost v budoucnosti.")
            : ex is RpcCallException { Code: "credential_unavailable" or "secret_expired" or "credential_disabled" } ? T("Tento údaj je vypnutý nebo jeho platnost skončila.")
            : ex is RpcCallException { Code: "duplicate_access" } ? T("Tento název už na serveru v daném prostředí používáte. Zvolte jiný název přístupu.")
            : ex is RpcCallException { Code: "invalid_discovery" } ? T("Použijte nejvýše 16 aliasů do 100 znaků a krátký popis.")
            : ex is RpcCallException { Code: "provider_denied" } ? T("Služba požadavek odmítla. Zkontrolujte platnost a oprávnění tokenu.")
            : ex is RpcCallException { Code: "provider_unavailable" } ? T("Služba ověření nepotvrdila. Zkuste to později.")
            : ex is RpcCallException { Code: "invalid_env" or "env_unavailable" } ? T("Proměnnou nelze bezpečně načíst. Zkontrolujte soubor a požádejte o nový návrh.")
            : ex is RpcCallException { Code: "invalid_proposal" } ? T("Vyberte program nebo pouze test předání. Vyžádejte si nový návrh.")
            : ex is RpcCallException { Code: "invalid_access" } ? T("Zkontrolujte server, adresu, oprávnění a pravidlo schválení.")
            : ex is RpcCallException { Code: "invalid_program" } ? T("Zadejte úplnou cestu k místnímu spustitelnému programu.")
            : ex is RpcCallException { Code: "invalid_credential" } ? T("Zkontrolujte formát a povinná pole přihlašovacího údaje.")
            : ex is RpcCallException { Code: "stale_registry" } ? T("Registr se změnil. Obnovte stránku a zkuste to znovu.")
            : ex is RpcCallException { Code: "identity_unavailable" } ? T("Ověření identity není dostupné. Zkontrolujte nastavení operačního systému.")
            : ex is RpcCallException { Code: "identity_busy" } ? T("Probíhá jiné ověření identity. Po jeho dokončení to zkuste znovu.")
            : ex is RpcCallException { Code: "backup_changed" } ? Dashboard.B("Změnil se archiv nebo nastavení. Načtěte stránku znovu.", "Archive or settings changed. Reload this page.")
            : ex is RpcCallException { Code: "backup_conflict" } ? Dashboard.B("Vyberte pouze chybějící údaje.", "Select only missing credentials.")
            : ex is RpcCallException { Code: "invalid_backup" } ? Dashboard.B("Zkontrolujte cestu, klíč, heslo a archiv.", "Check the path, key, password and archive.")
            : ex is RpcCallException { Code: "identity_denied" } ? T("Identita nebyla ověřena. Přístup nebyl udělen.")
            : conflict ? T("Požadavek již není aktuální. Zkontrolujte frontu.")
            : ex is RpcCallException ? T("Broker změnu nepřijal. Zkontrolujte zadané údaje.")
            : T("Broker není dostupný. Zkontrolujte běh služby a připojení.");
        if (context.Request.Path == "/")
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(Dashboard.Offline(message));
        }
        else await context.Response.WriteAsync(message);
    }
});

foreach (var name in new[] { "dashboard.css", "dashboard.js" })
{
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("CredentialBroker.ApprovalUi." + name)!;
    using var reader = new StreamReader(stream);
    var asset = reader.ReadToEnd();
    app.MapGet("/" + name, () => Results.Text(asset, name.EndsWith(".js") ? "text/javascript" : "text/css"));
}

async Task<IResult> DashboardResult(bool partial, CancellationToken ct)
{
    var snapshot = await admin.CallAsync<AdminSnapshot>("admin.snapshot", cancellationToken: ct);
    var clients = await admin.CallAsync<ClientView[]>("admin.clients.list", cancellationToken: ct);
    var audit = await admin.CallAsync<AuditSummary[]>("admin.audit", cancellationToken: ct);
    var vault = await admin.CallAsync<VaultItem[]>("admin.vault.list", cancellationToken: ct);
    var settings = partial ? null : await admin.CallAsync<RegistryDocument>("admin.settings", cancellationToken: ct);
    var advanced = partial ? await admin.CallAsync<bool>("admin.settings.enabled", cancellationToken: ct) : settings!.Revision.Length > 0;
    var security = partial ? null : await admin.CallAsync<SecurityStatus>("admin.security", cancellationToken: ct);
    var backups = partial || !Dashboard.Desktop ? null : await admin.CallAsync<BackupStatus>("admin.backup.status", cancellationToken: ct);
    return Results.Content(Dashboard.Render(snapshot, clients, audit, csrfToken, settings, vault, advanced, security, backups), "text/html; charset=utf-8");
}

app.MapGet("/", (CancellationToken ct) => DashboardResult(false, ct));
app.MapGet("/live", (CancellationToken ct) => DashboardResult(true, ct));

static IResult Done(HttpRequest request) =>
    request.Headers["X-CB-UI"] == "1" ? Results.NoContent() : Results.Redirect("/");

app.MapPost("/proposal/{requestId}", async (string requestId, HttpRequest request, CancellationToken ct) =>
{
    var limit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 96 * 1024;
    var form = await request.ReadFormAsync(ct);
    if (!IsValidApprovalPost(request, form["csrf"], csrfToken)) return Results.StatusCode(403);
    if (form["confirm"] != "yes") return Results.BadRequest(T("Potvrďte zápis do trezoru."));
    string? content = form["projectLiteral"].FirstOrDefault();
    if (form.Files.GetFile("dotenv") is { } file)
    {
        if (file.Length is <= 0 or > 65536) return Results.BadRequest(T("Vyberte soubor .env do 64 KiB."));
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        try { content = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length); }
        catch (DecoderFallbackException) { return Results.BadRequest(T("Soubor musí být v UTF-8.")); }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
    }
    var executable = form["executable"].ToString().Trim();
    var arguments = form["arguments"].ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    await admin.CallAsync<SimpleStatusOutput>("admin.proposal.approve",
        new ProposalApproval(requestId, executable.Length == 0 ? null : executable, arguments, content, form["checkOnly"] == "yes"),
        cancellationToken: ct);
    return Done(request);
});

app.MapPost("/approve/{requestId}", async (string requestId, HttpRequest request) =>
{
    var form = await request.ReadFormAsync();
    if (!IsValidApprovalPost(request, form["csrf"].FirstOrDefault(), csrfToken))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    int? ttl = null;
    if (form.ContainsKey("ttlSeconds"))
    {
        if (!int.TryParse(form["ttlSeconds"], out var parsed) || parsed <= 0)
            return Results.BadRequest(T("Zadejte platnost v celých sekundách."));
        ttl = parsed;
    }

    await admin.CallAsync<GrantRecord>(
        "admin.request.approve",
        new ApproveRequestInput(requestId, ttl, Environment.UserName, form["reusable"] == "true"), request.HttpContext.RequestAborted);

    return Done(request);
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

    return Done(request);
});

app.MapGet("/api/expiry", async (CancellationToken ct) =>
    Results.Ok(Dashboard.ExpiryNotices(await admin.CallAsync<VaultItem[]>("admin.vault.list", cancellationToken: ct), DateTimeOffset.UtcNow)));

app.MapGet("/api/pending", async () =>
    Results.Ok(await admin.CallAsync<List<PendingRequestView>>("admin.requests.pending")));

app.MapPost("/manage/credential", (HttpRequest request, CancellationToken ct) => Import(request, false, ct));
app.MapPost("/manage/create", (HttpRequest request, CancellationToken ct) => Import(request, true, ct));

async Task<IResult> Import(HttpRequest request, bool create, CancellationToken ct)
{
    // Bound multipart uploads before reading the form. Values are never returned to the browser.
    if (request.ContentLength is > 128 * 1024) return Results.BadRequest(T("Soubor je příliš velký."));
    var sizeLimit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (sizeLimit is { IsReadOnly: false }) sizeLimit.MaxRequestBodySize = 128 * 1024;
    var form = await request.ReadFormAsync(ct);
    if (!IsValidApprovalPost(request, form["csrf"], csrfToken)) return Results.StatusCode(403);
    if (form["confirm"] != "yes") return Results.BadRequest(T("Potvrďte změnu."));
    var kind = form["kind"].ToString();
    var spec = CredentialCatalog.Kinds.FirstOrDefault(k => k.Kind == kind);
    var reference = form["id"].ToString().Trim();
    var owner = form["owner"].ToString().Trim();
    if (spec is null || !create && (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(owner)))
        return Results.BadRequest(T("Vyplňte druh údaje, odkaz a projekt."));
    int? ttl = null;
    var ttlText = form["ttl"].ToString();
    if (ttlText.Length > 0)
    {
        if (!int.TryParse(ttlText, out var seconds) || seconds is < 60 or > 2592000)
            return Results.BadRequest(T("Platnost musí být 60 až 2592000 sekund."));
        ttl = seconds;
    }
    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
    var totalBytes = 0;
    foreach (var field in spec.Fields)
    {
        var value = form["field." + field.Name].ToString();
        var file = form.Files.GetFile("file." + field.Name);
        if (file is not null && file.Length > 0)
        {
            if (value.Length > 0 || file.Length > 24576)
                return Results.BadRequest(T("Použijte pro každou hodnotu text nebo soubor do 24 KiB."));
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var bytes = buffer.ToArray();
            try
            {
                var start = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
                value = field.Name.EndsWith("Base64", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToBase64String(bytes) : new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
            }
            catch (DecoderFallbackException) { return Results.BadRequest(T("Textový soubor musí být v UTF-8.")); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        totalBytes += Encoding.UTF8.GetByteCount(value);
        if (totalBytes > 24576 || (!field.Optional && string.IsNullOrWhiteSpace(value)))
            return Results.BadRequest(T("Vyplňte povinné hodnoty do celkového limitu 24 KiB."));
        if (value.Length > 0) fields.Add(field.Name, value);
    }
    if (!ReadExpiry(form, out var expiresAt)) return Results.BadRequest(T("Zkontrolujte datum platnosti."));
    if (create)
    {
        string Text(string name) => form[name].ToString().Trim();
        string? Optional(string name) => Text(name) is { Length: > 0 } value ? value : null;
        if (!Enum.TryParse<BrokerEnvironment>(Text("environment"), out var env) ||
            !Enum.TryParse<ApprovalMode>(Text("approvalMode"), out var mode) ||
            Text("delivery") is not ("check" or "custom" or "ssh.exec" or "ssh.agent" or "teamcity.builds.latest" or "jira.issue.status") ||
            (Text("delivery") == "custom") != (Optional("executable") != null))
            return Results.BadRequest(T("Zkontrolujte prostředí, program a způsob schválení."));
        var input = new CreateAccessInput(Text("server"), Optional("endpoint"), Text("display"), env, mode,
            Text("permissions").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Text("client"), Optional("executable"),
            Text("arguments").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            kind, fields, ttl,
            Text("aliases").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Optional("purpose"), expiresAt, Text("delivery") is "check" or "custom" or "ssh.exec" or "ssh.agent" ? null :
                new ConnectorSetup(Text("delivery"), Text("apiTarget"), Optional("tokenEndpoint"),
                    Optional("publicClient"), Optional("oauthScope"), Optional("revocationEndpoint")),
            Text("delivery") is "ssh.exec" or "ssh.agent" ? new SshSetup(Text("sshUser"), Text("fingerprint"),
                Text("delivery") == "ssh.agent" ? null : Text("sshCommand")) : null,
            Text("restricted") == "yes");
        await admin.CallAsync<SimpleStatusOutput>("admin.access.create", input, cancellationToken: ct);
        return Done(request);
    }
    await admin.CallAsync<SimpleStatusOutput>("admin.credential.put",
        new CredentialPutInput(reference, kind, fields, owner, ttl, form["revision"].FirstOrDefault(), expiresAt), cancellationToken: ct);
    return Done(request);
}

static bool ReadExpiry(IFormCollection form, out DateTimeOffset? expires)
{
    expires = null;
    if (string.IsNullOrEmpty(form["expiresAt"])) return true;
    if (!DateTimeOffset.TryParseExact(form["expiresAt"], "O", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out var instant) &&
        !DateTimeOffset.TryParseExact(form["expiresAt"], "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out instant)) return false;
    expires = instant.ToUniversalTime();
    return expires > DateTimeOffset.UtcNow;
}

app.MapPost("/manage/{action}", async (string action, HttpRequest request) =>
{
    var form = await request.ReadFormAsync();
    if (!IsValidApprovalPost(request, form["csrf"], csrfToken))
        return Results.StatusCode(403);
    var id = form["id"].ToString();
    if (form["confirm"] != "yes") return Results.BadRequest(T("Potvrďte změnu."));
    switch (action)
    {
        case "backup":
            if (!Dashboard.Desktop) return Results.StatusCode(403);
            string? BackupField(string name) => form[name].FirstOrDefault();
            var backup = new BackupRequest(form["op"].ToString(), form["revision"].ToString(),
                BackupField("directory"), BackupField("keyFile"), BackupField("archive"), BackupField("field.backupPassword"),
                BackupField("fingerprint"), BackupField("selection"), BackupField("digest"), BackupField("interval"));
            return Results.Json(await admin.CallAsync<BackupResult>("admin.backup.execute", backup,
                cancellationToken: request.HttpContext.RequestAborted), BrokerJson.Options);
        case "language":
            var language = form["language"].ToString();
            if (language is not ("cs" or "en")) return Results.BadRequest();
            UiLanguage.Save(language);
            break;
        case "verify":
            await admin.CallAsync<SimpleStatusOutput>("admin.security.test", cancellationToken: request.HttpContext.RequestAborted);
            break;
        case "security":
            ApprovalMode Minimum(string key) => Enum.TryParse<ApprovalMode>(form[key].ToString(), out var m) ? m : (ApprovalMode)(-1);
            var prefs = new SecurityPreferences(id, form.ContainsKey("verifyOpen"), form.ContainsKey("verifyEdits"),
                form.ContainsKey("verifyPairing"), int.TryParse(form["idle"], out var minutes) ? minutes : 0,
                form.ContainsKey("allowProd"), Minimum("LocalTest"), Minimum("Dev"), Minimum("Sandbox"),
                Minimum("Staging"), Minimum("Prod"), Minimum("ProdAdmin"));
            if (!prefs.Valid()) return Results.BadRequest(T("Zkontrolujte pravidla zabezpečení."));
            await admin.CallAsync<SecurityPreferences>("admin.security.save", prefs, request.HttpContext.RequestAborted);
            break;
        case "vault-edit":
            string Field(string name) => form[name].ToString().Trim();
            string? Optional(string name) => Field(name) is { Length: > 0 } value ? value : null;
            string[] ListField(string name) => Field(name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!Enum.TryParse<ApprovalMode>(Field("mode"), out var mode)) return Results.BadRequest(T("Zvolte schválení."));
            await admin.CallAsync<SimpleStatusOutput>("admin.vault.edit", new VaultProfileEdit(id, Field("version"),
                Field("display"), Optional("endpoint"), Optional("purpose"), ListField("aliases"), ListField("permissions"), mode));
            break;
        case "vault":
            await admin.CallAsync<SimpleStatusOutput>("admin.vault.manage",
                new VaultAction(id, form["revision"].ToString(), form["operation"].ToString()));
            break;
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
            catch (RpcCallException ex) when (ex.Code.StartsWith("identity_", StringComparison.Ordinal)) { throw; }
            catch (Exception)
            {
                return Results.BadRequest(T("Konfiguraci nelze uložit. Zkontrolujte JSON, oprávnění a aktuálnost verze."));
            }
            break;
        case "secret":
            if (string.IsNullOrWhiteSpace(form["value"])) return Results.BadRequest(T("Vyplňte tajnou hodnotu."));
            if (!ReadExpiry(form, out var deadline)) return Results.BadRequest(T("Zkontrolujte datum platnosti."));
            await admin.CallAsync<SimpleStatusOutput>("admin.secret.put",
                new SecretPutInput(id, form["value"].ToString(), form["owner"].ToString(), ExpectedRevision: form["revision"].FirstOrDefault(), ExpiresAt: deadline));
            break;
        default: return Results.NotFound();
    }
    return Done(request);
});

if (testHttp) app.Run();
else
{
    await app.StartAsync();
    try { await DesktopHost.RunAsync(desktop, args); }
    finally { await app.StopAsync(); }
}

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
