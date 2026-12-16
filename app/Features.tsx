"use client";

import { useState } from "react";

const scenes = [
  {
    name: "Wallpaper formats",
    title: "Play more than video",
    copy: "Use MP4, MKV or WebM videos, load a web page or run a DirectX 11 shader. Your desktop shortcuts stay on top.",
    path: "M3 5h18v14H3z M10 9l5 3-5 3z",
    caption: "Amber Lake.mp4",
  },
  {
    name: "Game pause",
    title: "Pause during games",
    copy: "Wallpaper Turbo pauses playback when a game fills your screen. Return to the desktop to see your wallpaper move again.",
    path: "M8 6h8q4 0 5 6l1 5q-1 4-6-1H8q-5 5-6 1l1-5q1-6 5-6z M6 11h4m-2-2v4m7-1h.5m2-2h.5",
    caption: "Full-screen game detected",
  },
  {
    name: "GPU settings",
    title: "Choose a power profile",
    copy: "Switch between Power Saver, Balanced and High Performance. Monitor GPU usage in the dashboard as you try each setting.",
    path: "M3 6h4m4 0h10M3 12h10m4 0h4M3 18h4m4 0h10 M7 4h4v4H7z M13 10h4v4h-4z M7 16h4v4H7z",
    caption: "Performance settings",
  },
  {
    name: "Offline playback",
    title: "Keep your files local",
    copy: "Play videos from your own library without an internet connection. Your files stay on your PC. Web wallpapers may need a connection.",
    path: "M12 2l9 4v6q0 6-9 10-9-4-9-10V6z M8 12l3 3 5-6",
    caption: "Local video • Offline",
  },
];

export function Features() {
  const [index, setIndex] = useState(0);
  const scene = scenes[index];
  return (
    <section id="features" className="wrap">
      <div>
        <h2 className="label mb-4">Explore features</h2>
        {scenes.map((item, i) => (
          <button key={item.name} className="choice" aria-pressed={index === i}
            aria-controls="example" onClick={() => setIndex(i)}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinejoin="round" strokeLinecap="round" aria-hidden="true">
              <path d={item.path} />
            </svg>
            {item.name}<span aria-hidden="true">→</span>
          </button>
        ))}
      </div>
      <div id="example" aria-live="polite" aria-atomic="true">
        <div className="scene" data-scene={index} aria-hidden="true">
          {index === 0 && <div className="folders"><span>Files</span><span>Music</span></div>}
          {index === 1 && <strong>Ⅱ　Wallpaper paused</strong>}
          {index === 2 && <strong>Power Saver　 <b>✓ Balanced</b>　 High Performance</strong>}
          {index === 3 && <strong>Videos　/　Polar Night.mp4</strong>}
          <small>{scene.caption}</small>
        </div>
        <h3 className="mt-5 text-2xl font-semibold">{scene.title}</h3>
        <p className="mt-2 text-machine-grey leading-relaxed">{scene.copy}</p>
      </div>
    </section>
  );
}
