import type { Metadata } from "next";
import { Big_Shoulders, Archivo } from "next/font/google";
import { description, site, title } from "./site";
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
  metadataBase: new URL(site),
  title: { default: title, template: "%s | Wallpaper Turbo" },
  description,
  authors: [{ name: "Wallpaper Turbo Team" }],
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
