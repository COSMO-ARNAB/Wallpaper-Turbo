using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.Services.Theme;

namespace WallpaperTurbo.UI.Views.Minimal
{
    public partial class MinimalLayoutView : UserControl
    {
        public static readonly DependencyProperty MicaGlowSourceProperty = DependencyProperty.Register(
            nameof(MicaGlowSource), typeof(Brush), typeof(MinimalLayoutView),
            new PropertyMetadata(null, (view, args) =>
                ((MinimalLayoutView)view).SetMicaGlow(args.NewValue as RadialGradientBrush)));

        private const double GlowSettleDistance = 0.002;
        private Point _glowAnchor = MicaWallpaperGlow.DefaultAnchor;
        private Point _glowTarget = MicaWallpaperGlow.DefaultAnchor;
        private bool _isRenderingGlow;
        private TimeSpan? _lastGlowFrame;

        private void ToggleReleaseNotes(object sender, RoutedEventArgs e)
        {
            bool showNotes = FullNotes.Visibility == Visibility.Collapsed;
            FullNotes.Visibility = showNotes ? Visibility.Visible : Visibility.Collapsed;
            SummaryRows.Visibility = showNotes ? Visibility.Collapsed : Visibility.Visible;
            NotesButton.Content = showNotes ? "Back to highlights" : "Full release notes ↗";
            NotesScroll.ScrollToTop();
        }

        public Brush? MicaGlowSource
        {
            get => (Brush?)GetValue(MicaGlowSourceProperty);
            set => SetValue(MicaGlowSourceProperty, value);
        }

        public MinimalLayoutView()
        {
            StartupDiagnostics.StartTimer("MinimalLayoutView initialization");
            InitializeComponent();
            SetBinding(MicaGlowSourceProperty, new Binding("DataContext.Presentation.MicaGlow")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1)
            });
            Loaded += (_, _) => UpdateMicaTarget(IsMouseOver ? Mouse.GetPosition(this) : null);
            Unloaded += (_, _) => StopGlowMotion();
            StartupDiagnostics.StopTimerWithMemory("MinimalLayoutView initialization");
        }

        private void SetMicaGlow(RadialGradientBrush? source)
        {
            if (MicaGlowBorder == null) return;

            bool hasGlow = MicaGlowBorder.Background is RadialGradientBrush;
            if (source == null)
            {
                StopGlowMotion();
                MicaGlowBorder.Background = null;
                return;
            }

            var glow = source.Clone();
            glow.Center = glow.GradientOrigin = _glowAnchor;
            MicaGlowBorder.Background = glow;
            if (!hasGlow && IsLoaded)
            {
                UpdateMicaTarget(IsMouseOver ? Mouse.GetPosition(this) : null);
            }
        }

        private void OnMicaPointerMove(object sender, MouseEventArgs e) => UpdateMicaTarget(e.GetPosition(this));

        private void UpdateMicaTarget(Point? pointer)
        {
            if (MicaGlowBorder.Background is not RadialGradientBrush glow) return;

            _glowTarget = SelectMicaAnchor(pointer, RenderSize, _glowTarget);
            if (!SystemParameters.ClientAreaAnimation)
            {
                StopGlowMotion();
                ApplyGlowAnchor(glow, _glowTarget);
            }
            else if (!_isRenderingGlow && (_glowTarget - _glowAnchor).Length > GlowSettleDistance)
            {
                _isRenderingGlow = true;
                CompositionTarget.Rendering += RenderGlow;
            }
        }

        private void RenderGlow(object? sender, EventArgs args)
        {
            if (MicaGlowBorder.Background is not RadialGradientBrush glow || !IsLoaded)
            {
                StopGlowMotion();
                return;
            }

            var now = ((RenderingEventArgs)args).RenderingTime;
            var elapsed = _lastGlowFrame is TimeSpan previous ? (now - previous).TotalSeconds : 0;
            _lastGlowFrame = now;
            bool settled = (_glowTarget - _glowAnchor).Length <= GlowSettleDistance;
            ApplyGlowAnchor(glow, settled ? _glowTarget : AdvanceMicaAnchor(_glowAnchor, _glowTarget, elapsed));
            if (settled) StopGlowMotion();
        }

        private void ApplyGlowAnchor(RadialGradientBrush glow, Point anchor)
        {
            _glowAnchor = anchor;
            glow.Center = glow.GradientOrigin = anchor;
        }

        private void StopGlowMotion()
        {
            if (!_isRenderingGlow) return;
            CompositionTarget.Rendering -= RenderGlow;
            _isRenderingGlow = false;
            _lastGlowFrame = null;
        }

        internal static Point SelectMicaAnchor(Point? pointer, Size area, Point previous)
        {
            if (pointer is not Point position) return previous;
            if (area.Width <= 0 || area.Height <= 0) return previous;

            double x = Math.Clamp(2 * position.X / area.Width - 1, -1, 1);
            double y = Math.Clamp(2 * position.Y / area.Height - 1, -1, 1);
            const double centerDeadZone = 0.12;
            if (x * x + y * y < centerDeadZone * centerDeadZone) return previous;

            var home = MicaWallpaperGlow.DefaultAnchor;
            return new Point(0.5 + (home.X - 0.5) * x, 0.5 + (home.Y - 0.5) * y);
        }

        internal static Point AdvanceMicaAnchor(Point current, Point target, double elapsedSeconds)
        {
            const double lagSeconds = 0.27;
            const double maximumDistancePerSecond = 0.60;
            double frameSeconds = Math.Clamp(elapsedSeconds, 0, 0.05);
            Vector remaining = target - current;
            double distance = remaining.Length;
            if (distance == 0) return target;

            double easing = 1 - Math.Exp(-frameSeconds / lagSeconds);
            return current + remaining * Math.Min(easing, maximumDistancePerSecond * frameSeconds / distance);
        }
    }
}
