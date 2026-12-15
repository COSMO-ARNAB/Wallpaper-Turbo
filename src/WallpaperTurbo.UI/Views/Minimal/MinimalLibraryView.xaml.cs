using System;
using System.Globalization;
using System.Linq;
using System.Windows.Data;
using WallpaperTurbo.UI.Converters;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.ViewModels;

namespace WallpaperTurbo.UI.Views.Minimal;

public partial class MinimalLibraryView : UserControl
{
    private Window? _parentWindow;
    private FrameworkElement? _previewCard;

    public static readonly DependencyProperty GalleryColumnsProperty = DependencyProperty.Register(
        nameof(GalleryColumns), typeof(int), typeof(MinimalLibraryView), new PropertyMetadata(4));

    public int GalleryColumns
    {
        get => (int)GetValue(GalleryColumnsProperty);
        private set => SetValue(GalleryColumnsProperty, value);
    }

    private void OpenOptions(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    private void ClearFilters(object sender, RoutedEventArgs e)
    {
        if (DataContext is LibraryViewModel library)
        {
            Search.Clear();
            library.SelectedCategory = "All";
        }
    }

    public MinimalLibraryView()
    {
        InitializeComponent();

        SizeChanged += (_, e) =>
        {
            var width = e.NewSize.Width;
            GalleryColumns = System.Math.Clamp((int)(width / 240), 1, 6);
            DockPanel.SetDock(Search, width < 960 ? Dock.Top : Dock.Right);
            Search.Width = width < 960 ? double.NaN : 288;
        };
        Categories.SelectionChanged += (_, _) => GalleryScroll.ScrollToTop();
        // Keep display-title matching local to Minimal, without filtering Techie's view.
        var results = (CollectionViewSource)Resources["LibraryResults"];
        var formatter = (DashboardTitleConverter)Resources["DisplayTitle"];
        results.Filter += (_, e) =>
        {
            var query = Search.Text.Trim();
            if (query.Length == 0 || e.Item is not WallpaperEntry wallpaper) return;
            var display = (string)formatter.Convert(wallpaper.Title, typeof(string), null!, CultureInfo.CurrentCulture);
            bool Matches(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            e.Accepted = Matches(display) || Matches(wallpaper.Title) || Matches(wallpaper.Author)
                || wallpaper.Tags?.Any(Matches) == true;
        };
        Search.TextChanged += (_, _) =>
        {
            results.View?.Refresh();
            GalleryScroll.ScrollToTop();
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _parentWindow = Window.GetWindow(this);
        if (_parentWindow != null)
        {
            _parentWindow.Activated += OnWindowFocusChanged;
            _parentWindow.Deactivated += OnWindowFocusChanged;
            _parentWindow.StateChanged += OnWindowFocusChanged;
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
        StopCardPreview();
    }

    private void OnWindowFocusChanged(object? sender, System.EventArgs e) => HandlePreviewGating();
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
            StopCardPreview();
        }
    }

    private async void OnCardPreviewEntered(object sender, MouseEventArgs e)
    {
        if (_parentWindow?.IsActive != true || sender is not FrameworkElement { DataContext: WallpaperEntry entry } card)
            return;

        StopCardPreview();
        _previewCard = card;
        var service = App.GetService<IWallpaperPreviewService>();
        if (service != null)
            await service.StartPreviewAsync(entry);
    }

    private void OnCardPreviewMoved(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _previewCard))
            App.GetService<IWallpaperPreviewService>()?.ResetTimer();
    }

    private void OnCardPreviewEnded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _previewCard))
            StopCardPreview();
    }

    private void StopCardPreview()
    {
        if (_previewCard == null) return;

        _previewCard = null;
        _ = App.GetService<IWallpaperPreviewService>()?.StopPreviewAsync();
    }

    private void OnCardMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 3)
        {
            if (sender is FrameworkElement element && element.DataContext is WallpaperEntry wp)
            {
                if (DataContext is LibraryViewModel vm)
                {
                    if (vm.TripleClickPlayWallpaperCommand.CanExecute(wp))
                    {
                        e.Handled = true;
                        vm.TripleClickPlayWallpaperCommand.Execute(wp);
                    }
                }
            }
        }
    }
}
