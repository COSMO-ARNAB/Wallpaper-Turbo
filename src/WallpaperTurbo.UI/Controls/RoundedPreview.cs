using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WallpaperTurbo.UI.Controls;

// WPF Border rounds its own paint, but does not clip its children to the corners.
public sealed class RoundedPreview : Decorator
{
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Clip = new RectangleGeometry(new Rect(RenderSize), 9, 9);
    }
}
