"use client";

import { useEffect, useId, useRef, useState } from "react";

type ReportIssueProps = {
  issuesUrl: string;
  email: string;
};

export function ReportIssue({ issuesUrl, email }: ReportIssueProps) {
  const dialogRef = useRef<HTMLDialogElement>(null);
  const titleId = useId();
  const [copyState, setCopyState] = useState<"ready" | "copied" | "manual">("ready");

  useEffect(() => {
    if (copyState !== "copied") return;
    const timer = setTimeout(() => setCopyState("ready"), 3500);
    return () => clearTimeout(timer);
  }, [copyState]);

  useEffect(() => {
    const dialog = dialogRef.current;
    if (!dialog || "closedBy" in HTMLDialogElement.prototype) return;

    const isOutside = (event: PointerEvent) => {
      const rect = dialog.getBoundingClientRect();
      return (
        event.clientX < rect.left ||
        event.clientX > rect.right ||
        event.clientY < rect.top ||
        event.clientY > rect.bottom
      );
    };

    let pressedOutside = false;
    const onPointerDown = (event: PointerEvent) => {
      pressedOutside = isOutside(event);
    };
    const onPointerUp = (event: PointerEvent) => {
      if (pressedOutside && isOutside(event)) {
        dialog.close();
      }
      pressedOutside = false;
    };

    dialog.addEventListener("pointerdown", onPointerDown);
    dialog.addEventListener("pointerup", onPointerUp);
    return () => {
      dialog.removeEventListener("pointerdown", onPointerDown);
      dialog.removeEventListener("pointerup", onPointerUp);
    };
  }, []);

  async function copyEmail() {
    try {
      await navigator.clipboard.writeText(email);
      setCopyState("copied");
    } catch {
      setCopyState("manual");
    }
  }

  function openDialog() {
    setCopyState("ready");
    dialogRef.current?.showModal();
  }

  return (
    <>
      <button type="button" onClick={openDialog}>
        Report an issue
      </button>
      <dialog
        ref={dialogRef}
        className="issue-dialog"
        aria-labelledby={titleId}
        onClose={() => setCopyState("ready")}
        {...({ closedby: "any" } as Record<string, string>)}
      >
        <div className="issue-dialog-panel">
          <div className="issue-dialog-head">
            <div>
              <h2 id={titleId} className="issue-dialog-title">
                Report an issue
              </h2>
              <p className="issue-dialog-subtitle">
                Choose a channel to send a bug report or feedback.
              </p>
            </div>
            <button
              type="button"
              className="issue-dialog-close"
              onClick={() => dialogRef.current?.close()}
            >
              Close ×
            </button>
          </div>

          <div className="issue-channels">
            <a
              className="issue-channel"
              href={issuesUrl}
              target="_blank"
              rel="noopener noreferrer"
              autoFocus
            >
              <span className="issue-channel-icon" aria-hidden="true">
                <svg
                  width="20"
                  height="20"
                  viewBox="0 0 24 24"
                  fill="none"
                  stroke="currentColor"
                  strokeWidth="1.7"
                  strokeLinecap="round"
                  strokeLinejoin="round"
                >
                  <circle cx="12" cy="12" r="9" />
                  <circle cx="12" cy="12" r="1.5" fill="currentColor" />
                </svg>
              </span>
              <span className="issue-channel-body">
                <strong className="issue-channel-name">
                  GitHub Issues <span aria-hidden="true">↗</span>
                </strong>{" "}
                <span className="issue-channel-desc">
                  Track bugs and feature requests publicly on GitHub
                </span>
              </span>
            </a>

            <a
              className="issue-channel"
              href={`mailto:${email}?subject=${encodeURIComponent("Wallpaper Turbo Issue Report")}`}
            >
              <span className="issue-channel-icon" aria-hidden="true">
                <svg
                  width="20"
                  height="20"
                  viewBox="0 0 24 24"
                  fill="none"
                  stroke="currentColor"
                  strokeWidth="1.7"
                  strokeLinecap="round"
                  strokeLinejoin="round"
                >
                  <rect x="3" y="5" width="18" height="14" rx="2" />
                  <path d="m3 7 9 6 9-6" />
                </svg>
              </span>
              <span className="issue-channel-body">
                <strong className="issue-channel-name">
                  Email <span aria-hidden="true">↗</span>
                </strong>{" "}
                <span className="issue-channel-desc">{email}</span>
              </span>
            </a>
          </div>

          <div className="issue-dialog-foot">
            <button
              type="button"
              className="issue-copy"
              onClick={copyEmail}
              aria-live="polite"
            >
              {copyState === "copied" ? `Copied ${email}` : `Copy ${email}`}
            </button>
            {copyState === "manual" && (
              <label className="issue-copy-manual">
                Copy this email address
                <input
                  readOnly
                  value={email}
                  onFocus={(e) => e.currentTarget.select()}
                />
              </label>
            )}
          </div>
        </div>
      </dialog>
    </>
  );
}
