import type { MetadataRoute } from "next";

export const dynamic = "force-static";

export default function manifest(): MetadataRoute.Manifest {
  return {
    name: "Wallpaper Turbo",
    short_name: "WallpaperTurbo",
    description:
      "Lightweight, hardware-accelerated live wallpapers for Windows 10 and Windows 11.",
    start_url: "/Wallpaper-Turbo/",
    scope: "/Wallpaper-Turbo/",
    display: "standalone",
    background_color: "#101214",
    theme_color: "#101214",
    icons: [
      { src: "/Wallpaper-Turbo/wallpaper-turbo-192.png", sizes: "192x192", type: "image/png" },
      { src: "/Wallpaper-Turbo/wallpaper-turbo-512.png", sizes: "512x512", type: "image/png" },
      {
        src: "/Wallpaper-Turbo/wallpaper-turbo.svg",
        sizes: "any",
        type: "image/svg+xml",
      },
    ],
  };
}
