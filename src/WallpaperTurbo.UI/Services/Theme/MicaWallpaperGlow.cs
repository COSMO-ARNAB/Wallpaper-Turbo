using System;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WallpaperTurbo.UI.Services.Theme;

internal static class MicaWallpaperGlow
{
    internal static readonly Point DefaultAnchor = new(0.89, 0.87);

    internal static RadialGradientBrush? TryCreate(string path)
    {
        if (!File.Exists(path)) return null;

        try
        {
            var thumbnail = new BitmapImage();
            thumbnail.BeginInit();
            thumbnail.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            thumbnail.DecodePixelWidth = 96;
            thumbnail.DecodePixelHeight = 54;
            thumbnail.CacheOption = BitmapCacheOption.OnLoad;
            thumbnail.EndInit();

            var bitmap = new FormatConvertedBitmap(thumbnail, PixelFormats.Bgra32, null, 0);
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);

            var (accent, ambient, edge) = ExtractPalette(pixels);
            var glow = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(accent, 0),
                    new GradientStop(ambient, 0.56),
                    new GradientStop(edge, 1)
                },
                Center = DefaultAnchor,
                GradientOrigin = DefaultAnchor,
                RadiusX = 0.96,
                RadiusY = 1.05
            };
            glow.Freeze();
            return glow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private const int HueCount = 24;

    private struct HueSample
    {
        public float Weight;
        public Vector3 ColorSum;
    }

    private static (Color Accent, Color Ambient, Color Edge) ExtractPalette(byte[] pixels)
    {
        var hues = new HueSample[HueCount];
        var muted = Vector3.Zero;
        float mutedWeight = 0, visible = 0, luma = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            float alpha = pixels[i + 3] / 255f;
            if (alpha == 0) continue;

            var rgb = new Vector3(pixels[i + 2], pixels[i + 1], pixels[i]);
            float low = Math.Min(rgb.X, Math.Min(rgb.Y, rgb.Z));
            float high = Math.Max(rgb.X, Math.Max(rgb.Y, rgb.Z));
            float chroma = high - low;
            visible += alpha;
            luma += alpha * (0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z);

            // Retain a little of the surrounding sky, stone or shadow in the falloff.
            if (chroma < 40)
            {
                muted += rgb * alpha;
                mutedWeight += alpha;
            }
            if (chroma < 10) continue;

            // Favor colorful details over broad grey casts. Cap each pixel's vote
            // so a few bright specks cannot overpower the rest of the scene.
            float saturation = chroma / high;
            float weight = alpha * Math.Min(10000, chroma * chroma * saturation * MathF.Sqrt(saturation));
            var tint = rgb - new Vector3(low);
            int bin = HueIndex(rgb, high, chroma);
            Vote(bin, weight, tint);
            Vote((bin + HueCount - 1) % HueCount, weight * 0.7f, tint);
            Vote((bin + 1) % HueCount, weight * 0.7f, tint);
        }

        void Vote(int index, float weight, Vector3 tint)
        {
            hues[index].Weight += weight;
            hues[index].ColorSum += tint * weight;
        }

        // Only combine neighboring hues, including reds on either side of zero.
        HueSample best = default;
        foreach (var hue in hues)
            if (hue.Weight > best.Weight) best = hue;

        if (visible == 0) return default;

        // Compress scene brightness to keep text legible, including on white images.
        var neutral = new Vector3(12 + 2 * MathF.Sqrt(luma / visible));
        var highlight = Vector3.Zero;
        float confidence = 0;
        if (best.Weight > 0)
        {
            var tint = best.ColorSum / best.Weight;
            float peak = Math.Max(tint.X, Math.Max(tint.Y, tint.Z));
            // Fade toward graphite for pastels, compression noise and sparse outliers.
            confidence = Math.Clamp((peak - 10) / 50, 0, 1) * Math.Min(1, best.Weight / (visible * 35));
            highlight = tint * (82 / peak);
        }

        var surroundings = highlight * (confidence * 0.44f);
        if (mutedWeight > 0)
        {
            var average = muted / mutedWeight;
            var cast = average - new Vector3(Math.Min(average.X, Math.Min(average.Y, average.Z)));
            surroundings = Vector3.Lerp(surroundings, cast * 0.65f, mutedWeight / visible);
        }
        var edge = neutral * 0.30f + surroundings * 0.12f;
        var accent = Vector3.Lerp(neutral, edge + highlight, confidence);
        var ambient = Vector3.Lerp(neutral * 0.72f, neutral * 0.34f, confidence * (1 - mutedWeight / visible)) + surroundings;
        return (ToColor(accent), ToColor(ambient), ToColor(edge));
    }

    private static int HueIndex(Vector3 rgb, float high, float chroma)
    {
        float sector = high == rgb.X ? (rgb.Y - rgb.Z) / chroma :
                       high == rgb.Y ? 2 + (rgb.Z - rgb.X) / chroma :
                                       4 + (rgb.X - rgb.Y) / chroma;
        return ((int)MathF.Round(sector * (HueCount / 6f)) + HueCount) % HueCount;
    }

    private static Color ToColor(Vector3 rgb) =>
        Color.FromArgb(248, (byte)MathF.Round(rgb.X), (byte)MathF.Round(rgb.Y), (byte)MathF.Round(rgb.Z));
}
