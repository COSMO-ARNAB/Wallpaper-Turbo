using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace WallpaperTurbo.UI.Controls;

public sealed class AboutLinkGlow : Grid
{
    private static readonly DependencyPropertyKey HighlightCenterPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HighlightCenter), typeof(Point), typeof(AboutLinkGlow), new PropertyMetadata(new Point(0.5, 0.5)));

    private static readonly DependencyPropertyKey HaloCenterPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HaloCenter), typeof(Point), typeof(AboutLinkGlow), new PropertyMetadata(new Point(0.12, 0.5)));

    private static readonly DependencyProperty EdgeOpacityProperty = DependencyProperty.Register(
        nameof(EdgeOpacity), typeof(double), typeof(AboutLinkGlow), new PropertyMetadata(0.0));

    private static readonly DependencyProperty HighlightOpacityProperty = DependencyProperty.Register(
        nameof(HighlightOpacity), typeof(double), typeof(AboutLinkGlow), new PropertyMetadata(0.0));

    public Point HighlightCenter => (Point)GetValue(HighlightCenterPropertyKey.DependencyProperty);
    public Point HaloCenter => (Point)GetValue(HaloCenterPropertyKey.DependencyProperty);
    public double EdgeOpacity => (double)GetValue(EdgeOpacityProperty);
    public double HighlightOpacity => (double)GetValue(HighlightOpacityProperty);

    public AboutLinkGlow()
    {
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled)
                FadeOut(animate: false);
        };
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        UpdateHighlight(e);
        if (IsEnabled)
            FadeOpacity(HighlightOpacityProperty, 1, SystemParameters.ClientAreaAnimation);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHighlight(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        FadeOut(SystemParameters.ClientAreaAnimation);
    }

    private void UpdateHighlight(MouseEventArgs e)
    {
        if (!IsEnabled || ActualWidth <= 0)
            return;

        bool animate = SystemParameters.ClientAreaAnimation;
        double position = animate ? Math.Clamp(e.GetPosition(this).X / ActualWidth, 0, 1) : 0.5;
        double edgeProximity = Math.Abs(2 * position - 1);
        SetValue(HighlightCenterPropertyKey, new Point(position, 0.5));
        SetValue(HaloCenterPropertyKey, new Point(position < 0.5 ? 0.12 : 0.88, 0.5));
        FadeOpacity(EdgeOpacityProperty, Math.Pow(edgeProximity, 1.6), animate);
    }

    private void FadeOut(bool animate)
    {
        FadeOpacity(HighlightOpacityProperty, 0, animate);
        FadeOpacity(EdgeOpacityProperty, 0, animate);
    }

    private void FadeOpacity(DependencyProperty property, double target, bool animate)
    {
        if (animate && Math.Abs((double)GetAnimationBaseValue(property) - target) < 0.002)
            return;

        double current = (double)GetValue(property);
        SetValue(property, target);
        if (!animate || Math.Abs(current - target) < 0.002)
        {
            BeginAnimation(property, null);
            return;
        }

        BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }
}
