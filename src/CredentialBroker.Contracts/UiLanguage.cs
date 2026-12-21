using System.Text.Json;

namespace CredentialBroker.Contracts;

public static class UiLanguage
{
    private static readonly Lazy<Dictionary<string, string>> English = new(() =>
    {
        using var stream = typeof(UiLanguage).Assembly.GetManifestResourceStream("CredentialBroker.Contracts.English.json")
            ?? throw new InvalidOperationException("Missing English resources.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });
    private static string? path;
    private static volatile string current = "cs";
    public static string Code => current;

    public static void Initialize(string home)
    {
        path = Path.Combine(home, "ui-language.txt");
        Refresh();
    }

    public static void Refresh()
    {
        if (path == null) return;
        try
        {
            var file = new FileInfo(path);
            current = file.Exists && file.Length <= 16 && File.ReadAllText(path).Trim() == "en" ? "en" : "cs";
        }
        catch (IOException) { current = "cs"; }
        catch (UnauthorizedAccessException) { current = "cs"; }
    }

    public static void Save(string language)
    {
        if (language is not ("cs" or "en")) throw new ArgumentOutOfRangeException(nameof(language));
        if (path == null) throw new InvalidOperationException("Missing UI settings directory.");
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, language);
            File.Move(temp, path, true);
            current = language;
        }
        finally { File.Delete(temp); }
    }

    // Only pass application labels, never user data or protocol identifiers.
    public static string T(string source) =>
        current == "en" && English.Value.TryGetValue(source, out var value) ? value : source;
}
