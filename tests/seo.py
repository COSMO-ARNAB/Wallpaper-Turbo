"""Check the production export without executing client JavaScript."""
from html.parser import HTMLParser
import json
from pathlib import Path
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1] / "out"
base = "https://cosmo-arnab.github.io/Wallpaper-Turbo/"


class Page(HTMLParser):
    def __init__(self, filename):
        super().__init__()
        self.tags = []
        self.feed((root / filename).read_text(encoding="utf8"))

    def handle_starttag(self, tag, attrs):
        self.tags.append((tag, dict(attrs)))

    def select(self, element, **attrs):
        return [a for tag, a in self.tags if tag == element and attrs.items() <= a.items()]


urls = {e.text for e in ET.parse(root / "sitemap.xml").iterfind(".//{*}loc")}
assert urls == {base, base + "privacy", base + "terms"}
assert set((root / "sitemap.txt").read_text().splitlines()) == urls
assert "Sitemap: " + base + "sitemap.xml" in (root / "robots.txt").read_text()
for path in ("privacy", "terms", ""):
    page = Page((path or "index") + ".html")
    assert len(page.select("h1")) == 1
    assert page.select("link", rel="canonical")[0]["href"] == base + path
    assert page.select("meta", property="og:url")[0]["content"] == base + path
    assert page.select("meta", name="description")[0]["content"]
    assert not any("noindex" in a["content"] for a in page.select("meta", name="robots"))

html = (root / "index.html").read_text(encoding="utf8")
assert "<title>Wallpaper Turbo" in html and "Free Live Wallpapers for Windows 10" in html.split("</title>")[0]
assert len(page.select("script", type="application/ld+json")) == 1
app = json.loads(html.split('type="application/ld+json">')[1].split("</script>")[0])
assert app["@type"] == "SoftwareApplication" and app["url"] == base
assert app["offers"]["price"] == 0
assert app["downloadUrl"].endswith("/releases/latest/download/Wallpaper_Turbo_Setup.exe")
assert len(page.select("a", href=app["downloadUrl"])) == 2
for key in ("og:image", "twitter:image"):
    attr = "property" if key.startswith("og") else "name"
    assert page.select("meta", **{attr: key})[0]["content"] == app["image"]
assert (root / app["image"].removeprefix(base)).is_file()
assert len(app["screenshot"]) == 3
for url in app["screenshot"]:
    assert url.startswith(base) and (root / url[len(base):]).is_file()
    assert page.select("img", src=url.removeprefix("https://cosmo-arnab.github.io"))[0]["alt"]
assert len(page.select("summary")) >= 6
assert "Is Wallpaper Turbo available on Android or iOS?" in html
assert "Wallpaper Turbo is a free, open-source Windows app" in html
assert app["mainEntityOfPage"]["isPartOf"]["@id"] == "https://cosmo-arnab.github.io/#website"
assert app["logo"] == "https://cosmo-arnab.github.io/wallpaper-turbo-192.png"
print("SEO export checks passed")
