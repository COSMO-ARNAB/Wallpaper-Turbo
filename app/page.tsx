import Image from "next/image";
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
        <nav className="wrap flex items-center gap-6 py-6" aria-label="Main">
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
            <div className="mt-5 flex flex-wrap gap-x-5 gap-y-2 text-sm">
              <LatestRelease href={release} />
              <DownloadCount href={repo + "/releases"} />
              <a className="basis-full" href="#features">Explore features ↓</a>
            </div>
          </div>
          <Image className="preview" src="/Wallpaper-Turbo/sunset.jpg" width={1240} height={780} priority alt="Illustrated sunset over a mountain lake framed by pine trees" />
        </section>
        <section id="features" className="wrap grid gap-10 md:grid-cols-3">
          {[
            ["01", "Choose your wallpaper", "Import MP4, MKV or WebM videos, load a web page or run a DirectX 11 shader."],
            ["02", "Keep your icons handy", "Open shortcuts and work with files as usual. Your wallpaper plays underneath them."],
            ["03", "Control GPU use", "Choose Power Saver, Balanced or High Performance. Check GPU use right on the dashboard."],
          ].map(([number,title,body]) => <article key={number}>
            <span className="label">{number}</span>
            <h2 className="mt-4 text-2xl font-semibold">{title}</h2>
            <p className="mt-3 text-machine-grey leading-relaxed">{body}</p>
          </article>)}
        </section>
        <section id="download" className="wrap text-center">
          <h2 className="text-4xl font-semibold mb-3">Get Wallpaper Turbo</h2>
          <p className="mb-7">Free forever · <a className="text-amber underline underline-offset-4" href={repo + "/blob/main/LICENSE"}>Open source under GPL v3</a></p>
          <Installer />
          <p className="mt-5 text-machine-grey">Find release notes and the installer’s SHA-256 digest on <a className="underline" href={release}>GitHub Releases</a>.</p>
        </section>
      </main>
      <footer className="wrap flex flex-wrap gap-5 py-8 text-sm">
        <a className="mr-auto" href={repo}>GitHub ↗</a>
        <a href="/Wallpaper-Turbo/privacy">Privacy</a><a href="/Wallpaper-Turbo/terms">Terms</a>
      </footer>
    </div>
  );
}
