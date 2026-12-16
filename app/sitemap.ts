import type { MetadataRoute } from "next";

export const dynamic = "force-static";

export default function sitemap(): MetadataRoute.Sitemap {
  return ["", "privacy", "terms"].map(path => ({
    url: "https://cosmo-arnab.github.io/Wallpaper-Turbo/" + path,
  }));
}
