using System.Windows;
using System.Windows.Controls;

namespace WallpaperTurbo.UI.Views;

public partial class SettingsView : UserControl
{
    public static readonly DependencyProperty UseMinimalAppearanceProperty = DependencyProperty.Register(
        nameof(UseMinimalAppearance), typeof(bool), typeof(SettingsView), new PropertyMetadata(false));

    public bool UseMinimalAppearance
    {
        get => (bool)GetValue(UseMinimalAppearanceProperty);
        set => SetValue(UseMinimalAppearanceProperty, value);
    }

    private const double TwoColumnMinWidth = 820;
    private bool _isTwoColumn;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
    }

    private void OnDisplaysChanged(object? sender, System.EventArgs args) =>
        Dispatcher.InvokeAsync(RefreshMonitorChoices);

    private void MonitorChoicesVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        if (e.NewValue is not true) return;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        RefreshMonitorChoices();
    }

    private async void RefreshMonitorChoices()
    {
        if (IsVisible && DataContext is ViewModels.SettingsViewModel settings)
        {
            try { await settings.LoadMonitorRowsAsync(); }
            catch (System.Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!UseMinimalAppearance) return;

        ClassicHeader.Visibility = ClassicBrand.Visibility = ClassicAdaptersLabel.Visibility = Visibility.Collapsed;
        AdapterPanel.Margin = new Thickness(16, 0, 16, 0);
        AdapterPanel.Padding = new Thickness(0, 10, 0, 12);
        AdapterPanel.CornerRadius = new CornerRadius(0);
        DockPanel.SetDock(AutomaticUpdatesRow, Dock.Bottom);
        UpdateSummary.SetResourceReference(StyleProperty, "MinimalSettingsCard");
        UpdateSummary.Padding = new Thickness(18, 15, 18, 15);
        UpdateSummary.Margin = new Thickness(16, 6, 16, 8);
        UpdateStatus.FontSize = 19;
        UpdateStatus.FontWeight = FontWeights.SemiBold;
        AboutBody.Padding = new Thickness(16, 4, 16, 8);
        AboutBody.BorderThickness = new Thickness(0);
        foreach (FrameworkElement link in AboutLinks.Children)
            link.Margin = new Thickness(0);

        ShowSection();
    }

    private void OnSectionChecked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) ShowSection();
    }

    private void ShowSection()
    {
        if (!UseMinimalAppearance) return;

        AppearanceSection.Visibility = VisibleWhenSelected(AppearanceTab);
        PlaybackSection.Visibility = VisibleWhenSelected(PlaybackTab);
        PerformanceSection.Visibility = VisibleWhenSelected(PerformanceTab);
        UpdatesSection.Visibility = VisibleWhenSelected(UpdatesTab);
        AboutSection.Visibility = VisibleWhenSelected(AboutTab);
        SectionScroll.ScrollToTop();

        static Visibility VisibleWhenSelected(RadioButton tab) =>
            tab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (UseMinimalAppearance)
        {
            double width = e.NewSize.Width;
            SettingsRail.Width = System.Math.Clamp(width * 0.225, 170, 268);
            double available = width - SettingsRail.Width - 56;
            if (available < 700)
                PerformanceModes.ItemsPanel = (ItemsPanelTemplate)Resources["StackedPresets"];
            else
                PerformanceModes.ClearValue(ItemsControl.ItemsPanelProperty);

            bool narrow = available < 480;
            DockPanel.SetDock(CheckUpdates, narrow ? Dock.Bottom : Dock.Right);
            CheckUpdates.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
            AboutContent.ItemWidth = AboutLinks.ItemWidth = System.Math.Clamp(available, 1, 1088);
            AboutBanner.Height = System.Math.Clamp(available * 0.355, 180, 308);
            GpuChoice.Width = System.Math.Clamp(available * 0.33, 122, 290);
            ThemeOptions.Rows = available < 560 ? 2 : 1;
            OpacityControl.Width = System.Math.Clamp(available * 0.55, 96, 490);
            return;
        }

        bool useTwoColumns = e.NewSize.Width >= TwoColumnMinWidth;
        if (useTwoColumns == _isTwoColumn)
        {
            return;
        }

        _isTwoColumn = useTwoColumns;
        ColumnGap.Width = new GridLength(useTwoColumns ? 16 : 0);
        RightColumn.Width = useTwoColumns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(SecondarySections, useTwoColumns ? 2 : 0);
        Grid.SetRow(SecondarySections, useTwoColumns ? 0 : 1);
    }
}
