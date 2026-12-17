"use client";

import { useEffect, useRef, type RefObject } from "react";

// Visibility pauses are temporary. A pause from the controls lasts until the user plays again.
export function useVisibleVideo(
  ref: RefObject<HTMLVideoElement | null>,
  enabled = true,
  sourceKey?: string,
) {
  const manualPause = useRef(false);
  const prevSource = useRef(sourceKey);

  useEffect(() => {
    if (prevSource.current !== sourceKey) {
      prevSource.current = sourceKey;
      manualPause.current = false;
    }
    const player = ref.current!;
    const motion = window.matchMedia("(prefers-reduced-motion: reduce)");
    let visible = false;
    let allowMotion = !motion.matches;

    function canPlay() {
      return enabled && !document.hidden && (visible || document.fullscreenElement === player);
    }

    function update() {
      if (!canPlay() || !allowMotion || manualPause.current) {
        player.pause();
      } else if (player.paused) {
        // Native controls remain available if the browser blocks autoplay.
        void player.play().catch(() => {});
      }
    }

    function onPlay() {
      manualPause.current = false;
      allowMotion = true;
      if (!canPlay()) player.pause();
    }

    function onPause() {
      if (player.paused && canPlay() && allowMotion) manualPause.current = true;
    }

    function onMotion() {
      allowMotion = !motion.matches;
      update();
    }

    const observer = new IntersectionObserver(([entry]) => {
      visible = entry.isIntersecting && entry.intersectionRatio > 0;
      update();
    }, { threshold: [0, 0.01] });

    observer.observe(player);
    player.addEventListener("play", onPlay);
    player.addEventListener("pause", onPause);
    document.addEventListener("visibilitychange", update);
    document.addEventListener("fullscreenchange", update);
    motion.addEventListener("change", onMotion);
    if (!enabled) player.pause();
    return () => {
      observer.disconnect();
      player.removeEventListener("play", onPlay);
      player.removeEventListener("pause", onPause);
      document.removeEventListener("visibilitychange", update);
      document.removeEventListener("fullscreenchange", update);
      motion.removeEventListener("change", onMotion);
    };
  }, [ref, enabled, sourceKey]);

  return manualPause;
}
