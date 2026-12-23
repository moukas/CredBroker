"""Use a fresh browser profile against the disposable e2e.ps1 instance only."""
import os
import json
import re
import sys

from playwright.sync_api import expect, sync_playwright


def main(url, action, identifier):
    if not re.fullmatch(r"http://127\.0\.0\.1:\d+", url) or not re.fullmatch(
        r"(req|consent|chg)_[0-9a-f]{32}", identifier
    ):
        raise ValueError("Invalid fixture")
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(
            channel="msedge" if sys.platform == "win32" else None, headless=True
        )
        page = browser.new_page()
        page.set_default_timeout(10000)
        errors = []
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.on("response", lambda r: errors.append(r.status) if r.status >= 400 else None)
        response = page.goto(url)
        assert response.status == 200 and response.headers["cache-control"] == "no-store"
        assert "frame-ancestors 'none'" in response.headers["content-security-policy"]
        expect(page.get_by_role("heading", level=1)).to_have_text("Žádosti o přístup")
        if action == "project":
            switch = page.locator("#uiLanguage")
            row = page.locator(f'.request[data-id="{identifier}"] strong')
            original = "Nahradit · fixture · Installer"
            expect(row).to_have_text(original)
            expect(switch).to_have_text("English")
            switch.click()
            expect(page.locator("html")).to_have_attribute("lang", "en")
            expect(page.locator("#heading")).to_have_text("Access requests")
            expect(row).to_have_text("Replace · fixture · Installer")
            page.reload()
            expect(switch).to_have_text("Čeština")
            page.locator("#addAccess").click()
            expect(page.locator("#heading")).to_have_text("Add access")
            expect(page.locator("#wizard [name=kind]")).to_contain_text("Password")
            page.locator('nav a[href="#vault"]').click()
            expect(page.locator("#heading")).to_have_text("Vault")
            page.locator('nav a[href="#backups"]').click()
            expect(page.locator("#heading")).to_have_text("Backup and recovery")
            expect(page.locator("#backups")).to_contain_text("desktop app")
            expect(page.locator("#backups form")).to_have_count(0)
            page.locator('nav a[href="#settings"]').click()
            expect(page.locator("#heading")).to_have_text("Settings")
            switch.click()
            expect(page.locator("html")).to_have_attribute("lang", "cs")
            expect(page.locator("#heading")).to_have_text("Nastavení")
            page.locator('nav a[href="#requests"]').click()
            expect(row).to_have_text(original)
            print("PASS English and Czech navigation, reload and pending request")
            page.locator(f'.request[data-id="{identifier}"]').click()
            form = page.locator(f'form[action="/proposal/{identifier}"]')
            form.locator("input[type=file]").set_input_files({
                "name": "settings.py", "mimeType": "text/plain",
                "buffer": b'# unrelated private data\r\nkey = "Synthetic!241-test"\r\n',
            })
            form.locator("[name=confirm]").check()
            with page.expect_response(url + "/proposal/" + identifier) as saved:
                form.locator("button").click()
            assert saved.value.status == 204
            data = saved.value.request.post_data_buffer
            assert b"unrelated private data" not in data and b"Synthetic!241-test" in data
            expect(page.locator("#feedback")).to_contain_text("Údaj uložen")
            assert not errors, errors
            browser.close()
            print("PASS project import sends only the selected literal to the broker")
            return
        if action == "revoke":
            page.get_by_role("link", name="Konverzace", exact=True).click()
            expect(page.locator("#access")).to_be_visible()
        else:
            expect(page.locator(".request")).to_have_count(6)
            last = page.locator(".request").last.get_attribute("data-id")
            page.goto(url + "/#requests/" + last)
            expect(page.locator(".detail:visible")).to_have_attribute("data-id", last)
            page.goto(url + "/#requests/req_missing")
            expect(page.locator(".detail:visible")).to_have_count(0)
            page.goto(url + "/#requests")
            page.locator("#env").select_option("Sandbox")
            expect(page.locator(".request:visible")).to_have_count(3)
            page.locator("#env").select_option("")
            page.locator("#order").click()
            page.locator("#order").click()
            page.locator(f'.request[data-id="{identifier}"]').click()
            expect(page.locator(".detail:visible")).to_have_count(1)
            page.locator("#search").fill("no_such_client")
            expect(page.locator("#filtered")).to_be_visible()
            page.locator("#clear").click()
            page.locator(f'.request[data-id="{identifier}"]').click()
        for width in (1280, 390):
            page.set_viewport_size({"width": width, "height": 850})
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), width
            if os.environ.get("CB_TEST_SCREENSHOTS"):
                page.screenshot(path=f"artifacts/{action}-{width}.png", full_page=True)
        if action == "approve":
            form = page.locator(f'form[action="/approve/{identifier}"]')
            expect(form.get_by_role("button", name="Povolit jednou")).to_be_visible()
            form.get_by_role("spinbutton").fill("120")
            with page.expect_response(lambda r: r.url.endswith("/live")):
                page.locator("#refresh").click()
            expect(form.get_by_role("spinbutton")).to_have_value("120")
            # A second approver opens the same request before the first decision.
            other = browser.new_page()
            other.set_default_timeout(10000)
            other.add_init_script("window.setInterval = () => 0")
            other.goto(url)
            other.locator(f'.request[data-id="{identifier}"]').click()
            other.locator(".deny:visible input[name=reason]").fill("stale decision")
            button = form.get_by_role("button", name="Povolit pro konverzaci")
        elif action == "revoke":
            form = page.locator('form[action="/manage/revoke"]').filter(
                has=page.locator(f'input[name=id][value="{identifier}"]')
            )
            form.get_by_role("checkbox").check()
            button = form.get_by_role("button", name="Odvolat přístup")
        else:
            raise ValueError("Unsupported action")
        with page.expect_response(lambda r: r.request.method == "POST") as submitted:
            button.click()
        post = submitted.value
        assert post.status == 204, (post.status, post.request.headers.get("origin"), post.request.headers.get("sec-fetch-site"))
        expect(form).to_have_count(0)
        if action == "approve":
            with other.expect_response(lambda r: r.request.method == "POST") as stale:
                other.locator(".deny:visible button").click()
            assert stale.value.status == 409
            expect(other.locator("#feedback")).to_contain_text("již není aktuální")
            expect(other.locator(".request")).to_have_count(5)
            other.close()
            expect(page.locator("#choose")).to_be_visible()
            expect(page.locator(".request")).to_have_count(5)
            page.locator(".request").first.click()
            expect(page.locator(".detail:visible")).to_have_count(1)
            page.locator("#menu").click()
            page.locator('a[href="#vault"]').first.click()
            page.locator("#vaultImport > summary").click()
            credential = page.locator("#credentialForm")
            selector = credential.locator('[name="kind"]')
            expect(selector.locator("option")).to_have_count(12)
            for option in selector.locator("option").all():
                kind = option.get_attribute("value")
                selector.select_option(kind)
                active = credential.locator(".credential-fields:visible")
                expect(active).to_have_count(1)
                expect(active).to_have_attribute("data-kind", kind)
                for field in json.loads(option.get_attribute("data-fields")):
                    expect(active.locator(f'[name="field.{field["name"]}"]')).to_be_enabled()
            selector.select_option("ServiceAccountJson")
            credential.locator('[name="id"]').fill("demo/sandbox/json")
            credential.locator('[name="owner"]').fill("demo")
            upload = credential.locator('[name="file.json"]')
            upload.set_input_files(dict(name="account.json", mimeType="application/json",
                                        buffer=b'{"type":"service_account","client_id":"synthetic-browser-json"}'))
            credential.locator('[name="confirm"]').check()
            with page.expect_response(lambda r: r.request.method == "POST" and r.url.endswith("/manage/credential")) as uploaded:
                credential.get_by_role("button", name="Uložit typovaný údaj").click()
            assert uploaded.value.status == 204
            expect(upload).to_have_value("")
            expect(credential.locator('[name="id"]')).to_have_value("")
            assert "synthetic-browser-json" not in page.content()
            from datetime import datetime, timedelta
            credential.locator('[name="expiry"]').fill((datetime.now() + timedelta(minutes=4)).strftime("%Y-%m-%dT%H:%M"))
            credential.locator('[name="id"]').fill("demo/sandbox/account")
            credential.locator('[name="owner"]').fill("demo")
            credential.locator('[name="kind"]').select_option("UsernamePassword")
            fields = credential.locator('.credential-fields[data-kind="UsernamePassword"]')
            fields.locator('[name="field.username"]').fill("synthetic-browser-user")
            fields.locator('[name="field.password"]').fill("synthetic-browser-password")
            credential.locator('[name="confirm"]').check()
            with page.expect_response(lambda r: r.request.method == "POST" and r.url.endswith("/manage/credential")) as imported:
                credential.get_by_role("button", name="Uložit typovaný údaj").click()
            assert imported.value.status == 204
            expect(page.locator("#feedback")).to_contain_text("Údaj uložen")
            expect(fields.locator('[name="field.password"]')).to_have_value("")
            assert "synthetic-browser-password" not in page.content()
            assert "synthetic-browser-user" not in page.content()
            page.locator("#vaultQuery").fill("demo/sandbox/account")
            account = page.locator('.vaultRow[data-ref="demo/sandbox/account"]')
            expect(account).to_be_visible()
            expect(account).to_have_attribute("data-state", "soon")
            warnings = page.request.get(url + "/api/expiry").json()
            assert any(n["stage"] == "soon" for n in warnings)
            assert "synthetic-browser-password" not in str(warnings)
            expect(page.locator(".vaultRow:visible")).to_have_count(1)
            account.locator("summary").first.click()
            account.locator(".replaceSecret").click()
            expect(fields.locator('[name="field.password"]')).to_have_value("")
            expect(credential.locator('[name="id"]')).to_be_hidden()
            fields.locator('[name="field.username"]').fill("synthetic-browser-user")
            fields.locator('[name="field.password"]').fill("synthetic-replacement")
            credential.locator('[name="confirm"]').check()
            credential.get_by_role("button", name="Uložit typovaný údaj").click()
            expect(account.locator(".changes")).to_contain_text("Nahrazeno")
            assert "synthetic-replacement" not in page.content()
            account.locator('[value="check"]').click()
            expect(page.locator("#feedback")).to_contain_text("dešifrovat")
            page.on("dialog", lambda dialog: dialog.accept())
            account.locator('[value="disable"]').click()
            expect(account).to_have_attribute("data-state", "disabled")
            account.locator('[value="enable"]').click()
            expect(account).to_have_attribute("data-state", "unknown")
            account.locator('[value="delete"]').click()
            expect(account).to_have_count(0)
            page.locator("#vaultQuery").fill("")
            sandbox = page.locator('.vaultRow[data-ref="demo/sandbox/read/token"]')
            sandbox.locator("summary").first.click()
            sandbox.locator(".editProfile").first.click()
            expect(page.locator("#resource")).to_have_value("sandbox/read")
            env = page.locator('#profileEditor [name="environment"]')
            approval = page.locator('#profileEditor [name="approvalMode"]')
            for name in ("Sandbox", "Dev", "Staging"):
                env.select_option(name)
                approval.select_option("Auto")
                expect(approval).to_have_value("Auto")
            env.select_option("Prod")
            expect(approval).to_have_value("Manual")
            expect(approval.locator('option[value="Auto"]')).to_have_js_property("disabled", True)
            approval.select_option("Identity")
            env.select_option("ProdAdmin")
            expect(approval).to_be_disabled()
            expect(approval).to_have_value("Identity")
            env.select_option("Sandbox")
            approval.select_option("Auto")
            page.locator('#profileEditor input[name="display"]').fill("Testovací název")
            page.locator('#profileEditor select[name="bindingMode"]').select_option("typed")
            page.locator('#profileEditor select[name="credentialKind"]').select_option("UsernamePassword")
            page.locator('#profileEditor input[name="credentialReference"]').fill("demo/sandbox/account")
            expect(page.locator("#fieldMapping")).to_contain_text("CB_USERNAME")
            expect(page.locator("#fieldMapping")).to_contain_text("CB_PASSWORD")
            page.locator("#profileEditor button").click()
            expect(page.locator("#changes")).to_contain_text("sandbox/read")
            profiles = json.loads(page.locator('textarea[name="json"]').input_value())
            profile = next(p for p in profiles if p["id"] == "sandbox/read")
            assert profile["displayName"] == "Testovací název"
            assert profile["credentialKind"] == "UsernamePassword"
            assert profile["environment"] == "Sandbox" and profile["approvalMode"] == "Auto"
            assert profile["processProfile"]["credentialReference"] == "demo/sandbox/account"
            assert not profile["processProfile"].get("staticSecretBindings")
            assert not profile["processProfile"].get("allowedDynamicEnvironmentVariables")
        if action == "revoke":
            page.locator("#addAccess").click()
            wizard = page.locator("#wizard")
            expect(wizard).to_be_visible()
            wizard.locator("[name=server]").fill("demo")
            expect(wizard.locator("[name=endpoint]")).to_have_value("https://example.invalid")
            wizard.locator("[name=server]").fill("Browser server")
            wizard.locator("[name=display]").fill("Wizard access")
            wizard.locator("[name=endpoint]").fill("tickets.example.invalid")
            wizard.locator("[name=permissions]").fill("read, tickets:read")
            wizard.locator("[name=aliases]").fill("tracker, team tickets, TRACKER")
            wizard.locator("[name=purpose]").fill("Ticket lookup for project ABC")
            wizard.locator("[name=environment]").select_option("ProdAdmin")
            expect(wizard.locator("[name=approvalMode]")).to_have_value("Identity")
            wizard.locator("[name=environment]").select_option("Sandbox")
            wizard.locator("[name=client]").select_option("e2e-agent")
            wizard.locator("[name=approvalMode]").select_option("Auto")
            wizard.locator("[name=delivery]").select_option("ssh.agent")
            expect(wizard.locator("[name=sshCommand]")).to_be_disabled()
            expect(wizard.locator("#agentNote")).to_be_visible()
            expect(wizard.locator("[name=kind]")).to_have_value("SshPrivateKey")
            wizard.locator("[name=delivery]").select_option("ssh.exec")
            expect(wizard.locator("[name=sshCommand]")).to_be_enabled()
            expect(wizard.locator("[name=kind]")).to_have_value("SshPrivateKey")
            expect(wizard.locator("[name=approvalMode]")).to_have_value("Identity")
            expect(wizard.locator("[name=fingerprint]")).to_be_visible()
            wizard.locator("[name=delivery]").select_option("jira.issue.status")
            wizard.locator("[name=kind]").select_option("OAuthRefresh")
            expect(wizard.locator("[name=publicClient]")).to_be_visible()
            expect(wizard.locator("[name=apiTarget]")).to_be_visible()
            wizard.locator("[name=delivery]").select_option("check")
            wizard.locator("[name=approvalMode]").select_option("Auto")
            expect(wizard.locator("#review")).to_contain_text("Wizard access")
            wizard.locator("[name=kind]").select_option("UsernamePassword")
            expect(wizard.locator("#variables")).to_contain_text("CB_PASSWORD")
            wizard.locator('[name="field.username"]').fill("synthetic-login")
            wizard.locator('[name="field.password"]:visible').fill("synthetic-wizard-secret")
            expect(wizard.locator("#review")).not_to_contain_text("synthetic-wizard-secret")
            wizard.locator("[name=confirm]").check()
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
            with page.expect_response(lambda r: r.url.endswith("/manage/create")) as created:
                wizard.get_by_role("button", name="Uložit přístup").click()
            assert created.value.status == 204, created.value.text()
            expect(page.locator("#vaultRows")).to_contain_text("Wizard access")
            expect(page.locator("#vaultRows")).to_contain_text("Ticket lookup for project ABC")
            expect(page.locator("#vaultRows")).to_contain_text("tracker, team tickets")
            assert "synthetic-wizard-secret" not in page.content()
            page.locator("#vaultEnv").select_option("Sandbox")
            page.locator("#vaultKind").select_option("UsernamePassword")
            expect(page.locator(".vaultRow:visible")).to_have_count(1)
            row = page.locator(".vaultRow:visible").first
            row.locator("summary").first.click()
            row.locator(".editVault").click()
            editor = page.locator("#vaultEditor")
            editor.locator("[name=permissions]").fill("read, tickets:read, audit")
            editor.locator("[name=confirm]").check()
            with page.expect_response(lambda r: r.url.endswith("/manage/vault-edit")) as edited:
                editor.get_by_role("button", name="Uložit změny").click()
            assert edited.value.status == 204, edited.value.text()
            expect(page.locator("#feedback")).to_contain_text("Přístup byl upraven")
            expect(page.locator("#vaultRows")).to_contain_text("tickets:read, audit")
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        assert not errors, errors
        browser.close()
        print(f"PASS browser {action} at mobile and desktop widths")


if __name__ == "__main__":
    main(*sys.argv[1:])
