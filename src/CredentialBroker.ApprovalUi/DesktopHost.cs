using static CredentialBroker.Contracts.UiLanguage;
using CredentialBroker.Contracts;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using static DesktopServer;
using Message = DesktopServer.Message;

internal abstract class DesktopHost(DesktopServer server, bool check)
{
    protected readonly DesktopServer Server = server;
    protected readonly bool Check = check;
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private CancellationTokenSource? session;
    private long activeAt;
    private int minutes;
    private bool busy;
    private bool locked;
    protected bool IsOpen => session != null;
    protected abstract Task Display(string html, string fragment);
    protected abstract void Send(string reply);
    protected abstract Task<Dictionary<string,string>?> DialogAsync(Dialog dialog);
    protected abstract void HideWindow();
    protected abstract void Ready();
    protected abstract void Failed();
    protected abstract void ShowWindow();

    internal static async Task RunAsync(DesktopServer server, string[] args)
    {
        bool check = args.Contains("--desktop-check");
        if (args.Contains("--pipeline-check"))
        {
            await SelfCheck(server);
            return;
        }
#if WINDOWS
        await WindowsDesktop.Start(server, check, args.Contains("--tray"));
#else
        await new UnixDesktop(server, check).Run();
#endif
    }

    private static async Task SelfCheck(DesktopServer server)
    {
        Task<Dictionary<string,string>?> NoPrompt(Dialog _) => throw new InvalidOperationException();
        var page = await server.RequestAsync(new(1,"/",new()),NoPrompt,default);
        var csrf = Regex.Match(page.Body, "name='csrf' value='([^']+)'").Groups[1].Value;
        if (page.Status != 200 || !page.Body.Contains("id=\"rows\"") || csrf == "" ||
            page.Body.Contains("name='field.") || page.Body.Contains("type='password'")) throw new InvalidOperationException("Desktop HTML failed.");
        foreach (var (path, token, status) in new[] {
            ("/manage/backup","bad",403), ("/manage/security", "bad",403), ("/manage/security", System.Net.WebUtility.HtmlDecode(csrf),400),
            ("/admin",csrf,403), ("/live","",200) })
        {
            var response = await server.RequestAsync(new(2,path,new() { ["csrf"] = token }),NoPrompt,default);
            if (response.Status != status) throw new InvalidOperationException($"Desktop pipeline {path}: {response.Status}");
        }
        var valid = System.Net.WebUtility.HtmlDecode(csrf);
        var count = 0;
        Task<Dictionary<string,string>?> Cancel(Dialog d)
        {
            if (d.Fields.Length != 1 || d.Fields[0].Name != "token") throw new InvalidOperationException();
            count++;
            return Task.FromResult<Dictionary<string,string>?>(null);
        }
        var values = new Dictionary<string,string> { ["csrf"] = valid, ["confirm"] = "yes", ["kind"] = "Token" };
        var canceled = await server.RequestAsync(new(3,"/manage/create",values),Cancel,default);
        values["field.token"] = "synthetic";
        var injected = await server.RequestAsync(new(4,"/manage/create",values),NoPrompt,default);
        if (count != 1 || canceled.Status != 400 || injected.Status != 403) throw new InvalidOperationException("Native boundary failed.");
        var backup = new Dictionary<string,string> { ["csrf"]=valid, ["confirm"]="yes", ["op"]="generate" };
        var canceledBackup = await server.RequestAsync(new(6,"/manage/backup",backup), d =>
            d.Fields.Length==2 && d.Fields[0].Name=="backupPassword" ? Task.FromResult<Dictionary<string,string>?>(null) : throw new InvalidOperationException(),default);
        backup["field.backupPassword"]="synthetic";
        var forged = await server.RequestAsync(new(7,"/manage/backup",backup),NoPrompt,default);
        if (!page.Body.Contains("id='backups'") || !page.Body.Contains("id=\"recovery\"") || canceledBackup.Status!=400 || forged.Status!=403)
            throw new InvalidOperationException("Desktop backup boundary failed.");
        var malformed = await server.RequestAsync(new(5,"/manage/security",new() { ["csrf"] = valid, ["confirm"]="yes" }),NoPrompt,default);
        if (malformed.Status != 400 || !malformed.Body.Contains(T("pravidla zabezpečení")))
            throw new InvalidOperationException("Desktop form validation failed.");
        Console.WriteLine("PASS desktop pipeline, native cancellation and rejected renderer secrets");
    }

    private static string Asset(string name)
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("CredentialBroker.ApprovalUi." + name)!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }

    protected void Lock()
    {
        var old = session;
        session = null;
        locked = true;
        old?.Cancel();
        old?.Dispose();
        HideWindow();
    }

    protected void Tick()
    {
        if (IsOpen && Environment.TickCount64 - activeAt >= minutes * 60000L) Lock();
    }

    protected async Task Open(string fragment = "", bool reload = false)
    {
        if (!Regex.IsMatch(fragment, "^#?[a-zA-Z0-9_/-]{0,160}$")) fragment = "";
        if (session != null && !reload)
        {
            if (locked) return;
            ShowWindow();
            if (fragment != "") Send(JsonSerializer.Serialize(new { navigate = fragment }));
            return;
        }
        var previous = session;
        if (!reload) locked = true;
        var current = session = new();
        var token = current.Token;
        previous?.Cancel();
        previous?.Dispose();
        minutes = 15;
        activeAt = Environment.TickCount64;
        try
        {
            var status = await Server.SecurityAsync();
            minutes = status.Preferences.IdleMinutes;
            if (status.Preferences.VerifyOpen && (!reload || locked))
                await Server.UnlockAsync();
            token.ThrowIfCancellationRequested();
            var page = await Server.RequestAsync(new(0,"/",new()),DialogAsync,token);
            token.ThrowIfCancellationRequested();
            if (page.Status != 200 || !page.Body.Contains("id=\"requests\"")) throw new InvalidOperationException();
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
            var html = page.Body.Replace("<head>", $"""<head><meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; form-action 'none'; base-uri 'none'; frame-src 'none'">""")
                .Replace("<link rel=\"stylesheet\" href=\"/dashboard.css\">", $"<style nonce='{nonce}'>{Asset("dashboard.css")}</style>")
                .Replace("<script defer src=\"/dashboard.js\"></script>", "")
                .Replace("</body>", $"<script nonce='{nonce}'>{Asset("desktop.js")}\n{Asset("dashboard.js")}</script></body>");
            locked = false;
            await Display(html, fragment);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch { Lock(); Failed(); }
    }

    protected async Task Receive(string raw)
    {
        if (session == null || locked || raw.Length > 512000) return;
        Message? msg;
        try { msg = JsonSerializer.Deserialize<Message>(raw,Json); }
        catch (JsonException) { return; }
        if (msg is not { Id: > 0, Path: {Length: > 0 and < 200}, Fields.Count: <= 120 } ||
            msg.Fields.Any(p => p.Value is null || p.Key.Length > 128)) return;
        if (msg.Path == "/lock") { Lock(); return; }
        if (msg.Path == "/activity") { activeAt = Environment.TickCount64; return; }
        if (msg.Path == "/ready") { Ready(); return; }
        if (msg.Path == "/reload") { if (!busy) await Open(msg.Fields.GetValueOrDefault("view") ?? "", true); return; }
        var token = session.Token;
        if (busy) { Send(JsonSerializer.Serialize(new Reply(msg.Id,409,T("Probíhá jiná operace.")),Json)); return; }
        var write = msg.Path != "/live";
        if (write) busy = true;
        try
        {
            var reply = await Server.RequestAsync(msg,DialogAsync,token);
            if (!token.IsCancellationRequested) Send(JsonSerializer.Serialize(reply,Json));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch { Lock(); Failed(); }
        finally { if (write) busy = false; }
    }
}
