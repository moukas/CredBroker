"""Use a fresh browser profile against the disposable e2e.ps1 instance only."""
import re
import sys

from playwright.sync_api import expect, sync_playwright


def main(url, action, identifier):
    if not re.fullmatch(r"http://127\.0\.0\.1:\d+", url) or not re.fullmatch(
        r"(req|consent)_[0-9a-f]{32}", identifier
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
        expect(page.get_by_role("heading", level=1)).to_have_text("Credential Broker")
        for width in (1280, 390):
            page.set_viewport_size({"width": width, "height": 850})
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), width
        if action == "approve":
            form = page.locator(f'form[action="/approve/{identifier}"]')
            expect(form.get_by_role("button", name="Approve once")).to_be_visible()
            form.get_by_role("spinbutton").fill("120")
            button = form.get_by_role("button", name="Approve for conversation")
        elif action == "revoke":
            form = page.locator('form[action="/manage/revoke"]').filter(
                has=page.locator(f'input[name=id][value="{identifier}"]')
            )
            form.get_by_role("checkbox").check()
            button = form.get_by_role("button", name="Revoke access")
        else:
            raise ValueError("Unsupported action")
        with page.expect_response(lambda r: r.request.method == "POST") as submitted:
            button.click()
        post = submitted.value
        assert post.status == 302, (post.status, post.request.headers.get("origin"), post.request.headers.get("sec-fetch-site"))
        expect(form).to_have_count(0)
        assert not errors, errors
        browser.close()
        print(f"PASS browser {action} at mobile and desktop widths")


if __name__ == "__main__":
    main(*sys.argv[1:])
