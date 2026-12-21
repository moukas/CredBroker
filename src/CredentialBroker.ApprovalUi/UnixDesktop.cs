#if !WINDOWS
using System.Diagnostics;
using System.Text.Json;
using static DesktopServer;

// Native helpers own the WebKit view and modal dialogs. Only the .NET parent holds the broker connection.
internal sealed class UnixDesktop(DesktopServer server, bool check) : DesktopHost(server,check)
{
    private readonly Process host = new();
    private bool finished;
    private readonly object output = new();

    private static ProcessStartInfo Helper(string mode)
    {
        bool mac = OperatingSystem.IsMacOS();
        var info = new ProcessStartInfo(mac ? "/usr/bin/swift" : "/usr/bin/python3")
        {
            UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true
        };
        if (!mac) info.ArgumentList.Add("-I");
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,mac ? "desktop.swift" : "desktop.py"));
        info.ArgumentList.Add(mode);
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("CB_")).ToArray()) info.Environment.Remove(key);
        info.Environment["CB_UI_LANGUAGE"] = CredentialBroker.Contracts.UiLanguage.Code;
        return info;
    }

    public async Task Run()
    {
        host.StartInfo=Helper("view");
        host.Start();
        try
        {
            await Open();
            var read = host.StandardOutput.ReadLineAsync();
            var deadline = Environment.TickCount64 + 23000;
            while (!finished && !host.HasExited)
            {
                if (Check && Environment.TickCount64 > deadline) break;
                if (await Task.WhenAny(read,Task.Delay(1000)) != read) { Tick(); continue; }
                var line=await read;
                if (line == null) break;
                await Receive(line);
                read=host.StandardOutput.ReadLineAsync();
                Tick();
            }
            if (Check && !finished || host.HasExited && host.ExitCode != 0) Environment.ExitCode=1;
        }
        finally
        {
            host.StandardInput.Close();
            if (!host.WaitForExit(2000)) host.Kill(true);
            host.Dispose();
        }
    }

    private void Write(object value)
    {
        lock(output) host.StandardInput.WriteLine(JsonSerializer.Serialize(value,Json));
    }
    protected override Task Display(string html, string fragment)
    {
        Write(new { html, fragment });
        return Task.CompletedTask;
    }
    protected override void Send(string reply) => Write(new { reply });
    protected override void ShowWindow() { }
    protected override void HideWindow() { finished=true; }
    protected override void Failed() { Environment.ExitCode=1; finished=true; Console.Error.WriteLine("Desktop unavailable or identity verification failed."); }
    protected override void Ready()
    {
        if (Check) { Console.WriteLine("PASS WebKit ready"); finished=true; }
    }

    protected override async Task<Dictionary<string,string>?> DialogAsync(Dialog dialog)
    {
        using var child=Process.Start(Helper("dialog"))!;
        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(dialog,Json));
        child.StandardInput.Close();
        var text=await child.StandardOutput.ReadLineAsync();
        await child.WaitForExitAsync();
        return child.ExitCode == 0 && text != null ? JsonSerializer.Deserialize<Dictionary<string,string>>(text) : null;
    }
}
#endif
