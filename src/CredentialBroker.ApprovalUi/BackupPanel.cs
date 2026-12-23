using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    internal static string B(string cs, string en) => UiLanguage.Code=="en" ? en : cs;

    static string BackupPanel(BackupStatus? p, string csrf)
    {
        const string section = "<section id='backups' class='view' hidden>";
        if (p == null || p.Revision=="invalid")
            return section + "<article class='panel'>" + (p == null
                ? B("Zálohy otevřete v desktopové aplikaci.", "Open backups in the desktop app.")
                : B("Nastavení záloh nelze ověřit. Zálohování je zastavené.", "Cannot verify backup settings. Backups stopped.")) + "</article></section>";
        var form = $"<form class='stack' method='post' action='/manage/backup' data-identity='yes' autocomplete='off' data-revision='{H(p.Revision)}'>{Hidden(csrf)}<input type='hidden' name='confirm' value='yes'>";
        string Button(string op,string label,bool enabled=true,string style="") =>
            $"<button name='op' value='{op}' class='{style}' {(enabled?"":"disabled")}>{label}</button>";
        string Input(string name,string label,string? value=null,bool required=true) =>
            $"<label>{label}<input type='text' name='{name}' value='{H(value)}' spellcheck='false' {(required?"required":"")}></label>";
        var ready = p.Directory.Length>0;
        var keyed = ready && p.Recipients.Length>0;
        var keyFile = Input("keyFile",B("Cesta k soukromému klíči","Private key path"));
        var keys = string.Concat(p.Recipients.Select(k=>$"""
            {form}<input type="hidden" name="fingerprint" value="{H(k.Fingerprint)}">
            <details><summary>{H(k.Fingerprint)}</summary><code>{H(k.PublicKey)}</code></details>
            {Button("remove",B("Odebrat klíč","Remove key"))}</form>
            """));
        var delete = p.LastFile==null ? "" : $"{form}<input type='hidden' name='archive' value='{H(p.LastFile)}'>{Button("delete",B("Smazat poslední archiv","Delete latest archive"))}</form>";
        return section + $"""
            <div class="backupGrid">
            <article class="panel">
              <h2>{B("Zálohovat trezor","Back up vault")}</h2>
              <p>{B("Každou akci potvrdíte v systému. Heslo zadejte až v samostatném okně.","Confirm each action with your OS. Enter the password in the separate dialog.")}</p>
              {form}{Input("directory",B("Úplná cesta k existující složce","Full path to existing folder"),p.Directory)}
              {Button("directory",B("Uložit cíl","Save destination"))}</form>
              {form}{Button("create",B("Zálohovat pro schválené klíče","Back up for approved keys"),keyed,"primary")}</form>
              {form}{Button("password",B("Jednorázová záloha s heslem","One-time password backup"),ready)}</form>
              <h3>{B("Poslední záloha","Latest backup")}</h3>
              <button type="button" id="refreshBackup">{B("Obnovit stav","Refresh status")}</button>
              <p>{(p.LastBackup is {} d ? Time(d) : "—")}<br>{H(p.LastFile)}</p>{delete}
              <h3>{B("Poslední obnova","Last restore")}</h3>{(p.LastVerified is {} v ? Time(v) : "—")}
            </article>
            <article class="panel">
              <h2>{B("Klíče pro obnovu","Recovery keys")} · {p.Recipients.Length}/4</h2>
              <p>{B("Každý klíč otevře celou zálohu. Soukromý klíč uchovejte odděleně od archivů. Odebrání platí jen pro nové zálohy.","Each key opens the entire backup. Store private keys separately. Removal only affects future backups.")}</p>
              {keys}
              <details><summary>{B("Vytvořit chráněný klíč","Generate protected key")}</summary>
              {form}{Input("directory",B("Složka pro soukromý klíč","Private key directory"))}
              {Button("generate",B("Vytvořit klíč","Generate key"))}</form></details>
              <details id="enroll"><summary>{B("Ověřit a přidat klíč age","Verify and add age key")}</summary>
              {form}{keyFile}{Button("verify",B("Ověřit klíč","Verify key"))}</form>
              <div id="proven" hidden>{form}{keyFile}{Input("fingerprint",B("Zkontrolujte veřejný klíč","Check public key"))}
              <code id="keyHash"></code>{Button("add",B("Schválit klíč","Approve key"),p.Recipients.Length<4,"primary")}</form></div>
              </details>
            </article>
            <article class="panel">
              <h2>{B("Automatické zálohy","Automatic backups")}</h2>
              <p>{B("Po restartu brokeru nebo změně klíčů či cíle plán znovu schvalte.","Approve again after restarting the broker or changing keys or destination.")}</p>
              <strong>{(p.Failed ? B("Záloha selhala","Backup failed") : p.Next is {} n ? B("Další nejpozději ","Next by ")+Time(n) : B("Vypnuto","Off"))}</strong>
              {form}<label>{B("Interval","Frequency")}<select name="interval">
                <option value="daily">{B("Denně","Daily")}</option><option value="weekly" {(p.Interval=="weekly"?"selected":"")}>{B("Týdně","Weekly")}</option>
                <option value="change" {(p.Interval=="change"?"selected":"")}>{B("Po změně trezoru nebo denně","On vault change or daily")}</option>
              </select></label>{Button("schedule",B("Schválit plán","Authorize schedule"),keyed)}</form>
              {form}{Button("stop",B("Zastavit plán","Stop schedule"),p.Next!=null)}</form>
            </article>
            <article class="panel">
              <h2>{B("Obnovit ze zálohy","Restore from backup")}</h2>
              <p>{B("Existující údaje se nepřepíšou. Nové zůstanou vypnuté. Programy a pravidla zkontrolujte a obnovte ručně v Nastavení.","Existing entries are preserved. New entries stay disabled. Review and restore programs and policies manually in Settings.")}</p>
              {form}{Input("archive",B("Úplná cesta k souboru .cbbak","Full path to .cbbak file"),p.LastFile)}
              {Input("keyFile",B("Cesta ke klíči · u zálohy s heslem nechte prázdné","Key path · leave blank for password backups"),null,false)}
              {Button("preview",B("Otevřít náhled","Preview archive"))}
              <div id="recovery" hidden><div id="candidates"></div>
              <details><summary>{B("Profily a pravidla k revizi","Profiles and settings for review")}</summary>
              <textarea readonly rows="9" aria-label="JSON"></textarea>
              <button type="button" id="stageProfiles">{B("Připravit chybějící profily k revizi","Stage missing profiles for review")}</button>
              <button type="button" id="stageSecurity">{B("Připravit pravidla k revizi","Stage security settings for review")}</button></details>
              {Button("restore",B("Obnovit vybrané","Restore selected"),true,"primary")}</div></form>
            </article></div></section>
            """;
    }
}
