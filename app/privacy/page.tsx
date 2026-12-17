import Image from "next/image";
import type { Metadata } from "next";


export const metadata: Metadata = {
  alternates: { canonical: 'https://cosmo-arnab.github.io/Wallpaper-Turbo/privacy' },
  openGraph: { title: 'Privacy Policy | Wallpaper Turbo', url: 'https://cosmo-arnab.github.io/Wallpaper-Turbo/privacy' },
  twitter: { card: 'summary', title: 'Privacy Policy | Wallpaper Turbo' },
  title: "Privacy Policy",
  description: "Privacy Policy for Wallpaper Turbo. Learn how the app handles your data.",
};

export default function PrivacyPage() {
  return (
    <div className="min-h-screen bg-background text-foreground">
      <header className="border-b border-border">
        <div className="mx-auto flex h-16 max-w-4xl items-center justify-between px-6">
          <a
            href="/Wallpaper-Turbo/"
            className="flex items-center gap-2 font-semibold tracking-tight text-foreground transition-opacity hover:opacity-80"
          >
            <Image loading="eager" src="/Wallpaper-Turbo/wallpaper-turbo.svg" width={32} height={32} alt="" />
            <span>Wallpaper Turbo</span>
          </a>
          <a
            href="/Wallpaper-Turbo/"
            className="py-3 text-sm text-foreground-muted hover:text-foreground"
          >
            ← Home
          </a>
        </div>
      </header>

      <main className="mx-auto max-w-[65ch] px-5 py-10 sm:py-16">
        <div className="break-words">
          <h1 className="font-display text-4xl font-bold uppercase tracking-tight text-off-white sm:text-5xl">
            Privacy Policy
          </h1>
          <p className="mt-3 text-sm text-foreground-muted">
            Effective January 1, 2025 · Updated December 17, 2026
          </p>

          <div className="mt-8 space-y-8 text-base leading-relaxed text-foreground-muted">
            <section className="space-y-2">
              <h2 className="text-xl font-semibold text-foreground">
                1. Zero Data Collection & Zero Telemetry
              </h2>
              <p>
                Wallpaper Turbo is designed as a standalone, offline desktop utility for Windows. We do not collect, store, transmit, or sell any personal information, telemetry, usage statistics, diagnostic reports, or file metadata.
              </p>
            </section>

            <section className="space-y-2">
              <h2 className="text-xl font-semibold text-foreground">
                2. Local File & Wallpaper Processing
              </h2>
              <p>
                Wallpaper Turbo decodes your videos and displays your wallpapers locally on your PC. You can play imported files offline.
              </p>
            </section>

            <section className="space-y-2">
              <h2 className="text-xl font-semibold text-foreground">
                3. Network Activity
              </h2>
              <p>
                The optional app updater checks for new versions through the GitHub Releases API (<code className="rounded-[2px] bg-graphite px-1.5 py-0.5 font-mono text-xs text-off-white">api.github.com</code>) and verifies the installer’s SHA-256 checksum. The website also requests the current version and public download totals from GitHub when you visit the home page.
              </p>
            </section>

            <section className="space-y-2">
              <h2 className="text-xl font-semibold text-foreground">
                4. Open Source Transparency
              </h2>
              <p>
                The complete source code for Wallpaper Turbo is publicly auditable on{" "}
                <a
                  href="https://github.com/COSMO-ARNAB/Wallpaper-Turbo"
                  target="_blank"
                  rel="noopener noreferrer"
                  className="font-medium text-off-white underline underline-offset-2 hover:text-amber"
                >
                  GitHub
                </a>
                . Anyone can inspect and verify our network calls and privacy architecture.
              </p>
            </section>
          </div>
        </div>
      </main>
    </div>
  );
}
