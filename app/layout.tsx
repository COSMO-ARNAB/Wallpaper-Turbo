import type { Metadata } from "next";
import { Big_Shoulders, Archivo } from "next/font/google";
import "./globals.css";

const displayFont = Big_Shoulders({
  variable: "--font-big-shoulders",
  subsets: ["latin"],
  display: "swap",
  weight: ["700", "800"],
  adjustFontFallback: false,
});

const sansFont = Archivo({
  variable: "--font-archivo",
  subsets: ["latin"],
  display: "swap",
  weight: ["400", "500", "600"],
});



export const metadata: Metadata = {
  metadataBase: new URL("https://cosmo-arnab.github.io/Wallpaper-Turbo"),
  title: {
    default: "Wallpaper Turbo · Lightweight Live Wallpapers for Windows",
    template: "%s | Wallpaper Turbo",
  },
  description:
    "Wallpaper Turbo is free forever and open source. Use videos and GIFs as live wallpapers on Windows 10 and 11.",
  alternates: {
    canonical: 'https://cosmo-arnab.github.io/Wallpaper-Turbo/',
  },
  keywords: [
    "live wallpaper",
    "windows 10",
    "windows 11",
    "desktop wallpaper",
    "gpu accelerated",
    "hardware accelerated",
    "open source",
    "libvlc",
    "animated GIF",
  ],
  authors: [{ name: "Wallpaper Turbo Team" }],
  openGraph: { images: ["https://cosmo-arnab.github.io/Wallpaper-Turbo/wallpaper-turbo-demo.jpg"],
    title: "Wallpaper Turbo · Lightweight Live Wallpapers for Windows",
    description:
      "Free forever and open source. Bring your Windows 10 or 11 desktop to life with videos and GIFs.",
    url: 'https://cosmo-arnab.github.io/Wallpaper-Turbo/',
    siteName: "Wallpaper Turbo",
    locale: "en_US",
    type: "website",
  },
  twitter: { images: ["https://cosmo-arnab.github.io/Wallpaper-Turbo/wallpaper-turbo-demo.jpg"],
    card: "summary_large_image",
    title: "Wallpaper Turbo · Lightweight Live Wallpapers for Windows",
    description:
      "Free forever and open source. Bring your Windows 10 or 11 desktop to life with videos and GIFs.",
  },
  robots: {
    index: true,
    follow: true,
    googleBot: {
      index: true,
      follow: true,
      "max-video-preview": -1,
      "max-image-preview": "large",
      "max-snippet": -1,
    },
  },
  icons: {
    icon: [
      { url: "/Wallpaper-Turbo/favicon.ico?v=folded-w", type: "image/x-icon" },
      { url: "/Wallpaper-Turbo/wallpaper-turbo.svg", type: "image/svg+xml", sizes: "any" },
    ],
    apple: { url: "/Wallpaper-Turbo/wallpaper-turbo-180.png", sizes: "180x180" },
  },
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  return (
    <html lang="en" className={displayFont.variable + " " + sansFont.variable}>
      <body>{children}</body>
    </html>
  );
}
