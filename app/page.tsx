import { CopyDownload } from "./CopyDownload";
import { Features } from "./Features";
import Image from "next/image";
import { DashboardPreview } from "./DashboardPreview";
import { DownloadCount, LatestRelease } from "./LatestRelease";


const repo = "https://github.com/COSMO-ARNAB/Wallpaper-Turbo";
const release = repo + "/releases/latest";

const installer = release + "/download/Wallpaper_Turbo_Setup.exe";

function Installer() {
  return <a className="install" href={installer}>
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
            <Image loading="eager" src="/Wallpaper-Turbo/wallpaper-turbo.svg" width={32} height={32} alt="" />Wallpaper Turbo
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
            <p className="copy">Turn your own videos and GIFs into live wallpapers for Windows 10 and 11. Playback pauses during full-screen games. No account needed.</p>
            <Installer />
            <CopyDownload url={installer} />
            <div className="stats">
              <LatestRelease href={release} />
              <DownloadCount href={repo + "/releases"} />
            </div>
          </div>
          <DashboardPreview />
        </section>
        <Features />
        <section id="download" className="wrap">
          <div>
            <p className="label">Windows 10 &amp; 11 · x64</p>
            <h2 id="guide" className="section-title">Getting started</h2>
            <Installer />
            <CopyDownload url={installer} />
            <p className="mt-4 text-machine-grey">Free forever · <a className="underline underline-offset-4" href={repo + "/blob/main/LICENSE"}>GPL&nbsp;v3 license</a></p>
          </div>
          <div>
            <ol aria-labelledby="guide" className="steps">
              <li>Run the installer and open Wallpaper Turbo.</li>
              <li>Select your display on the dashboard and choose <strong>Import wallpaper</strong>.</li>
              <li>Pick a local video and choose <strong>Apply</strong> when the import finishes.</li>
            </ol>
            <details>
              <summary>How do I check my Windows version?</summary>
              <p>Open Settings → System → About. Look for Windows 10 or 11 and an x64-based processor under System type.</p>
            </details>
            <details>
              <summary>Where can I verify the installer?</summary>
              <p>Compare the SHA-256 hash of your download with the digest for the same installer on <a className="underline" href={release}>GitHub Releases</a>.</p>
            </details>
          </div>
        </section>
      </main>
      <footer className="wrap site-footer">
        <a className="flex items-center gap-2 font-semibold" href="#top">
          <Image loading="eager" src="/Wallpaper-Turbo/wallpaper-turbo.svg" width={28} height={28} alt="" />Wallpaper Turbo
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
