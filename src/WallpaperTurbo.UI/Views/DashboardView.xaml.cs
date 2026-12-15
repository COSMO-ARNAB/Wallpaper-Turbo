using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.ViewModels;

namespace WallpaperTurbo.UI.Views;

public partial class DashboardView : UserControl
{
    public DashboardView()
    {
        StartupDiagnostics.StartTimer("DashboardView initialization");
        InitializeComponent();
        StartupDiagnostics.StopTimerWithMemory("DashboardView initialization");

        SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 810;
            ControlsColumn.MinWidth = stacked ? 0 : 338;
            ControlsColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(Player, stacked ? 0 : 1);
            Grid.SetRow(Player, stacked ? 1 : 0);
            Player.Margin = stacked ? new Thickness(0, 20, 0, 0) : new Thickness(28, 0, 0, 0);
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private MainViewModel? _mainVm;
    private Window? _parentWindow;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _parentWindow = Window.GetWindow(this);
        if (_parentWindow != null)
        {
            _parentWindow.Activated += OnWindowFocusChanged;
            _parentWindow.Deactivated += OnWindowFocusChanged;
            _parentWindow.StateChanged += OnWindowFocusChanged;

            if (_parentWindow.DataContext is MainViewModel vm)
            {
                _mainVm = vm;
                _mainVm.PropertyChanged += OnMainVmPropertyChanged;
                ApplyPhotonState(vm.IsApplyingWallpaper);
            }
        }

        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_parentWindow != null)
        {
            _parentWindow.Activated -= OnWindowFocusChanged;
            _parentWindow.Deactivated -= OnWindowFocusChanged;
            _parentWindow.StateChanged -= OnWindowFocusChanged;
            _parentWindow = null;
        }

        IsVisibleChanged -= OnIsVisibleChanged;

        if (_mainVm != null)
        {
            _mainVm.PropertyChanged -= OnMainVmPropertyChanged;
        }

        StopPhotons();
        _mainVm = null;
    }

    private void OnWindowFocusChanged(object? sender, EventArgs e) => HandlePreviewGating();
    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => HandlePreviewGating();

    private void HandlePreviewGating()
    {
        var settingsStore = App.GetService<ISettingsStore>();
        bool lowPower = settingsStore?.Load().LowPowerStaticPreview ?? false;
        bool isWindowActive = _parentWindow?.IsActive ?? true;
        bool isMinimized = _parentWindow?.WindowState == WindowState.Minimized;
        bool shouldPause = !IsVisible || !isWindowActive || isMinimized || lowPower;

        if (shouldPause)
        {
            try { _ = App.GetService<IWallpaperPreviewService>()?.StopPreviewAsync(); } catch { }
        }
    }

    private void OnMainVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsApplyingWallpaper))
        {
            ApplyPhotonState(_mainVm?.IsApplyingWallpaper ?? false);
        }
    }

    private void ApplyPhotonState(bool applying)
    {
        if (applying)
        {
            BeginPhotons();
        }
        else
        {
            StopPhotons();
        }
    }

    /// <summary>
    /// Starts the photon stream storyboards. These are begun from code-behind (rather than a
    /// Style DataTrigger) because the storyboards contain a Binding to the button's ActualWidth,
    /// and Storyboards that contain bindings cannot be frozen inside a Style — that throws a
    /// XamlParseException ("Cannot freeze this Storyboard timeline tree") on every render pass.
    /// </summary>
    private void BeginPhotons()
    {
        if (PhotonCanvas == null)
        {
            return;
        }

        PhotonCanvas.Opacity = 1;
        BeginPhoton("Photon1SB");
        BeginPhoton("Photon2SB");
        BeginPhoton("Photon3SB");
        BeginPhoton("Photon4SB");
    }

    private void BeginPhoton(string key)
    {
        if (PhotonCanvas.Resources[key] is Storyboard sb)
        {
            // 'this' resolves the Storyboard.TargetName (Photon1..4) in the view's namescope.
            sb.Begin(this, true);
        }
    }

    private void StopPhotons()
    {
        if (PhotonCanvas == null)
        {
            return;
        }

        foreach (var key in new[] { "Photon1SB", "Photon2SB", "Photon3SB", "Photon4SB" })
        {
            if (PhotonCanvas.Resources[key] is Storyboard sb)
            {
                sb.Stop(this);
            }
        }

        PhotonCanvas.Opacity = 0;
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 3) return;
        if (DataContext is DashboardViewModel vm && vm.CurrentWallpaper is { } wallpaper &&
            vm.TripleClickPlayWallpaperCommand.CanExecute(wallpaper))
            vm.TripleClickPlayWallpaperCommand.Execute(wallpaper);
    }

    private void ExpandPreview(object sender, RoutedEventArgs e)
    {
        ExpandedPreview.Visibility = Visibility.Visible;
        ExpandedPreview.Focus();
    }

    private void ClosePreview(object sender, RoutedEventArgs e)
    {
        ExpandedPreview.Visibility = Visibility.Collapsed;
        ExpandButton.Focus();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ExpandedPreview.IsVisible)
        {
            ClosePreview(this, e);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
