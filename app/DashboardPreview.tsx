"use client";

import { useEffect, useRef } from "react";

const demo = {
  width: 1280,
  height: 760,
  muted: true,
  playsInline: true,
  loop: true,
  controls: true,
  preload: "none" as const,
  "aria-label": "Wallpaper Turbo switching between a sunset lake and northern lights",
  poster: "/Wallpaper-Turbo/dashboard-demo.jpg",
  src: "/Wallpaper-Turbo/dashboard-demo.mp4",
};

export function DashboardPreview() {
  const video = useRef<HTMLVideoElement>(null);
  const large = useRef<HTMLVideoElement>(null);
  const dialog = useRef<HTMLDialogElement>(null);

  useEffect(() => {
    const player = video.current!;
    const motion = window.matchMedia("(prefers-reduced-motion: reduce)");
    const pauseIfReduced = () => {
      if (motion.matches) {
        player.pause();
        large.current?.pause();
      }
    };
    if (!motion.matches) {
      player.muted = true;
      void player.play().catch(() => {});
    }
    motion.addEventListener("change", pauseIfReduced);
    return () => motion.removeEventListener("change", pauseIfReduced);
  }, []);

  function transfer(from: HTMLVideoElement, to: HTMLVideoElement) {
    const playing = !from.paused;
    from.pause();
    to.currentTime = from.currentTime;
    if (playing) void to.play().catch(() => {});
  }

  return (
    <div className="showcase">
      <video {...demo} ref={video} className="preview w-full">
        <a href={demo.src}>Watch the dashboard demo</a>
      </video>
      <button className="expand" aria-haspopup="dialog" onClick={() => {
        dialog.current?.showModal();
        transfer(video.current!, large.current!);
      }}>
        <svg aria-hidden="true" width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5">
          <path d="M1 6V1h5m4 0h5v5m0 4v5h-5m-4 0H1v-5"/>
        </svg>
        Expand demo
      </button>
      <dialog ref={dialog} aria-label="Dashboard demo" onClose={() => transfer(large.current!, video.current!)}>
        <div className="flex items-center justify-between px-4">
          Dashboard demo
          <button className="py-3" onClick={() => dialog.current?.close()}>Close ×</button>
        </div>
        <video {...demo} ref={large} className="w-full" />
      </dialog>
    </div>
  );
}
