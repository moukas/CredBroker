namespace CredentialBroker.ApprovalUi;

internal static class Icons
{
    // All icons share a 24 x 24 stroke grid and inherit their label's foreground.
    public static string Icon(string name)
    {
        var path = name switch
        {
            "shield" => "M12 2 3.5 5.5V12q1 7 8.5 10 7.5-3 8.5-10V5.5Z M8.5 12l2.5 2.5 5-5",
            "inbox" => "M3 13 6 4h12l3 9v6a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1Z M3 13h5l2 3h4l2-3h5",
            "key" => "M12 13a5.8 5.8 0 1 0-1-2L2 20v2h5v-3h3v-3Z M16 7h.1",
            "servers" => "M3 4h18v6H3z M3 14h18v6H3z M7 7h.1M7 17h.1",
            "clients" => "M2 4h20v13H2z M8 21h8m-4-4v4 M6 8l2 2-2 2m5 0h3",
            "vault" => "M5 10h14v11H5z M8 10V7a4 4 0 0 1 8 0v3 M12 14v3",
            "history" => "M3 5v5h5 M3 10a9 9 0 1 1 2 8 M12 7v5l3 2",
            "settings" => "M3 6h4m4 0h10M3 12h10m4 0h4M3 18h4m4 0h10 M7 4h4v4H7z M13 10h4v4h-4z M7 16h4v4H7z",
            "refresh" => "M21 4v6h-6 M3 20v-6h6 M4 8a9 9 0 0 1 16 0l1 2 M20 16a9 9 0 0 1-16 0l-1-2",
            "clock" => "M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0 M12 7v5l3 2",
            "search" => "M17 10a7 7 0 1 1-14 0 7 7 0 0 1 14 0 M15 15l6 6",
            "arrow" => "m9 6 6 6-6 6",
            "check" => "m4 12 5 5L20 6",
            "x" => "M6 6l12 12M18 6 6 18",
            "pulse" => "M2 12h5l3-9 4 18 3-9h5",
            "menu" => "M3 6h18M3 12h18M3 18h18",
            "copy" => "M9 9h12v12H9zM5 15H3V3h12v2",
            _ => "M12 3 2 21h20Z M12 9v4m0 4h.1"
        };
        return $"<svg aria-hidden='true' viewBox='0 0 24 24'><path d='{path}'/></svg>";
    }
}
