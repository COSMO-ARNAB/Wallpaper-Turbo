"use client";

import { useEffect, useState } from "react";

export function CopyDownload({ url }: { url: string }) {
  const [status, setStatus] = useState<"ready" | "copied" | "manual">("ready");

  useEffect(() => {
    if (status !== "copied") return;
    const timer = setTimeout(() => setStatus("ready"), 3500);
    return () => clearTimeout(timer);
  }, [status]);

  async function copy() {
    try {
      await navigator.clipboard.writeText(url);
      setStatus("copied");
    } catch {
      setStatus("manual");
    }
  }

  return (
    <div className="copy-download">
      <button onClick={copy} aria-live="polite">
        <svg aria-hidden="true" width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7">
          <rect x="8" y="8" width="13" height="13" rx="2"/>
          <path d="M15 5V4a1 1 0 0 0-1-1H5a2 2 0 0 0-2 2v9a1 1 0 0 0 1 1h1"/>
        </svg>
        {status === "copied" ? "Link copied for your PC" : "Copy download link"}
      </button>
      {status === "manual" && (
        <label>Copy this link to your Windows PC
          <input readOnly value={url} onFocus={e => e.currentTarget.select()} />
        </label>
      )}
    </div>
  );
}
