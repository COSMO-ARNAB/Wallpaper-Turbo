"use client";

import { useEffect, useState } from "react";

export function LatestRelease({ href }: { href: string }) {
  const [tag, setTag] = useState("");

  useEffect(() => {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 8000);

    async function checkRelease() {
      try {
        const response = await fetch(
          "https://api.github.com/repos/COSMO-ARNAB/Wallpaper-Turbo/releases/latest",
          { signal: controller.signal, cache: "no-store", credentials: "omit" }
        );
        if (!response.ok) return;
        const release = await response.json();
        if (typeof release?.tag_name === "string" && !controller.signal.aborted) {
          setTag(release.tag_name.trim());
        }
      } catch {
        // The rolling release link remains usable when GitHub's API is unavailable.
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
    <a href={href} className="text-machine-grey hover:underline break-all">
      Latest release{tag && <span className="text-amber"> {tag}</span>}
    </a>
  );
}
