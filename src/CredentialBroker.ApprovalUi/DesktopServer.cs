using static CredentialBroker.Contracts.UiLanguage;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Use the same endpoint routing, authorization and validation pipeline without binding a socket.
internal sealed class DesktopServer(LocalRpcClient admin, string csrf) : IServer
{
    internal const string Origin = "https://credbroker.invalid";
    public IFeatureCollection Features { get; } = new FeatureCollection();
    private Func<IFeatureCollection,Task> dispatch = null!;
    public Task StartAsync<T>(IHttpApplication<T> app, CancellationToken ct) where T : notnull
    {
        dispatch = async features =>
        {
            var context = app.CreateContext(features);
            Exception? error = null;
            try { await app.ProcessRequestAsync(context); }
            catch (Exception ex) { error = ex; throw; }
            finally { app.DisposeContext(context, error); }
        };
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    public void Dispose() { }

    internal sealed record Message(int Id, string Path, Dictionary<string,string> Fields);
    internal sealed record Reply(int Id, int Status, string Body);
    internal sealed record Dialog(string Title, string Detail, CredentialField[] Fields, bool PickFile = false);
    internal delegate Task<Dictionary<string,string>?> Prompt(Dialog dialog);
    internal Task<SecurityStatus> SecurityAsync() => admin.CallAsync<SecurityStatus>("admin.security");
    internal Task<SimpleStatusOutput> UnlockAsync() => admin.CallAsync<SimpleStatusOutput>("admin.security.unlock");
    internal LocalRpcClient Client => admin;

    internal async Task<Reply> RequestAsync(Message msg, Prompt prompt, CancellationToken ct)
    {
        var path = msg.Path;
        var post = path != "/live" && path != "/";
        if (post && !Regex.IsMatch(path, @"^/(?:manage/(?:backup|language|security|verify|create|credential|secret|vault|vault-edit|settings|unpair|revoke)|(?:approve|deny|proposal)/[a-zA-Z0-9_-]+)\z"))
            return new(msg.Id,403,T("Neznámá akce."));
        var data = msg.Fields;
        if (post && (data.GetValueOrDefault("csrf") != csrf ||
            data.Keys.Any(k => k.StartsWith("field.",StringComparison.OrdinalIgnoreCase) || k.Equals("password",StringComparison.OrdinalIgnoreCase) || k.StartsWith("file.") || k is "projectLiteral" or "value" or "dotenv")))
            return new(msg.Id,403,T("Neplatný požadavek."));
        if (post && path.StartsWith("/manage/") && data.GetValueOrDefault("confirm") != "yes")
            return new(msg.Id,400,T("Potvrďte změnu."));
        if (path == "/manage/backup" && data.GetValueOrDefault("op") is "generate" or "password" or "verify" or "add" or "preview" or "restore")
        {
            var create = data["op"] is "generate" or "password";
            var fields = new List<CredentialField> {
                new("backupPassword",create ? Dashboard.B("Nové heslo · alespoň 16 znaků","New password · 16 characters minimum")
                    : Dashboard.B("Heslo archivu nebo klíče","Archive or key password"), "", !create) };
            if (create) fields.Add(new("repeat",Dashboard.B("Zopakujte heslo","Repeat password"),""));
            var result = await prompt(new(Dashboard.B("Zálohy","Backups"),
                data.GetValueOrDefault("archive") ?? data.GetValueOrDefault("keyFile") ?? data.GetValueOrDefault("directory") ?? "", fields.ToArray()));
            if (result == null) return new(msg.Id,400,T("Zápis zrušen."));
            var password = result.GetValueOrDefault("backupPassword") ?? "";
            if (create && (password.Trim().Length < 16 || password != result.GetValueOrDefault("repeat")))
                return new(msg.Id,400,Dashboard.B("Hesla se liší nebo jsou krátká.","Passwords differ or are too short."));
            data["field.backupPassword"] = password;
        }
        if (path is "/manage/credential" or "/manage/create" or "/manage/secret")
        {
            var spec = CredentialCatalog.Find(path == "/manage/secret" ? "Token" : data.GetValueOrDefault("kind") ?? "");
            if (spec == null || data.GetValueOrDefault("confirm") != "yes") return new(msg.Id,400,T("Zkontrolujte formulář."));
            var target = path == "/manage/create" ? $"{data.GetValueOrDefault("server")} · {data.GetValueOrDefault("display")} · {data.GetValueOrDefault("environment")}" : data.GetValueOrDefault("id");
            var result = await prompt(new(T(spec.Label), target ?? "", spec.Fields.Select(f => f with { Label = T(f.Label) }).ToArray()));
            if (result == null) return new(msg.Id,400,T("Zápis zrušen."));
            foreach (var field in spec.Fields)
                data[path == "/manage/secret" ? "value" : "field." + field.Name] = result.GetValueOrDefault(field.Name) ?? "";
        }
        if (path.StartsWith("/proposal/") || path.StartsWith("/approve/"))
        {
            var pending = await admin.CallAsync<PendingRequestView[]>("admin.requests.pending", cancellationToken: ct);
            var request = pending.SingleOrDefault(r => r.RequestId == path.Split('/')[2]);
            if (request == null) return new(msg.Id,409,T("Žádost již není aktuální."));
            var p = request.Proposal;
            var detail = $"{Dashboard.RequestTitle(request)} · {request.Environment}\n{request.PrincipalId}\n{request.ConversationId}\n" +
                (request.Workload ?? data.GetValueOrDefault("executable")) + "\n" + string.Join(", ", request.Operations);
            if (p == null) detail += $" · {data.GetValueOrDefault("ttlSeconds")} s · " +
                (data.GetValueOrDefault("reusable") == "true" ? T("pro konverzaci") : T("jednou"));
            if (p?.Selection is { } pos) detail += $"\n{pos.File} · {T("řádek")} {pos.Line}{T(", sloupec")} {pos.Column}, {pos.Count} {T("znaků")}";
            else if (p?.EnvKey != null) detail += "\n.env · " + p.EnvKey;
            var file = p?.Selection != null || p is { Source:"dotenv", ConfiguredFile:false };
            var result = await prompt(new(p == null ? T("Povolit přístup?") : T("Schválit zápis do trezoru?"), detail, [], file));
            if (result == null) return new(msg.Id,400,T("Zrušeno. Žádost zůstává otevřená."));
            if (file)
            {
                var selected = result["path"];
                var limit = p!.Selection != null ? 8388608 : 65536;
                if (new FileInfo(selected) is not { Exists:true, LinkTarget:null } info || info.Length > limit)
                    return new(msg.Id,400,T("Neplatný soubor nebo překročený limit velikosti."));
                using var input = File.OpenRead(selected);
                var bytes = new byte[limit+1];
                try
                {
                    var n = await input.ReadAtLeastAsync(bytes,limit+1,false,ct);
                    if (n > limit) return new(msg.Id,400,T("Soubor je příliš velký."));
                    var content = new UTF8Encoding(false,true).GetString(bytes,0,n).TrimStart('\uFEFF');
                    if (p.Selection is { } s)
                    {
                        using var lines = new StringReader(content);
                        string? row = null;
                        for (var i = 0; i < s.Line; i++) if ((row = lines.ReadLine()) == null) break;
                        if (info.Name != s.File || row == null || s.Column-1+s.Count > row.Length)
                            return new(msg.Id,400,T("Soubor nebo pozice nesouhlasí."));
                        data["projectLiteral"] = row.Substring(s.Column-1,s.Count);
                    }
                    else data["projectLiteral"] = content;
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        ct.ThrowIfCancellationRequested();
        using var output = new MemoryStream();
        var features = new FeatureCollection();
        IHeaderDictionary headers = new HeaderDictionary { ["Host"] = "credbroker.invalid", ["Origin"] = Origin, ["X-CB-UI"] = "1" };
        if (post) headers.ContentType = "application/x-www-form-urlencoded";
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = post ? "POST":"GET", Scheme = "https",
            Path = path, RawTarget = path, Headers = headers, Body = Stream.Null, Protocol = "HTTP/1.1" });
        features.Set<IHttpResponseFeature>(new HttpResponseFeature());
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(output));
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = ct });
        if (post)
        {
            var form = new FormFeature(new DefaultHttpContext(features).Request)
                { Form = new Microsoft.AspNetCore.Http.FormCollection(data.ToDictionary(k => k.Key,k => new StringValues(k.Value))) };
            features.Set<IFormFeature>(form);
        }
        await dispatch(features);
        return new(msg.Id, features.Get<IHttpResponseFeature>()!.StatusCode, Encoding.UTF8.GetString(output.ToArray()));
    }
}
