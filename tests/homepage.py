"""Run with Python and Playwright against an export served at the supplied URL.

Example: python tests/homepage.py http://localhost:8000/Wallpaper-Turbo/ msedge
"""
import sys
from playwright.sync_api import sync_playwright, expect


def check_brand(page):
    expect(page.locator('link[rel="icon"][type="image/svg+xml"]')).to_have_attribute(
        "href", "/Wallpaper-Turbo/wallpaper-turbo.svg")
    expect(page.locator('link[rel="icon"][type="image/x-icon"]')).to_have_attribute(
        "href", "/Wallpaper-Turbo/favicon.ico?v=folded-w")
    expect(page.locator("header img")).to_be_visible()
    for logo in page.locator("header img, footer img").all():
        expect(logo).to_have_attribute("src", "/Wallpaper-Turbo/wallpaper-turbo.svg")
        expect(logo).to_have_js_property("complete", True)
        assert logo.evaluate("img => img.naturalWidth > 0")


def check_homepage(browser, url):
    page = browser.new_page(viewport={"width": 1366, "height": 768})
    page.set_default_timeout(8000)
    errors = []
    page.on("pageerror", lambda e: errors.append(str(e)))
    page.goto(url)
    check_brand(page)
    assert page.evaluate("getComputedStyle(document.documentElement).scrollBehavior") == "smooth"
    page.evaluate("window.__scrollEvents = []; window.addEventListener('scroll', () => window.__scrollEvents.push(window.scrollY), { passive: true })")
    page.evaluate("document.addEventListener('scrollend', () => window.downloadScrollDone = true, {once:true})")
    page.locator('header nav a[href="#download"]').click()
    page.wait_for_function("window.downloadScrollDone && window.scrollY > 400")
    expect(page.locator("#download")).to_be_in_viewport()
    assert page.evaluate("window.__scrollEvents.length >= 2")
    page.evaluate("window.scrollTo({ top: 0, behavior: 'instant' })")
    page.wait_for_function("window.scrollY === 0")
    video = page.locator(".preview")
    expect(video).to_have_attribute("src", "/Wallpaper-Turbo/wallpaper-turbo-demo.mp4")
    expect(video).to_have_attribute("poster", "/Wallpaper-Turbo/wallpaper-turbo-demo.jpg")
    page.wait_for_function("document.querySelector('.preview').currentTime > 0.1")
    assert video.evaluate("v => v.duration") == 15.5
    page.locator("footer").scroll_into_view_if_needed()
    page.wait_for_function("document.querySelector('.preview').paused")
    page.evaluate("window.scrollTo(0,0)")
    page.wait_for_function("!document.querySelector('.preview').paused")
    page.evaluate("""() => {
        Object.defineProperty(document, 'hidden', {value:true, configurable:true});
        document.dispatchEvent(new Event('visibilitychange'));
    }""")
    expect(video).to_have_js_property("paused", True)
    page.evaluate("""() => {
        delete document.hidden;
        document.dispatchEvent(new Event('visibilitychange'));
    }""")
    expect(video).to_have_js_property("paused", False)
    video.evaluate("v => v.pause()")
    page.locator("footer").scroll_into_view_if_needed()
    page.evaluate("window.scrollTo(0,0)")
    page.wait_for_timeout(400)
    assert video.evaluate("v => v.paused")
    video.evaluate("v => v.play()")
    page.locator(".expand").click()
    expect(page.get_by_role("dialog")).to_be_visible()
    page.keyboard.press("Escape")
    expect(page.locator(".expand")).to_be_focused()
    page.wait_for_function("!document.querySelector('.preview').paused")

    for width in [320, 390, 768, 1024, 1440]:
        page.set_viewport_size({"width": width, "height": 850})
        for choice in page.locator(".choice").all():
            choice.click()
            expect(choice).to_have_attribute("aria-pressed", "true")
            assert page.evaluate("document.documentElement.scrollWidth") == width
    page.locator(".choice").first.click()
    slider = page.get_by_role("slider")
    slider.focus()
    slider.press("End")
    expect(slider).to_have_value("100")
    slider.press("Home")
    page.wait_for_function("document.querySelector('.scene video').currentTime>0.1")
    for label in ("GIF", "Video", "Image", "Video"):
        page.get_by_role("button", name=label, exact=True).click()
        sample = page.locator(".scene video")
        expect(sample).to_have_js_property("paused", label == "Image")
        if label != "Image":
            page.wait_for_function("document.querySelector('.scene video').currentTime > 0.1")
        if label == "GIF":
            expect(page.locator(".scene .sample img")).to_have_attribute("src", "/Wallpaper-Turbo/lake.webp")
    page.get_by_role("button", name="Pause example").click()
    expect(page.locator(".scene video")).to_have_js_property("paused", True)
    page.get_by_role("button", name="GIF", exact=True).click()
    expect(page.locator(".scene video")).to_have_js_property("paused", False)
    page.locator(".choice").nth(1).click()
    scene = page.locator(".scene video")
    page.get_by_role("button", name="Start game").click()
    expect(page.get_by_text("Wallpaper paused", exact=True)).to_be_visible()
    assert scene.evaluate("v => v.paused")
    page.get_by_role("button", name="Return to desktop").click()
    expect(scene).to_have_js_property("paused", False)
    page.locator(".choice").nth(2).click()
    expect(scene).to_have_js_property("paused", False)
    page.get_by_role("button", name="Power Saver", exact=True).click()
    expect(page.locator("#example")).to_contain_text("static previews")
    expect(scene).to_have_js_property("paused", True)
    page.get_by_role("button", name="High Performance", exact=True).click()
    expect(scene).to_have_js_property("paused", False)
    page.locator(".choice").nth(3).click()
    page.get_by_role("button", name="Go offline").click()
    expect(scene).to_have_js_property("paused", False)
    page.locator('footer a[href="#guide"]').click()
    expect(page.locator(".steps")).to_be_in_viewport()
    report_btn = page.locator("footer").get_by_role("button", name="Report an issue")
    report_btn.click()
    issue_dialog = page.get_by_role("dialog", name="Report an issue")
    expect(issue_dialog).to_be_visible()
    github_channel = issue_dialog.get_by_role("link", name="GitHub Issues")
    expect(github_channel).to_have_attribute("href", "https://github.com/COSMO-ARNAB/Wallpaper-Turbo/issues")
    expect(github_channel).to_have_attribute("target", "_blank")
    expect(github_channel).to_have_attribute("rel", "noopener noreferrer")
    email_channel = issue_dialog.get_by_role("link", name="Email arnabch05@gmail.com")
    expect(email_channel).to_have_attribute("href", "mailto:arnabch05@gmail.com?subject=Wallpaper%20Turbo%20Issue%20Report")
    gh_box = github_channel.bounding_box()
    em_box = email_channel.bounding_box()
    assert gh_box is not None and em_box is not None
    assert abs(gh_box["width"] - em_box["width"]) < 1
    page.keyboard.press("Escape")
    expect(issue_dialog).to_be_hidden()
    expect(report_btn).to_be_focused()
    report_btn.click()
    expect(issue_dialog).to_be_visible()
    box = issue_dialog.bounding_box()
    assert box is not None
    page.mouse.click(max(1, box["x"] - 20), max(1, box["y"] - 20))
    expect(issue_dialog).to_be_hidden()
    report_btn.click()
    expect(issue_dialog).to_be_visible()
    issue_dialog.get_by_role("button", name="Close ×").click()
    expect(issue_dialog).to_be_hidden()
    for route in ("privacy", "terms"):
        page.goto(url + route)
        check_brand(page)
        assert page.evaluate("document.documentElement.scrollWidth === window.innerWidth")
    page.goto(url + "404")
    expect(page.get_by_role("heading", name="Page not found")).to_be_visible()
    assert not errors, errors
    page.close()


def check_phone(browser, url):
    page = browser.new_page(viewport={"width": 390, "height": 844},
                            is_mobile=True, has_touch=True, reduced_motion="reduce")
    page.set_default_timeout(8000)
    page.add_init_script("""Object.defineProperty(navigator, 'clipboard', {
      configurable: true, value: { writeText: async text => { window.copied = text } }
    })""")
    page.goto(url, wait_until="networkidle")
    assert page.evaluate("getComputedStyle(document.documentElement).scrollBehavior") == "auto"
    assert page.locator(".preview").evaluate("v => v.paused")
    page.get_by_role("button", name="Copy download link").first.click()
    assert page.evaluate("window.copied") == page.locator(".install").first.get_attribute("href")
    page.locator(".expand").click()
    page.wait_for_function("document.fullscreenElement || document.querySelector('dialog').open")
    if page.evaluate("!!document.fullscreenEnabled"):
        assert page.evaluate("document.fullscreenElement === document.querySelector('.preview')")
        page.evaluate("document.exitFullscreen()")
    else:
        page.get_by_role("button", name="Close ×").click()
    page.evaluate("""() => {
        Object.defineProperty(document, 'fullscreenEnabled', {value:false});
        Object.defineProperty(navigator, 'clipboard', {value:undefined});
    }""")
    page.locator(".copy-download button").first.click()
    expect(page.locator(".copy-download input")).to_have_value(page.locator(".install").first.get_attribute("href"))
    page.locator(".expand").click()
    expect(page.get_by_role("dialog")).to_be_visible()
    expect(page.locator("dialog video")).to_have_js_property("paused", True)
    page.get_by_role("button", name="Close ×").click()
    report_btn = page.locator("footer").get_by_role("button", name="Report an issue")
    report_btn.click()
    issue_dialog = page.get_by_role("dialog", name="Report an issue")
    expect(issue_dialog).to_be_visible()
    assert page.evaluate("document.documentElement.scrollWidth === window.innerWidth")
    issue_dialog.get_by_role("button", name="Copy arnabch05@gmail.com").click()
    expect(issue_dialog.locator("input")).to_have_value("arnabch05@gmail.com")
    issue_dialog.get_by_role("button", name="Close ×").click()
    expect(issue_dialog).to_be_hidden()
    page.close()


if __name__ == "__main__":
    with sync_playwright() as p:
        browser = p.chromium.launch(channel=sys.argv[2] if len(sys.argv) > 2 else None)
        check_homepage(browser, sys.argv[1])
        check_phone(browser, sys.argv[1])
        print("Homepage checks passed")
