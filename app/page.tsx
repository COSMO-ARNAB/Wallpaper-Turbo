import Image from "next/image";
import { DashboardPreview } from "./DashboardPreview";
import { DownloadCount, LatestRelease } from "./LatestRelease";


const repo = "https://github.com/COSMO-ARNAB/Wallpaper-Turbo";
const release = repo + "/releases/latest";

function Installer() {
  return <a className="install" href={release + "/download/Wallpaper_Turbo_Setup.exe"}>
    <svg aria-hidden="true" width="18" height="18" viewBox="0 0 18 18" fill="currentColor">
      <path d="M0 0h8v8H0zm10 0h8v8h-8zM0 10h8v8H0zm10 0h8v8h-8z"/>
    </svg>Download for Windows
  </a>;
}

export default function Home() {
  return (
    <div id="top" className="landing">
      <a className="sr-only focus:not-sr-only" href="#main-content">Skip to content</a>
      <header>
        <nav className="wrap flex items-center gap-6 py-4" aria-label="Main">
          <a className="mr-auto flex items-center gap-2 font-semibold" href="#top">
            <Image src="/Wallpaper-Turbo/icon.svg" width={32} height={32} alt="" />Wallpaper Turbo
          </a>
          <a className="hidden sm:block" href="#features">Features</a>
          <a className="hidden sm:block" href={repo}>GitHub ↗</a>
          <a className="rounded-lg border border-white/30 px-3 py-2" href="#download">Download ↓</a>
        </nav>
      </header>
      <main id="main-content">
        <section id="hero" className="wrap hero">
          <div>
            <p className="label">Free forever · <a href={repo} className="underline underline-offset-4">Open source</a></p>
            <h1>Live <br/>wallpapers <br/>for <span className="text-amber">Windows</span></h1>
            <p className="copy">Play a video, web page or shader behind your desktop icons on Windows 10 and 11. Wallpaper Turbo pauses playback when you start a full-screen game.</p>
            <Installer />
            <div className="stats">
              <LatestRelease href={release} />
              <DownloadCount href={repo + "/releases"} />
            </div>
          </div>
          <DashboardPreview />
        </section>
        <section id="features" className="wrap grid gap-7 md:grid-cols-3">
          {[
            ["M3 5h18v14H3z M10 9l5 3-5 3z", "Choose your wallpaper", "Import MP4, MKV or WebM videos, load a web page or run a DirectX 11 shader."],
            ["M2 8l10-5 10 5-10 5z M2 12l10 5 10-5 M2 16l10 5 10-5", "Keep your icons handy", "Open shortcuts and work with files as usual. Your wallpaper plays underneath them."],
            ["M3 6h4m4 0h10M3 12h10m4 0h4M3 18h4m4 0h10 M7 4h4v4H7z M13 10h4v4h-4z M7 16h4v4H7z", "Control GPU use", "Choose Power Saver, Balanced or High Performance. Check GPU use right on the dashboard."],
          ].map(([path, title, body]) => <article key={title}>
            <svg width="32" height="32" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinejoin="round" strokeLinecap="round" className="text-amber" aria-hidden="true">
              <path d={path} />
            </svg>
            <h2 className="mt-3 text-xl lg:text-2xl font-semibold">{title}</h2>
            <p className="mt-2 text-machine-grey leading-relaxed">{body}</p>
          </article>)}
        </section>
        <section id="download" className="wrap text-center">
          <h2 className="text-4xl font-semibold mb-3">Get Wallpaper Turbo</h2>
          <p className="license">Free forever <a className="text-amber underline underline-offset-4" href={repo + "/blob/main/LICENSE"}>Open source under GPL&nbsp;v3</a></p>
          <Installer />
          <p className="mt-5 text-machine-grey">Find release notes and the installer’s SHA-256 digest on <a className="underline" href={release}>GitHub Releases</a>.</p>
          <details id="guide" className="target:text-amber mx-auto mt-6 max-w-lg text-left">
            <summary className="cursor-pointer py-2 text-center font-semibold">Getting started on Windows</summary>
            <ol className="list-decimal pl-6 mt-3 space-y-2 text-machine-grey">
              <li>Download the installer, run it and open Wallpaper Turbo.</li>
              <li>On the dashboard, select your display and choose <strong>Import wallpaper</strong>.</li>
              <li>Pick a video you own, then use the playback controls to pause or resume it.</li>
            </ol>
          </details>
        </section>
      </main>
      <footer className="wrap site-footer">
        <a className="flex items-center gap-2 font-semibold" href="#top">
          <Image src="/Wallpaper-Turbo/icon.svg" width={28} height={28} alt="" />Wallpaper Turbo
        </a>
        <a href="#guide">Getting started</a>
        <a href={release}>Release notes</a>
        <a href={repo}>GitHub ↗</a>
        <a href={repo + "/issues"}>Report an issue ↗</a>
        <a href="/Wallpaper-Turbo/privacy">Privacy</a><a href="/Wallpaper-Turbo/terms">Terms</a>
      </footer>
    </div>
  );
}
