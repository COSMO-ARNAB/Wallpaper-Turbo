using System;
using System.IO;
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
            thumbnail.DecodePixelWidth = 32;
            thumbnail.DecodePixelHeight = 32;
            thumbnail.CacheOption = BitmapCacheOption.OnLoad;
            thumbnail.EndInit();

            var bitmap = new FormatConvertedBitmap(thumbnail, PixelFormats.Bgra32, null, 0);
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);

            double red = 0, green = 0, blue = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                int low = Math.Min(r, Math.Min(g, b));
                int high = Math.Max(r, Math.Max(g, b));
                double weight = (high - low) * pixels[i + 3];
                red += (r - low) * weight;
                green += (g - low) * weight;
                blue += (b - low) * weight;
            }

            double strongest = Math.Max(red, Math.Max(green, blue));
            Color nearBlack = Color.FromArgb(248, 9, 9, 15);
            byte Channel(double value, byte floor) =>
                strongest == 0 ? floor : (byte)(floor + Math.Round(76 * value / strongest));

            // Keep the dark perimeter and the soft glow toward the lower-right corner.
            var glow = new RadialGradientBrush(
                Color.FromArgb(248, Channel(red, 9), Channel(green, 9), Channel(blue, 15)), nearBlack)
            {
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
}
