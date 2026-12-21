using static CredentialBroker.Contracts.UiLanguage;
#if WINDOWS
using System.Drawing;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using CredentialBroker.Contracts;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using OpenFileDialog = System.Windows.Forms.OpenFileDialog;
using static DesktopServer;

internal sealed class WindowsDesktop(DesktopServer server, bool check, bool tray) : DesktopHost(server, check)
{
    private readonly Form window = new() { Text = T("CredBroker · Správa přístupů"), Width=1200, Height=840,
        MinimumSize = new Size(480,500), StartPosition=FormStartPosition.CenterScreen };
    private WebView2? web;
    private Form? dialog;
    private string? page;
    private string document = "";
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 1000 };
    private bool exiting;
    private bool initialised;
    private bool reopened;

    public static Task Start(DesktopServer server, bool check, bool tray)
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                var ui = new WindowsDesktop(server, check, tray);
                ui.Run();
                complete.SetResult();
            }
            catch (Exception ex) { complete.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return complete.Task;
    }

    private void Run()
    {
        var handle = window.Handle;
        window.FormClosing += (_, e) =>
        {
            if (exiting) return;
            if (tray && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Lock(); }
            else Application.ExitThread();
        };
        SystemEvents.SessionSwitch += OnSessionSwitch;
        clock.Tick += (_,_) => Tick();
        clock.Start();
        window.BeginInvoke(async () =>
        {
            if (tray)
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                _ = Task.Run(ControlLoop);
            }
            else await Open();
        });
        Application.Run();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        clock.Dispose();
        window.Dispose();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleDisconnect)
            window.BeginInvoke(Lock);
    }

    private async Task ControlLoop()
    {
        try
        {
            while (Console.ReadLine() is { } line)
            {
                if (line == "quit") break;
                if (line == "open" || line.StartsWith("open #"))
                {
                    window.BeginInvoke(async () => await Open(line.Length > 5 ? line[5..] : ""));
                    continue;
                }
                if (line == "lock") { window.BeginInvoke(Lock); continue; }
                try
                {
                    using var timeout = new CancellationTokenSource(3000);
                    var ct = timeout.Token;
                    object data = line switch
                    {
                        "status" => await Server.Client.CallAsync<object>("admin.health",cancellationToken:ct),
                        "pending" => (await Server.Client.CallAsync<PendingRequestView[]>("admin.requests.pending",cancellationToken:ct))
                            .Select(r => new { r.RequestId, r.Environment, r.PrincipalId, r.ProfileId, r.ResourceId, r.RequestedTtlSeconds }).ToArray(),
                        "expiry" => Dashboard.ExpiryNotices(await Server.Client.CallAsync<VaultItem[]>("admin.vault.list",cancellationToken:ct), DateTimeOffset.UtcNow),
                        _ => throw new InvalidOperationException()
                    };
                    Console.WriteLine(JsonSerializer.Serialize(data,BrokerJson.Options));
                }
                catch { Console.WriteLine("null"); }
            }
        }
        finally { window.BeginInvoke(Exit); }
    }

    private void Exit() { exiting = true; Lock(); Application.ExitThread(); }
    protected override void Ready()
    {
        initialised = true;
        if (!Check) return;
        window.BeginInvoke(async () =>
        {
            if (!reopened)
            {
                reopened=true;
                Lock();
                if (web != null || IsOpen || window.Visible) { Failed(); return; }
                await Open("#settings");
                return;
            }
            Console.WriteLine("PASS WebView2 ready, locked and reopened");
            Exit();
        });
    }
    protected override void Failed()
    {
        if (Check) { Environment.ExitCode = 1; Console.Error.WriteLine("Desktop check failed."); Exit(); return; }
        MessageBox.Show(T("Správa je zamčená. Zkontrolujte broker a systémové ověření."), "CredBroker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        if (!tray) Exit();
    }
    protected override void ShowWindow()
    {
        if (Check || web == null) return;
        window.Show();
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
    }
    protected override void HideWindow()
    {
        dialog?.Close();
        page = null;
        document = "";
        window.Hide();
        web?.Dispose();
        web = null;
        if (!tray && !Check && !exiting) Application.ExitThread();
    }
    protected override void Send(string reply) => web?.CoreWebView2?.PostWebMessageAsJson(reply);

    protected override async Task Display(string html, string fragment)
    {
        window.Text = T("CredBroker · Správa přístupů");
        if (web == null)
        {
            var control = web = new WebView2 { Dock = DockStyle.Fill, AllowExternalDrop = false };
            window.Controls.Add(control);
            control.CreateControl();
            var folder = Path.Combine(CredentialBroker.Transport.BrokerPaths.ResolveHome(), "ui-webview");
            var env = await CoreWebView2Environment.CreateAsync(null, folder, new CoreWebView2EnvironmentOptions
                { AreBrowserExtensionsEnabled = false });
            if (web != control) return;
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await control.EnsureCoreWebView2Async(env,options);
            if (web != control) return;
            var core = control.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += (_,e) => e.Handled = true;
            core.DownloadStarting += (_,e) => e.Cancel = true;
            core.PermissionRequested += (_,e) => e.State = CoreWebView2PermissionState.Deny;
            core.FrameNavigationStarting += (_,e) => e.Cancel = true;
            core.NavigationStarting += (_,e) => e.Cancel = e.Uri.Split('#')[0] != document;
            core.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_,e) =>
            {
                bool allowed = page != null && e.ResourceContext == CoreWebView2WebResourceContext.Document &&
                    e.Request.Method == "GET" && e.Request.Uri.Split('#')[0] == document;
                var bytes = Encoding.UTF8.GetBytes(allowed ? page! : "");
                e.Response = env.CreateWebResourceResponse(new MemoryStream(bytes), allowed ? 200 : 403,
                    allowed ? "OK" : "Forbidden", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
            };
            core.WebMessageReceived += async (_,e) =>
            {
                if (web != control || e.Source.Split('#')[0] != document || !IsOpen) return;
                string raw;
                try { raw = e.TryGetWebMessageAsString(); } catch { return; }
                await Receive(raw);
            };
            core.ProcessFailed += (_,_) => { if (web == control) Lock(); };
        }
        initialised = false;
        page = html;
        document = Origin + "/" + Guid.NewGuid().ToString("N");
        web.CoreWebView2.Navigate(document + fragment);
        ShowWindow();
        if (Check)
        {
            await Task.Delay(15000);
            if (!initialised) Failed();
        }
    }

    protected override Task<Dictionary<string,string>?> DialogAsync(Dialog request)
    {
        var result = PromptUser(request);
        return Task.FromResult(result);
    }

    private Dictionary<string,string>? PromptUser(Dialog request)
    {
        var result = new Dictionary<string,string>();
        using var form = new Form { Text = "CredBroker · " + request.Title, Width=560, Height=480,
            MinimumSize=new Size(440,340), StartPosition=FormStartPosition.CenterParent,
            Font=new Font("Segoe UI",10), ShowInTaskbar=false, MinimizeBox=false, MaximizeBox=false };
        dialog = form;
        try
        {
            var panel = new FlowLayoutPanel { Dock=DockStyle.Fill, AutoScroll=true, WrapContents=false,
                FlowDirection=FlowDirection.TopDown, Padding=new Padding(16) };
            var actions = new FlowLayoutPanel { Dock=DockStyle.Bottom, FlowDirection=FlowDirection.RightToLeft, Height=64, Padding=new Padding(10) };
            var ok = new Button { Text=request.PickFile ? T("Vybrat soubor") : request.Fields.Length == 0 ? T("Potvrdit") : T("Uložit"), Width=156,Height=34,DialogResult=DialogResult.OK };
            var cancel = new Button { Text=T("Zrušit"), Width=104,Height=34,DialogResult=DialogResult.Cancel };
            actions.Controls.AddRange([ok,cancel]);
            form.Controls.AddRange([panel,actions]);
            form.CancelButton=cancel;
            void Label(string caption) => panel.Controls.Add(new Label { Text=caption,AutoSize=true,UseMnemonic=false,MaximumSize=new Size(465,0),Margin=new Padding(3,8,3,6) });
            Label(request.Detail);
            var boxes = new Dictionary<string,TextBox>();
            foreach (var field in request.Fields)
            {
                Label(field.Label + (field.Optional ? $" {T("(volitelné)")}" : ""));
                var box = new TextBox { Width=455, UseSystemPasswordChar=true, MaxLength=24576, ShortcutsEnabled=false };
                box.KeyDown += (_,args) =>
                {
                    if (args.Control && args.KeyCode == Keys.V)
                    {
                        try { box.Text=Clipboard.GetText(); } catch { System.Media.SystemSounds.Beep.Play(); }
                        args.SuppressKeyPress=true;
                    }
                };
                panel.Controls.Add(box);
                boxes[field.Name] = box;
                var tools = new FlowLayoutPanel { Width=460, Height=40 };
                var paste = new Button { Text=T("Vložit"),Width=96,Height=32 };
                paste.Click += (_,_) => { try { box.Text=Clipboard.GetText(); } catch { System.Media.SystemSounds.Beep.Play(); } };
                tools.Controls.Add(paste);
                var file = new Button { Text=T("Ze souboru…"),Width=150,Height=32 };
                file.Click += (_,_) =>
                {
                    using var picker = new OpenFileDialog();
                    if (picker.ShowDialog(form) != DialogResult.OK) return;
                    try
                    {
                        using var input = File.OpenRead(picker.FileName);
                        if (input.Length > 24576) throw new InvalidDataException();
                        var bytes = new byte[input.Length];
                        try
                        {
                            input.ReadExactly(bytes);
                            box.Text = field.Name.EndsWith("Base64") ? Convert.ToBase64String(bytes) :
                                new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF');
                        }
                        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
                    }
                    catch { MessageBox.Show(form,T("Vyberte soubor do 24 KiB ve správném formátu.")); }
                };
                tools.Controls.Add(file);
                panel.Controls.Add(tools);
            }
            if (form.ShowDialog(window) != DialogResult.OK) return null;
            foreach (var pair in boxes) result[pair.Key] = pair.Value.Text;
            if (request.PickFile)
            {
                using var picker = new OpenFileDialog();
                if (picker.ShowDialog(window) != DialogResult.OK) return null;
                result["path"] = picker.FileName;
            }
            return result;
        }
        finally { dialog=null; }
    }
}
#endif
