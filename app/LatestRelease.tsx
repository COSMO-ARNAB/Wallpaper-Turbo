"use client";

import { useEffect, useState } from "react";

// Both statistics mount together. Reserve one request for the latest release
// and use the remaining anonymous quota for the paginated installer count.
let quotaCheck: Promise<number> | undefined;
function releaseBudget() {
  quotaCheck ??= fetch("https://api.github.com/rate_limit", {
    credentials: "omit", cache: "no-store", signal: AbortSignal.timeout(5000),
  }).then(async response => {
    if (!response.ok) return 0;
    const remaining = (await response.json()).resources?.core?.remaining;
    return Number.isSafeInteger(remaining) && remaining >= 2 ? remaining : 0;
  }).catch(() => 0).finally(() => { quotaCheck = undefined; });
  return quotaCheck;
}

export function LatestRelease({ href }: { href: string }) {
  const [tag, setTag] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 8000);

    async function checkRelease() {
      try {
        if (!(await releaseBudget())) {
          if (!controller.signal.aborted) setTag("");
          return;
        }
        const response = await fetch(
          "https://api.github.com/repos/COSMO-ARNAB/Wallpaper-Turbo/releases/latest",
          { signal: controller.signal, cache: "no-store", credentials: "omit" }
        );
        if (!response.ok) {
          if (!controller.signal.aborted) setTag("");
          return;
        }
        const release = await response.json();
        if (!controller.signal.aborted) {
          setTag(typeof release?.tag_name === "string" ? release.tag_name.trim() : "");
        }
      } catch {
        if (!controller.signal.aborted) setTag("");
      } finally {
        clearTimeout(timeout);
      }
    }

    void checkRelease();
    return () => {
      controller.abort();
      clearTimeout(timeout);
    };
  }, []);

  return (
    <a href={href} className="stat" target="_blank" rel="noopener noreferrer">
      <svg aria-hidden="true" viewBox="0 0 24 24"><path d="M3 3h10l9 9-10 10-9-9z"/><circle cx="8" cy="8" r="1.5"/></svg>
      <span>Latest release</span>
      <strong>{tag === null ? "Checking…" : tag || "GitHub ↗"}</strong>
    </a>
  );
}

const installers = new Set(["Wallpaper_Turbo_Setup.exe", "WallpaperTurbo-Installer.exe"]);

async function countDownloads(signal: AbortSignal) {
  const budget = await releaseBudget();
  const seen = new Set<number>();
  let total = 0;
  for (let page = 1; page < budget; page++) {
    const response = await fetch(
      "https://api.github.com/repos/COSMO-ARNAB/Wallpaper-Turbo/releases?per_page=100&page=" + page,
      { signal, credentials: "omit", cache: "no-store" }
    );
    if (!response.ok) return null;
    const releases = await response.json();
    if (!Array.isArray(releases)) return null;
    for (const release of releases) {
      if (release.draft) continue;
      for (const asset of release.assets) {
        if (!installers.has(asset.name) || seen.has(asset.id)) continue;
        if (!Number.isSafeInteger(asset.download_count) || asset.download_count < 0) return null;
        seen.add(asset.id);
        total += asset.download_count;
      }
    }
    if (releases.length < 100) return seen.size ? total : null;
  }
  return null;
}

export function DownloadCount({ href }: { href: string }) {
  const [count, setCount] = useState<number | null | undefined>(undefined);

  useEffect(() => {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 10000);
    countDownloads(controller.signal)
      .then(total => {
        if (!controller.signal.aborted) setCount(total);
      })
      .catch(() => {
        if (!controller.signal.aborted) setCount(null);
      })
      .finally(() => clearTimeout(timeout));
    return () => {
      controller.abort();
      clearTimeout(timeout);
    };
  }, []);

  return (
    <a href={href} className="stat" target="_blank" rel="noopener noreferrer">
      <svg aria-hidden="true" viewBox="0 0 24 24"><path d="M12 3v12m-5-5 5 5 5-5M4 15v5h16v-5"/></svg>
      <span>{count === null ? "All releases" : "Installer downloads"}</span>
      <strong>{count === undefined ? "Checking…" : count === null ? "GitHub ↗" : count.toLocaleString("en-US")}</strong>
    </a>
  );
}
