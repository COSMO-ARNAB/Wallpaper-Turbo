"use client";

import { useEffect, useRef } from "react";

export function DashboardPreview() {
  const video = useRef<HTMLVideoElement>(null);

  useEffect(() => {
    const player = video.current;
    if (!player) return;

    const motion = window.matchMedia("(prefers-reduced-motion: reduce)");
    const pauseIfReduced = () => {
      if (motion.matches) player.pause();
    };
    if (!motion.matches) {
      player.muted = true;
      // Native controls remain available when the browser blocks autoplay.
      void player.play().catch(() => {});
    }
    motion.addEventListener("change", pauseIfReduced);
    return () => motion.removeEventListener("change", pauseIfReduced);
  }, []);

  return (
    <video
      ref={video}
      className="preview w-full"
      width={1280}
      height={760}
      muted
      playsInline
      loop
      controls
      preload="none"
      aria-label="Wallpaper Turbo dashboard demo switching between a sunset lake and a northern lights wallpaper"
      poster="/Wallpaper-Turbo/dashboard-demo.jpg"
      src="/Wallpaper-Turbo/dashboard-demo.mp4"
    >
      <a href="/Wallpaper-Turbo/dashboard-demo.mp4">Watch the dashboard demo</a>
    </video>
  );
}
