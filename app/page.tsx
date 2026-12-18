import type { Metadata } from "next";
import { description, preview, site, title } from "./site";
import { CopyDownload } from "./CopyDownload";
import { Features } from "./Features";
import Image from "next/image";
import { DashboardPreview } from "./DashboardPreview";
import { DownloadCount, LatestRelease } from "./LatestRelease";
import { ReportIssue } from "./ReportIssue";


const repo = "https://github.com/COSMO-ARNAB/Wallpaper-Turbo";
const release = repo + "/releases/latest";
const supportEmail = "arnabch05@gmail.com";

const installer = release + "/download/Wallpaper_Turbo_Setup.exe";

export const metadata: Metadata = {
  alternates: { canonical: site },
  openGraph: {
    title, description, url: site, images: [preview],
    siteName: "Wallpaper Turbo", locale: "en_US", type: "website",
  },
  twitter: { card: "summary_large_image", title, description, images: [preview] },
};

const steps = [
  {
    image: "import-wallpaper.webp",
    alt: "Import wallpaper button below the playback controls on the dashboard",
    heading: "Choose a display",
    text: "Open Wallpaper Turbo, select your display and click Import wallpaper.",
  },
  {
    image: "choose-video.webp",
    alt: "Polar Night video selected in the Windows file picker",
    heading: "Pick a video or GIF",
    text: "Select a file on your PC and click Open to add it to your library.",
  },
  {
    image: "apply-wallpaper.webp",
    alt: "Added to your library dialog with the Apply wallpaper button",
    heading: "Apply your wallpaper",
    text: "Click Apply wallpaper to start playback behind your desktop icons.",
  },
];

const application = {
  "@context": "https://schema.org",
  "@type": "SoftwareApplication",
  name: "Wallpaper Turbo",
  "@id": site + "#app",
  logo: new URL("/wallpaper-turbo-192.png", site).href,
  mainEntityOfPage: {
    "@type": "WebPage",
    "@id": site,
    isPartOf: { "@id": new URL("/#website", site).href },
  },
  url: site,
  description,
  image: preview.url,
  screenshot: steps.map(step => site + step.image),
  applicationCategory: "DesktopEnhancementApplication",
  operatingSystem: "Windows 10, Windows 11 (x64)",
  downloadUrl: installer,
  license: repo + "/blob/main/LICENSE",
  offers: { "@type": "Offer", price: 0, priceCurrency: "USD" },
};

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
      <script type="application/ld+json" dangerouslySetInnerHTML={{ __html: JSON.stringify(application).replace(/</g, "\\u003c") }} />
      <a className="sr-only focus:not-sr-only" href="#main-content">Skip to content</a>
      <header>
        <nav className="wrap flex items-center gap-6 py-4" aria-label="Main">
          <a className="mr-auto flex items-center gap-2 font-semibold" href="#top">
            <Image loading="eager" src="/Wallpaper-Turbo/wallpaper-turbo.svg" width={32} height={32} alt="" />Wallpaper Turbo
          </a>
          <a className="hidden min-[390px]:block py-2" href="#features">Features</a>
          <a className="hidden sm:block py-2" href={repo} target="_blank" rel="noopener noreferrer">GitHub ↗</a>
          <a className="inline-flex min-h-[44px] items-center rounded-lg border border-white/30 px-3 py-2" href="#download">Download ↓</a>
        </nav>
      </header>
      <main id="main-content">
        <section id="hero" className="wrap hero">
          <div>
            <p className="label">Free forever · <a href={repo} className="underline underline-offset-4">Open source</a></p>
            <h1>Live <br/>wallpapers <br/>for <span className="text-amber">Windows</span></h1>
            <p className="copy">Wallpaper Turbo is a free, open-source Windows app that turns videos and GIFs into live wallpapers. For Windows 10 and 11 (x64).</p>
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
        <section className="wrap border-b border-engraved py-12" aria-labelledby="guide">
          <p className="label">Getting started</p>
          <h2 id="guide" className="section-title">How to set a live wallpaper</h2>
          <ol className="steps grid gap-8 md:grid-cols-3 md:gap-5">
            {steps.map((step, index) => (
              <li key={step.image}>
                <Image className="w-full rounded-lg" src={"/Wallpaper-Turbo/" + step.image}
                  width={960} height={540} alt={step.alt} />
                <h3 className="mt-4 text-lg font-semibold">
                  <span className="label mr-2">0{index + 1}</span>{step.heading}
                </h3>
                <p className="mt-2 leading-relaxed text-machine-grey">{step.text}</p>
              </li>
            ))}
          </ol>
        </section>
        <section id="download" className="wrap">
          <div>
            <p className="label">Windows 10 &amp; 11 · x64</p>
            <h2 className="section-title">Download Wallpaper Turbo</h2>
            <p className="mb-5 break-words text-machine-grey">Run Wallpaper_Turbo_Setup.exe, follow the installer prompts, then open Wallpaper Turbo from the Start menu.</p>
            <a className="install-secondary" href={installer}>Download installer (x64)</a>
            <p className="mt-4 text-machine-grey">Free forever · <a className="underline underline-offset-4" href={repo + "/blob/main/LICENSE"}>GPL&nbsp;v3 license</a></p>
          </div>
          <div>
            <h3 className="mb-4 text-xl font-semibold">Frequently asked questions</h3>
            <details>
              <summary>Is Wallpaper Turbo available on Android or iOS?</summary>
              <p>No. Wallpaper Turbo runs on Windows 10 and 11 (x64). On a phone, copy the download link and open it on your Windows PC.</p>
            </details>
            <details>
              <summary>Is Wallpaper Turbo free?</summary>
              <p>Yes. Wallpaper Turbo is free and open source. You can use your own files without an account or subscription.</p>
            </details>
            <details>
              <summary>Which files can I use as live wallpapers?</summary>
              <p>Import an MP4, MKV or WebM video, or choose an animated GIF. For a still background, use a JPG or PNG image.</p>
            </details>
            <details>
              <summary>What happens when I play a full-screen game?</summary>
              <p>Wallpaper Turbo pauses playback during full-screen games so the wallpaper engine uses fewer resources while you play.</p>
            </details>
            <details>
              <summary>How do I check my Windows version?</summary>
              <p>Open Settings → System → About. Look for Windows 10 or 11 and an x64-based processor under System type.</p>
            </details>
            <details>
              <summary>Where can I verify the installer?</summary>
              <p>Run <code className="rounded bg-plate px-1.5 py-0.5 font-mono text-xs text-off-white">certutil -hashfile Wallpaper_Turbo_Setup.exe SHA256</code> and compare the digest with <a className="underline" href={release} target="_blank" rel="noopener noreferrer">GitHub Releases</a>.</p>
            </details>
          </div>
        </section>
      </main>
      <footer className="wrap site-footer">
        <a className="flex items-center gap-2 font-semibold" href="#top">
          <Image loading="eager" src="/Wallpaper-Turbo/wallpaper-turbo.svg" width={28} height={28} alt="" />Wallpaper Turbo
        </a>
        <a href="#features">Features</a>
        <a href="#guide">Getting started</a>
        <a href={release} target="_blank" rel="noopener noreferrer">Release notes</a>
        <a href={repo} target="_blank" rel="noopener noreferrer">GitHub ↗</a>
        <ReportIssue issuesUrl={repo + "/issues"} email={supportEmail} />
        <a href="/Wallpaper-Turbo/privacy">Privacy</a><a href="/Wallpaper-Turbo/terms">Terms</a>
      </footer>
    </div>
  );
}
