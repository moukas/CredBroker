using static CredentialBroker.Contracts.UiLanguage;
using CredentialBroker.Contracts;

internal static partial class Dashboard
{
    static string SecurityPanel(SecurityStatus status, string csrf)
    {
        var p = status.Preferences;
        static string Checked(bool value) => value ? "checked" : "";
        static string Selected(bool value) => value ? "selected" : "";
        var provider = H(status.Provider);
        var availability = status.Available switch { true => T("Dostupné"), false => T("Nedostupné"), _ => T("Ověřte zkouškou") };
        var settings = string.Concat(Enum.GetValues<BrokerEnvironment>().OrderBy(x => x == BrokerEnvironment.ProdAdmin ? 10 : x == BrokerEnvironment.Prod ? 9 : (int)x).Select(env =>
        {
            var options = string.Concat(Enum.GetValues<ApprovalMode>()
                .Where(m => env == BrokerEnvironment.ProdAdmin ? m == ApprovalMode.Identity : env != BrokerEnvironment.Prod || m != ApprovalMode.Auto)
                .Select(m => $"<option value='{m}' {Selected(m == p.Minimum(env))}>{(m == ApprovalMode.Identity ? provider : m == ApprovalMode.Auto ? T("Podle profilu") : T("Ručně nebo přísněji"))}</option>"));
            return $"<label>{H(env.ToString())}<select name='{env}'>{options}</select></label>";
        }));
        var idle = string.Concat(new[] {1,5,15,30,60}.Select(n => $"<option value='{n}' {Selected(n == p.IdleMinutes)}>{n} min</option>"));
        return $"""
            <article class="panel editor protection">
            <h2>{CredentialBroker.ApprovalUi.Icons.Icon("shield")}{T("Zabezpečení")}</h2>
            <form action="/manage/verify" method="post" class="line" data-identity="yes">
              {Hidden(csrf)}<input type="hidden" name="confirm" value="yes">
              <strong>{provider} · {availability}</strong><button>{T("Otestovat ověření")}</button>
            </form>
            <p>{T("Způsob ověření vybírá systém. Zkouška nic nepovolí. Při chybě se chráněná akce neprovede.")}</p>
            <form class="stack" action="/manage/security" method="post" data-identity="yes">
              {Hidden(csrf)}<input type="hidden" name="id" value="{H(p.Revision)}">
              <h3>{T("Kdy ověřit identitu")}</h3>
              <label><input type="checkbox" name="verifyOpen" {Checked(p.VerifyOpen)}>{T("Při otevření a odemknutí správy")}</label>
              <label><input type="checkbox" name="verifyEdits" {Checked(p.VerifyEdits)}>{T("Při změnách v trezoru a registru")}</label>
              <label><input type="checkbox" name="verifyPairing" {Checked(p.VerifyPairing)}>{T("Při párování aplikace nebo konverzace")}</label>
              <label>{T("Uzamknout správu po nečinnosti")}<select name="idle">{idle}</select></label>
              <h3>{T("Minimální schválení podle prostředí")}</h3>
              <small>{T("Přísnější pravidla jednotlivých profilů zůstávají v platnosti. ProdAdmin vyžaduje nové ověření při každém použití.")}</small>
              <div class="policyGrid">{settings}</div>
              <label><input type="checkbox" name="allowProd" {Checked(p.AllowProdConversation)}>{T("Povolit časově omezený souhlas pro ověřenou konverzaci v Prod")}</label>
              <small>{T("Změna pravidla ukončí čekající žádosti, oprávnění i běžící úlohy v daném prostředí.")}</small>
              <input type="hidden" name="confirm" value="yes">
              <button class="primary">{T("Ověřit a uložit zabezpečení")}</button>
            </form></article>
            """;
    }
}
