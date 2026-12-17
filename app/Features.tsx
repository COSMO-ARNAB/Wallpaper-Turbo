"use client";

import Image from "next/image";
import { useRef, useState } from "react";
import { useVisibleVideo } from "./useVisibleVideo";

const scenes = [
  {
    name: "Wallpaper formats",
    title: "Make your desktop your own",
    path: "M3 5h18v14H3z M10 9l5 3-5 3z",
  },
  {
    name: "Game pause",
    title: "Pause during games",
    path: "M8 6h8q4 0 5 6l1 5q-1 4-6-1H8q-5 5-6 1l1-5q1-6 5-6z M6 11h4m-2-2v4m7-1h.5m2-2h.5",
  },
  {
    name: "GPU settings",
    title: "Choose a power profile",
    path: "M3 6h4m4 0h10M3 12h10m4 0h4M3 18h4m4 0h10 M7 4h4v4H7z M13 10h4v4h-4z M7 16h4v4H7z",
  },
  {
    name: "Offline playback",
    title: "Keep your files local",
    path: "M12 2l9 4v6q0 6-9 10-9-4-9-10V6z M8 12l3 3 5-6",
  },
];

const formats = ["Video", "GIF", "Image"];
const profiles = ["Power Saver", "Balanced", "High Performance"];
const descriptions = [
  "Power Saver enables battery saver and static previews in the app.",
  "Balanced keeps live previews on and turns off battery saver.",
  "High Performance enables hardware acceleration and live previews.",
];

function Options({ labels, value, select }: {
  labels: string[];
  value: number;
  select: (i: number) => void;
}) {
  return labels.map((label, i) => (
    <button key={label} aria-pressed={i === value} onClick={() => select(i)}>{label}</button>
  ));
}

function Example({ index }: { index: number }) {
  const [format, setFormat] = useState(0);
  const [split, setSplit] = useState(40);
  const [profile, setProfile] = useState(1);
  const [gaming, setGaming] = useState(false);
  const [offline, setOffline] = useState(false);
  const [playing, setPlaying] = useState(false);
  const video = useRef<HTMLVideoElement>(null);
  const compare = index === 0;
  const still = compare && format === 2;
  const sunset = compare && format === 1;
  const moving = !still && !(index === 2 && profile === 0);
  const source = sunset ? "/Wallpaper-Turbo/lake-loop.mp4" : "/Wallpaper-Turbo/polar-night.mp4";
  useVisibleVideo(video, moving && !gaming && split < 100, source);

  function selectFormat(next: number) {
    if (next !== format) setPlaying(false);
    setFormat(next);
    setSplit(40);
  }

  const descriptionsByScene = [
    "Drag the divider to compare wallpapers. Import MP4, MKV or WebM videos, animated GIFs, or JPG and PNG images.",
    "Try the game simulation. A full-screen game pauses the wallpaper until you return to the desktop.",
    "Try a profile here to see what it changes in the app. " + descriptions[profile],
    "Simulate losing your connection. A video saved on your computer keeps playing without internet access.",
  ];

  function togglePlayback() {
    const player = video.current!;
    if (player.paused) void player.play().catch(() => {});
    else player.pause();
  }

  return (
    <div id="example">
      <div className="scene" data-scene={index} data-paused={index === 1 && gaming ? "true" : undefined}>
        <Image src={sunset ? "/Wallpaper-Turbo/aurora.webp" : "/Wallpaper-Turbo/lake.webp"} alt="" fill loading="eager" />
        <div className="sample" style={{ clipPath: compare ? "inset(0 0 0 " + split + "%)" : undefined }}>
          <Image src={sunset ? "/Wallpaper-Turbo/lake.webp" : "/Wallpaper-Turbo/aurora.webp"} alt="" fill loading="eager" />
          <video key={source} ref={video} muted playsInline loop preload="none" aria-hidden="true"
            hidden={!moving} onPlaying={() => setPlaying(true)} onPause={() => setPlaying(false)}
            poster={sunset ? "/Wallpaper-Turbo/lake.webp" : "/Wallpaper-Turbo/aurora.webp"}
            src={source} />
        </div>
        {compare && <>
          <div className="divider" style={{ left: split + "%" }} aria-hidden="true"><span>↔</span></div>
          <input type="range" min={0} max={100} value={split} aria-label="Compare original and new wallpaper"
            aria-valuetext={split + "% original wallpaper"} onChange={e => setSplit(e.target.valueAsNumber)} />
          {split > 30 && <small>Original</small>}
          {split < 74 && <small className="right-label">{formats[format]}</small>}
        </>}
        {index === 1 && <strong>{gaming ? "Wallpaper paused" : "Desktop active"}</strong>}
        {index === 2 && <strong>{profiles[profile]}</strong>}
        {index === 3 && <strong>{offline ? "Offline" : "Online"} · Polar Night.mp4</strong>}
      </div>
      <div className="demo-options" role="group" aria-label={scenes[index].name + " simulation"}>
        {compare && <Options labels={formats} value={format} select={selectFormat} />}
        {index === 1 && <button onClick={() => setGaming(!gaming)}>{gaming ? "Return to desktop" : "Start game"}</button>}
        {index === 2 && <Options labels={profiles} value={profile} select={setProfile} />}
        {index === 3 && <button onClick={() => setOffline(!offline)}>{offline ? "Reconnect" : "Go offline"}</button>}
        {moving && !gaming && split < 100 && <button className="sample-control" aria-label={playing ? "Pause example" : "Play example"} onClick={togglePlayback}>
          <svg aria-hidden="true" viewBox="0 0 16 16" fill="currentColor" width="16" height="16">
            <path d={playing ? "M3 2h3v12H3zM10 2h3v12h-3z" : "M3 1l11 7-11 7z"} />
          </svg>
        </button>}
      </div>
      <div aria-live="polite">
        <h3 className="mt-5 text-2xl font-semibold">{scenes[index].title}</h3>
        <p className="mt-2 text-machine-grey leading-relaxed">{descriptionsByScene[index]}</p>
      </div>
    </div>
  );
}

export function Features() {
  const [index, setIndex] = useState(0);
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
      <Example index={index} key={index} />
    </section>
  );
}
