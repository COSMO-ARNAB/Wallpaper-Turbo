import Image from "next/image";

export default function NotFound() {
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
          <a href="/Wallpaper-Turbo/" className="py-3 text-sm text-foreground-muted hover:text-foreground">
            ← Home
          </a>
        </div>
      </header>
      <main className="mx-auto max-w-[65ch] px-5 py-16">
        <p className="label">404 · Not found</p>
        <h1 className="mt-4 font-display text-4xl font-bold uppercase tracking-tight text-off-white sm:text-5xl">
          Page not found
        </h1>
        <p className="mt-4 text-base leading-relaxed text-foreground-muted">
          The page you requested does not exist. Return to the Wallpaper Turbo homepage to download the installer or explore features.
        </p>
        <a className="install mt-6" href="/Wallpaper-Turbo/">
          Back to home
        </a>
      </main>
    </div>
  );
}
