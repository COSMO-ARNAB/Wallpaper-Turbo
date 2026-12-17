"use client";

import { useRef, useState } from "react";
import { useVisibleVideo } from "./useVisibleVideo";

const demo = {
  width: 1280,
  height: 720,
  muted: true,
  playsInline: true,
  loop: true,
  controls: true,
  preload: "none" as const,
  "aria-label": "Wallpaper Turbo demo showing how to import Polar Night, apply it and see the aurora move behind desktop icons",
  poster: "/Wallpaper-Turbo/wallpaper-turbo-demo.jpg",
  src: "/Wallpaper-Turbo/wallpaper-turbo-demo.mp4",
};

type SafariVideo = HTMLVideoElement & { webkitEnterFullscreen?: () => void };

export function DashboardPreview() {
  const video = useRef<HTMLVideoElement>(null);
  const large = useRef<HTMLVideoElement>(null);
  const dialog = useRef<HTMLDialogElement>(null);
  const [expanded, setExpanded] = useState(false);
  const inlinePaused = useVisibleVideo(video, !expanded);
  const dialogPaused = useVisibleVideo(large, expanded);

  async function expand() {
    const player = video.current! as SafariVideo;
    if (window.matchMedia("(max-width: 767px), (pointer: coarse) and (max-height: 540px)").matches) {
      try {
        if (document.fullscreenEnabled && player.requestFullscreen) {
          await player.requestFullscreen();
          return;
        }
        if (player.webkitEnterFullscreen && player.readyState > 0) {
          player.webkitEnterFullscreen();
          return;
        }
      } catch {
        // Browsers may refuse native fullscreen in embedded pages.
      }
    }
    dialogPaused.current = inlinePaused.current;
    large.current!.currentTime = player.currentTime;
    dialog.current!.showModal();
    setExpanded(true);
  }

  function close() {
    inlinePaused.current = dialogPaused.current;
    video.current!.currentTime = large.current!.currentTime;
    setExpanded(false);
  }

  return (
    <div className="showcase">
      <video {...demo} ref={video} className="preview w-full">
        <a href={demo.src}>Watch the import demo</a>
      </video>
      <button className="expand" onClick={expand}>
        <svg aria-hidden="true" width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5">
          <path d="M1 6V1h5m4 0h5v5m0 4v5h-5m-4 0H1v-5"/>
        </svg>
        Expand demo
      </button>
      <dialog ref={dialog} aria-label="Wallpaper import demo" onClose={close}
        onClick={event => { if (event.target === event.currentTarget) dialog.current?.close(); }}>
        <div className="flex items-center justify-between px-4">
          Wallpaper import demo
          <button className="py-3" onClick={() => dialog.current?.close()}>Close ×</button>
        </div>
        <video {...demo} ref={large} className="w-full" />
        <p className="rotate-tip">Rotate your phone for a wider view.</p>
      </dialog>
    </div>
  );
}
