"""Run against a local Pages export with python tests/quota.py <homepage>."""
import sys
from playwright.sync_api import sync_playwright, expect


with sync_playwright() as playwright:
    browser = playwright.chromium.launch(channel="msedge")
    for remaining in (0, 1, 10):
        page = browser.new_page()
        requests = []

        def github(route):
            path = route.request.url.split("github.com/")[1]
            requests.append(path)
            if path == "rate_limit":
                route.fulfill(json={"resources": {"core": {"remaining": remaining}}})
            elif path.endswith("/latest"):
                route.fulfill(json={"tag_name": "v2.1.0"})
            else:
                route.fulfill(json=[{"assets": [{"id": 1, "name": "Wallpaper_Turbo_Setup.exe", "download_count": 42}]}])

        page.route("https://api.github.com/**", github)
        page.goto(sys.argv[1])
        stats = page.locator(".stats strong")
        expected = ["GitHub ↗", "GitHub ↗"] if remaining < 2 else ["v2.1.0", "42"]
        expect(stats).to_have_text(expected)
        assert requests.count("rate_limit") == 1
        assert len(requests) == (1 if remaining < 2 else 3)
        page.close()
    print("Quota checks passed")
