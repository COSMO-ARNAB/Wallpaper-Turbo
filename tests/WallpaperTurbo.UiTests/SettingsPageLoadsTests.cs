using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CommunityToolkit.Mvvm.Input;
using System.Windows.Threading;
using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.ViewModels;
using WallpaperTurbo.UI.Views;
using WallpaperTurbo.UI.Views.Minimal;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace WallpaperTurbo.UiTests;

/// <summary>
/// XAML load/apply tests that require a real WPF Application, because StaticResource
/// lookups inside ControlTemplates resolve against Application.Resources (never the
/// element chain). These live in their own test project: a created Application poisons
/// AppDomain-shared tests (Application.Current performs a cross-thread VerifyAccess).
/// A single dedicated STA thread hosts the Application and all control work, mirroring
/// the app's single UI thread.
/// </summary>
public class SettingsPageLoadsTests
{
    private static readonly Dispatcher UiDispatcher = CreateUiThread();
    private static Application? _app;

    private static Dispatcher CreateUiThread()
    {
        Exception? failure = null;
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        while (dispatcher == null && failure == null)
        {
            Thread.Sleep(10);
        }
        if (failure != null)
        {
            throw new InvalidOperationException("Failed to start UI thread.", failure);
        }
        return dispatcher!;
    }

    private static void RunOnUiThread(Action action) => UiDispatcher.Invoke(action);

    private static ResourceDictionary LoadDictionary(string relativePath)
    {
        var uri = new Uri($"/WallpaperTurbo.UI;component/{relativePath}", UriKind.Relative);
        return (ResourceDictionary)Application.LoadComponent(uri);
    }

    /// <summary>
    /// Mirrors App.xaml: WPF-UI theme/control dictionaries first, then the central
    /// theme dictionaries, all merged into Application.Resources. Created once per
    /// test class on the dedicated UI thread (an AppDomain allows a single
    /// Application instance).
    /// </summary>
    private static Application GetApp()
    {
        if (_app == null)
        {
            RunOnUiThread(() =>
            {
                if (_app != null)
                {
                    return;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var resources = new ResourceDictionary();
                resources.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
                resources.MergedDictionaries.Add(new ControlsDictionary());
                resources.MergedDictionaries.Add(LoadDictionary("Theme/NeonTechStyle.xaml"));
                resources.MergedDictionaries.Add(LoadDictionary("Theme/TechieStyles.xaml"));
                resources["BoolToVisConverter"] = new BooleanToVisibilityConverter();
                app.Resources = resources;
                _app = app;
            });
        }
        return _app!;
    }

    private sealed class LibraryPreviewState
    {
        public string SearchText { get; set; } = "";
        public string SelectedCategory { get; set; } = "All";
        public WallpaperEntry[] FilteredWallpapers { get; init; } = [];
        public required ICommand PlayWallpaperCommand { get; init; }
    }

    [Fact]
    public void Notifications_UseNeutralColorsInBothLayouts()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            foreach (UserControl layout in new UserControl[] { new TechieLayoutView(), new MinimalLayoutView() })
            {
                var banner = Assert.IsType<Border>(layout.FindName("UpdateBanner"));
                Assert.Null(banner.Effect);
                var icon = Assert.IsType<Wpf.Ui.Controls.SymbolIcon>(layout.FindName("UpdateIcon"));
                Assert.Equal("#FFEFF6FF", icon.Foreground.ToString());
                var dialog = Assert.IsType<WallpaperTurbo.UI.Controls.AppDialog>(layout.FindName("ActionDialog"));
                var progress = Assert.IsType<ProgressBar>(dialog.FindName("ImportProgress"));
                Assert.Equal("#FFEFF6FF", progress.Foreground.ToString());
                layout.DataContext = new { IsDialogVisible = true, IsImporting = true, ImportProgressPercent = 50d };
                dialog.Measure(new Size(436, 400));
                dialog.Arrange(new Rect(0, 0, 436, 400));
                dialog.UpdateLayout();
                UiDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal(Visibility.Visible, progress.Visibility);
                Assert.Equal(50, progress.Value);
                var indicator = Assert.IsType<Border>(progress.Template.FindName("PART_Indicator", progress));
                Assert.True(progress.ActualWidth > 0);
                Assert.Equal(progress.ActualWidth / 2, indicator.ActualWidth, 1);
                if (layout is TechieLayoutView)
                {
                    var download = Assert.IsType<ProgressBar>(layout.FindName("DownloadProgress"));
                    Assert.Equal(progress.Foreground.ToString(), download.Foreground.ToString());
                }
            }
        });
    }

    [Fact]
    public void FirstRunAndDialogs_ExposeOnlyRelevantActions()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var first = new WallpaperTurbo.UI.Controls.FirstWallpaper();
            var choose = Assert.IsType<Button>(first.FindName("ChooseFiles"));
            Assert.Equal("DataContext.ImportWallpaperCommand", choose.GetBindingExpression(Button.CommandProperty)!.ParentBinding.Path.Path);
            var dialog = new WallpaperTurbo.UI.Controls.AppDialog();
            var confirm = Assert.IsType<Button>(dialog.FindName("ConfirmAction"));
            // Let nested style triggers finish after the initial DataBind queue drains.
            dialog.DataContext = new { IsImporting = true };
            UiDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Collapsed, confirm.Visibility);
            dialog.DataContext = new { IsImporting = false, IsDialogCancelVisible = false, IsDialogApplyVisible = true, DialogTitle = "Added to your library", DialogMessage = "Use “Moonlight” as your desktop wallpaper?" };
            UiDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Collapsed, confirm.Visibility);
            dialog.DataContext = new { IsDeleteDialog = true, DialogActionText = "Delete" };
            UiDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, confirm.Visibility);
            Assert.Equal("Delete", confirm.Content);
            dialog.DataContext = new { DialogActionText = "Install update" };
            UiDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal("Install update", confirm.Content);
        });
    }

    [Fact]
    public void MidnightOcean_ShowsEveryNoteAndReturnsToHighlights()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var popup = Assert.IsType<Grid>(layout.FindName("WhatsNewOverlay"));
            Assert.True(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(popup));
            var notes = System.Linq.Enumerable.Range(1, 40).Select(i => $"Change {i}").ToArray();
            popup.DataContext = new { IsWhatsNewVisible = true, WhatsNewVersion = "2.1.0", ReleaseNotes = notes };
            var button = Assert.IsType<Button>(layout.FindName("NotesButton"));
            var closeButton = Assert.IsType<Button>(layout.FindName("WhatsNewCloseButton"));
            var gotItButton = Assert.IsType<Button>(layout.FindName("WhatsNewGotItButton"));
            Assert.Equal("Close", System.Windows.Automation.AutomationProperties.GetName(closeButton));
            Assert.Equal("Got it", gotItButton.Content);
            var list = Assert.IsType<ItemsControl>(layout.FindName("FullNotes"));
            var scroll = Assert.IsType<ScrollViewer>(layout.FindName("NotesScroll"));
            Assert.Equal(Visibility.Collapsed, list.Visibility);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            popup.Measure(new Size(700, 520));
            popup.Arrange(new Rect(0, 0, 700, 520));
            Assert.DoesNotContain(VisualDescendants(popup).OfType<TextBlock>(),
                text => text.Foreground?.ToString() == "#FFA6F8FC");
            popup.UpdateLayout();
            Assert.Equal(Visibility.Visible, list.Visibility);
            Assert.Equal(notes.Length, list.Items.Count);
            Assert.True(scroll.ScrollableHeight > 0);
            scroll.ScrollToBottom();
            popup.UpdateLayout();
            Assert.Equal(scroll.ScrollableHeight, scroll.VerticalOffset);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, list.Visibility);
            Assert.Equal("Full release notes ↗", button.Content);
        });
    }

    [Fact]
    public void MinimalLibrary_ReflowsAndKeepsFilterAndWallpaperActionsBound()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(LibraryViewModel))]);
            var library = Assert.IsType<MinimalLibraryView>(template.LoadContent());
            var entry = new WallpaperEntry { Title = "blue-sea.3840x2160" };
            string selected = "4K";
            var state = new LibraryPreviewState
            {
                SelectedCategory = selected,
                FilteredWallpapers = new[] { entry },
                PlayWallpaperCommand = new RelayCommand<WallpaperEntry>(item => selected = item!.Title)
            };
            library.DataContext = state;
            var filters = Assert.IsType<ListBox>(library.FindName("Categories"));
            foreach (int width in new[] { 1180, 680, 1180 })
            {
                library.Measure(new Size(width, 700));
                library.Arrange(new Rect(0, 0, width, 700));
                library.UpdateLayout();
                var grid = VisualDescendants(library).OfType<System.Windows.Controls.Primitives.UniformGrid>().Single();
                Assert.Equal(width == 680 ? 2 : 4, grid.Columns);
            }
            Assert.Equal("4K", filters.SelectedValue);
            filters.SelectedValue = "Nature";
            Assert.Equal("Nature", state.SelectedCategory);
            var search = Assert.IsAssignableFrom<TextBox>(library.FindName("Search"));
            search.Text = "blue";
            var gallery = Assert.IsType<ItemsControl>(library.FindName("Gallery"));
            search.Text = "no match";
            Assert.Empty(gallery.Items.Cast<object>());
            search.Text = "Blue Sea";
            Assert.Single(gallery.Items.Cast<object>());
            library.UpdateLayout();
            var preview = new DrawingImage(new GeometryDrawing(Brushes.Orange, null, new RectangleGeometry(new Rect(0, 0, 320, 180))));
            entry.PreviewSource = preview;
            entry.IsPreviewActive = true;
            library.UpdateLayout();
            var previewBorder = VisualDescendants(library).OfType<Border>()
                .Single(border => border.Background is ImageBrush brush && ReferenceEquals(brush.ImageSource, preview));
            Assert.Equal(Visibility.Visible, previewBorder.Visibility);
            Assert.False(previewBorder.IsHitTestVisible);
            entry.IsPreviewActive = false;
            Assert.Equal(Visibility.Collapsed, previewBorder.Visibility);
            var swap = VisualDescendants(library).OfType<Button>().Single(b => b.Name == "Swap");
            Assert.Same(entry, swap.CommandParameter);
            Assert.All(VisualDescendants(gallery).OfType<FrameworkElement>(), element => Assert.Null(element.ToolTip));
            swap.Command.Execute(swap.CommandParameter);
            Assert.Equal(entry.Title, selected);
        });
    }

    [Fact]
    public void MinimalDashboard_ReflowsAndExpandsPreview()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(DashboardViewModel))]);
            var dashboard = Assert.IsType<DashboardView>(template.LoadContent());
            var player = Assert.IsType<StackPanel>(dashboard.FindName("Player"));
            foreach (int width in new[] { 1100, 640, 1100 })
            {
                dashboard.Measure(new Size(width, 760));
                dashboard.Arrange(new Rect(0, 0, width, 760));
                dashboard.UpdateLayout();
                Assert.Equal(width == 640 ? 1 : 0, Grid.GetRow(player));
            }
            var expand = Assert.IsType<Button>(dashboard.FindName("ExpandButton"));
            Assert.Null(expand.ToolTip);
            Assert.Equal("Expand preview", AutomationProperties.GetName(expand));
            var preview = Assert.IsType<Button>(dashboard.FindName("ExpandedPreview"));
            expand.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, preview.Visibility);
            preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, preview.Visibility);
        });
    }

    [Fact]
    public void SettingsView_LoadsWithoutXamlParseException()
    {
        RunOnUiThread(() =>
        {
            GetApp();

            var settingsView = new SettingsView();
            var window = new Window { Content = settingsView };

            // Materializing the view is where the invalid `FallbackValue={Binding}`
            // used to throw "A 'Binding' cannot be set on the 'FallbackValue' property",
            // preventing the Settings page (Theme / Performance Mode / GPU Preference
            // combo boxes) from ever rendering and flooding startup-diagnostics.log.
            settingsView.ApplyTemplate();
            settingsView.Measure(new Size(1240, 780));
            settingsView.UpdateLayout();
            window.UpdateLayout();
        });
    }

    [Fact]
    public void SettingsView_ReflowsControlsWhenResized()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var view = new SettingsView();

            void ArrangeAt(double width)
            {
                var size = new Size(width, 900);
                view.Measure(size);
                view.Arrange(new Rect(size));
                view.UpdateLayout();
            }

            ArrangeAt(1040);
            var theme = FindComboBox(view, "System");
            var performance = FindComboBox(view, "Balanced");

            Point Position(FrameworkElement control) => control.TranslatePoint(new Point(), view);

            Assert.True(Position(performance).X > Position(theme).X);

            ArrangeAt(520);
            Assert.InRange(Math.Abs(Position(theme).X - Position(performance).X), 0, 1);
            Assert.True(Position(performance).Y > Position(theme).Y);
            Assert.True(Position(performance).X + performance.ActualWidth <= view.ActualWidth);

            ArrangeAt(1040);
            Assert.True(Position(performance).X > Position(theme).X);
        });
    }

    [Fact]
    public void MinimalSettings_FollowsTheWindowBackdropAndKeepsTechieSeparate()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))]);
            var settingsView = Assert.IsType<SettingsView>(template.LoadContent());
            Assert.True(settingsView.UseMinimalAppearance);
            settingsView.DataContext = new
            {
                DetectedGpus = new[] { new { Name = "Test adapter", FormattedDriverInfo = "Driver 32.0" } }
            };

            var presentation = new PreviewPresentation();

            var window = new Window
            {
                DataContext = new { Presentation = presentation },
                Content = settingsView,
                Width = 1100,
                Height = 760,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            window.Show();

            try
            {
                foreach (string page in new[] { "Appearance", "Playback", "Performance", "Updates", "About", "Appearance" })
                {
                    Assert.IsType<RadioButton>(settingsView.FindName(page + "Tab")).IsChecked = true;
                    window.UpdateLayout();
                    var visible = Assert.Single(VisualDescendants(settingsView).OfType<GroupBox>().Where(group => group.IsVisible));
                    Assert.Equal(page, visible.Header);
                    var frame = Assert.IsType<Border>(visible.Template.FindName("SectionSurface", visible));
                    Assert.Null(frame.Background);
                    Assert.Equal(new Thickness(0), frame.BorderThickness);
                }

                var appearance = Assert.IsType<GroupBox>(settingsView.FindName("AppearanceSection"));
                var openSurface = Assert.IsType<Border>(appearance.Template.FindName("SectionSurface", appearance));
                Assert.Null(openSurface.Background);
                Assert.Equal(new Thickness(0), openSurface.BorderThickness);
                var previews = Assert.IsType<ListBox>(settingsView.FindName("LayoutChoices"));
                Assert.True(previews.ActualHeight > 175);
                foreach (var option in previews.Items.Cast<ListBoxItem>())
                {
                    previews.SelectedItem = option;
                    window.UpdateLayout();
                    var previewSample = Assert.Single(VisualDescendants(option).OfType<Viewbox>());
                    Assert.Equal(Stretch.Uniform, previewSample.Stretch);
                    Assert.True(previewSample.ActualWidth > 0 && previewSample.ActualHeight > 0);
                    Assert.DoesNotContain(
                        VisualDescendants(option).OfType<Image>(),
                        img => img.Source?.ToString().Contains("/LayoutPreviews/", StringComparison.OrdinalIgnoreCase) == true);
                    var check = Assert.IsType<Border>(option.Template.FindName("Check", option));
                    Assert.True(check.IsVisible);
                    Assert.Equal(option.Tag, previews.SelectedValue);
                }

                Assert.IsType<RadioButton>(settingsView.FindName("PlaybackTab")).IsChecked = true;
                window.UpdateLayout();
                var playback = Assert.IsType<GroupBox>(settingsView.FindName("PlaybackSection"));
                var playbackSurface = Assert.IsType<Border>(playback.Template.FindName("SectionSurface", playback));
                Assert.Null(playbackSurface.Background);
                Assert.Equal(new Thickness(0), playbackSurface.BorderThickness);
                var visibleSwitches = VisualDescendants(playback).OfType<Wpf.Ui.Controls.ToggleSwitch>().Where(t => t.IsVisible).ToArray();
                Assert.Equal(5, visibleSwitches.Length);
                Assert.All(visibleSwitches, toggle => Assert.Equal(56, toggle.ActualWidth));

                Assert.IsType<RadioButton>(settingsView.FindName("PerformanceTab")).IsChecked = true;
                window.UpdateLayout();
                var modes = Assert.IsType<ListBox>(settingsView.FindName("PerformanceModes"));
                Assert.All(modes.Items.Cast<ListBoxItem>(), mode =>
                {
                    Assert.Null(mode.ToolTip);
                    Assert.NotEmpty(AutomationProperties.GetHelpText(mode));
                });
                Assert.InRange(modes.ActualHeight, 45, 68);
                window.Width = 760;
                window.UpdateLayout();
                Assert.True(modes.ActualHeight >= 150);
                window.Width = 1100;
                window.UpdateLayout();
                Assert.InRange(modes.ActualHeight, 45, 68);
                var adapters = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(settingsView.FindName("ShowAdapters"));
                Assert.True(adapters.IsChecked);
                var adapterName = VisualDescendants(settingsView).OfType<TextBlock>()
                    .Single(label => label.Text == "Test adapter");
                Assert.Null(adapterName.ToolTip);

                Assert.IsType<RadioButton>(settingsView.FindName("UpdatesTab")).IsChecked = true;
                window.UpdateLayout();
                var surface = Assert.IsType<Border>(settingsView.FindName("UpdateSummary"));

                Assert.IsType<LinearGradientBrush>(surface.Background);

                Assert.IsType<RadioButton>(settingsView.FindName("AboutTab")).IsChecked = true;
                window.UpdateLayout();
                var documentation = FindButton(settingsView, "Documentation");
                var glassFinish = Assert.IsType<Border>(documentation.Template.FindName("GlassFinish", documentation));
                Assert.Equal(Visibility.Visible, glassFinish.Visibility);

                presentation.BackdropMode = WindowBackdropMode.Tabbed;
                var mica = Assert.IsType<SolidColorBrush>(surface.Background);
                Assert.InRange(mica.Color.A, 1, 254);
                Assert.Equal(Visibility.Collapsed, glassFinish.Visibility);

                presentation.BackdropMode = WindowBackdropMode.None;
                var solid = Assert.IsType<SolidColorBrush>(surface.Background);
                Assert.Equal(byte.MaxValue, solid.Color.A);

                presentation.IsWallpaperVisible = false;
                presentation.BackdropMode = WindowBackdropMode.Transient;
                Assert.Equal(Visibility.Collapsed, glassFinish.Visibility);

                var techie = new SettingsView();
                window.Content = techie;
                window.UpdateLayout();
                var techieSection = VisualDescendants(techie).OfType<GroupBox>().First();
                var techieSurface = Assert.IsType<Border>(techieSection.Template.FindName("SectionSurface", techieSection));
                var originalBackground = techieSurface.Background;
                var techieUpdate = FindButton(techie, "Check for updates");
                Assert.Null(techieUpdate.Template.FindName("ButtonSurface", techieUpdate));
                presentation.IsWallpaperVisible = true;
                presentation.BackdropMode = WindowBackdropMode.Tabbed;
                Assert.Same(originalBackground, techieSurface.Background);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimalSettings_AboutUsesFullWidthRowsAndOpensTheThreeLinks()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))]);
            var settings = Assert.IsType<SettingsView>(template.LoadContent());
            var opened = new List<string?>();
            settings.DataContext = new { OpenUrlCommand = new RelayCommand<string>(opened.Add) };
            var window = new Window
            {
                Content = settings, Width = 520, Height = 760, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            window.Show();
            try
            {
                Assert.IsType<RadioButton>(settings.FindName("AboutTab")).IsChecked = true;
                window.UpdateLayout();
                var banner = Assert.IsType<Border>(settings.FindName("AboutBanner"));
                Assert.True(banner.IsVisible);
                var about = VisualDescendants(settings).OfType<GroupBox>().Single(group => Equals(group.Header, "About"));
                var links = VisualDescendants(about).OfType<Wpf.Ui.Controls.Button>().ToArray();
                Assert.Equal(new[] { "GitHub", "Documentation", "LinkedIn" }, links.Select(link => link.Content));
                foreach (var link in links)
                {
                    Assert.InRange(link.ActualHeight, 50, 60);
                    Assert.InRange(Math.Abs(link.ActualWidth - banner.ActualWidth), 0, 1);
                    var halo = Assert.IsType<Border>(link.Template.FindName("AboutLinkHalo", link));
                    Assert.Equal(link.CornerRadius, halo.CornerRadius);
                    Assert.Equal(link.RenderSize, halo.RenderSize);
                    var highlight = Assert.IsType<Grid>(link.Template.FindName("AboutLinkHighlight", link));
                    Assert.Equal(0, highlight.Opacity);
                    Assert.Collection(highlight.Children.Cast<Border>(),
                        heat => Assert.IsType<RadialGradientBrush>(heat.Background),
                        haze => Assert.IsType<RadialGradientBrush>(haze.Background));
                    Assert.NotNull(link.FocusVisualStyle);
                    Assert.Null(link.Template.FindName("AboutLinkFocus", link));
                    InvokeButton(link);
                }

                Assert.Equal(new[]
                {
                    "https://github.com/COSMO-ARNAB/Wallpaper-Turbo",
                    "https://github.com/COSMO-ARNAB/Wallpaper-Turbo/wiki",
                    "https://www.linkedin.com/in/arnab-chatterjee-cosmo-arnab"
                }, opened);

                var documentation = links[1];
                var glow = Assert.IsType<WallpaperTurbo.UI.Controls.AboutLinkGlow>(
                    documentation.Template.FindName("AboutLinkBody", documentation));
                var face = Assert.IsType<Grid>(documentation.Template.FindName("AboutLinkHighlight", documentation));
                var heat = Assert.IsType<RadialGradientBrush>(((Border)face.Children[0]).Background);

                void RaisePointerEvent(RoutedEvent pointerEvent, double expectedOpacity)
                {
                    glow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = pointerEvent });
                    var frame = new DispatcherFrame();
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    var settledTicks = 0;
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                    timer.Tick += (_, _) =>
                    {
                        settledTicks = face.Opacity == expectedOpacity ? settledTicks + 1 : 0;
                        if (settledTicks < 3 && elapsed.Elapsed < TimeSpan.FromSeconds(2))
                            return;

                        timer.Stop();
                        frame.Continue = false;
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                }

                RaisePointerEvent(Mouse.MouseEnterEvent, 1);
                Assert.Equal(1, glow.HighlightOpacity);
                Assert.Equal(1, face.Opacity);
                Assert.Equal(glow.HighlightCenter, heat.Center);
                RaisePointerEvent(Mouse.MouseLeaveEvent, 0);
                Assert.Equal(0, face.Opacity);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimalSettings_SwitchMovesAndChangesIndicatorsWhenToggled()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))]);
            var settings = Assert.IsType<SettingsView>(template.LoadContent());
            var state = new PreviewSwitchSettings();
            settings.DataContext = state;
            var window = new Window
            {
                Content = settings, Width = 520, Height = 760, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            window.Show();
            try
            {
                var switches = VisualDescendants(settings).OfType<Wpf.Ui.Controls.ToggleSwitch>().ToArray();
                Assert.Equal(9, switches.Length);
                var startup = switches.Single(toggle => AutomationProperties.GetName(toggle) == "Start with Windows");
                Assert.False(startup.IsVisible);
                Assert.IsType<RadioButton>(settings.FindName("PlaybackTab")).IsChecked = true;
                window.UpdateLayout();
                Assert.True(startup.IsVisible);
                UiDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                var pause = switches.Single(toggle => toggle.GetBindingExpression(
                    System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == "PauseOnFullscreen");
                Assert.True(pause.IsChecked);
                var pauseThumb = Assert.IsType<Border>(pause.Template.FindName("SwitchThumbBody", pause));
                Assert.Equal(30d, Assert.IsType<TranslateTransform>(pauseThumb.RenderTransform).X);
                Assert.Equal("DataContext.Dashboard.StartWithWindows",
                    startup.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path);
                Assert.All(switches, toggle => Assert.NotNull(toggle.Template.FindName("SwitchThumbBody", toggle)));
                var audio = switches.Single(toggle => AutomationProperties.GetName(toggle) == "Mute wallpaper audio");
                Assert.True(audio.Focusable);
                Assert.NotNull(audio.FocusVisualStyle);

                var body = Assert.IsType<Grid>(audio.Template.FindName("SwitchBody", audio));
                var thumb = Assert.IsType<Border>(audio.Template.FindName("SwitchThumbBody", audio));
                var track = Assert.IsType<Border>(audio.Template.FindName("SwitchTrack", audio));
                var hardware = switches.Single(toggle => AutomationProperties.GetName(toggle) == "Hardware decoding");
                Assert.NotNull(hardware.Template.FindName("SwitchTrack", hardware));
                Assert.All(switches, toggle => Assert.NotNull(toggle.Template.FindName("SwitchTrack", toggle)));
                var peer = UIElementAutomationPeer.CreatePeerForElement(audio);
                var toggleProvider = Assert.IsAssignableFrom<IToggleProvider>(peer?.GetPattern(PatternInterface.Toggle));

                // Exercise the system's no-animation path regardless of the desktop setting.
                Assert.IsType<bool>(body.Tag);
                body.Tag = false;
                Assert.Equal(ToggleState.Off, toggleProvider.ToggleState);
                var movement = Assert.IsType<TranslateTransform>(thumb.RenderTransform);
                var offPosition = movement.X;
                var offTrack = track.Background;
                var offThumb = thumb.Background;

                toggleProvider.Toggle();
                UiDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.True(state.MuteWallpaperAudio);
                Assert.Equal(ToggleState.On, toggleProvider.ToggleState);
                Assert.True(movement.X > offPosition);
                Assert.NotSame(offTrack, track.Background);
                Assert.NotSame(offThumb, thumb.Background);

                toggleProvider.Toggle();
                UiDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.False(state.MuteWallpaperAudio);
                Assert.Equal(offPosition, movement.X);
                Assert.Same(offTrack, track.Background);

                body.Tag = true;
                // Allow slow test machines time to render the first intermediate frame.
                var states = VisualStateManager.GetVisualStateGroups(body).Cast<VisualStateGroup>().Single();
                var transition = Assert.Single(states.Transitions.Cast<VisualTransition>());
                transition.GeneratedDuration = TimeSpan.FromSeconds(2);
                var frame = new DispatcherFrame();
                var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                timeout.Tick += (_, _) => frame.Continue = false;
                void OnRendering(object? sender, EventArgs args)
                {
                    if (movement.X > offPosition) frame.Continue = false;
                }
                CompositionTarget.Rendering += OnRendering;
                try
                {
                    timeout.Start();
                    toggleProvider.Toggle();
                    Dispatcher.PushFrame(frame);
                    Assert.True(movement.X is > 0 and < 30, $"Expected a sliding thumb, got X={movement.X}");
                }
                finally
                {
                    timeout.Stop();
                    CompositionTarget.Rendering -= OnRendering;
                }
                toggleProvider.Toggle();
                Assert.IsType<RadioButton>(settings.FindName("AboutTab")).IsChecked = true;
                window.UpdateLayout();
                window.Content = new DashboardView();
                window.UpdateLayout();
                UiDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.True(double.IsFinite(movement.X));

                var techie = new SettingsView();
                window.Content = techie;
                window.UpdateLayout();
                var techieSwitch = VisualDescendants(techie).OfType<Wpf.Ui.Controls.ToggleSwitch>().First();
                Assert.Null(techieSwitch.Template.FindName("SwitchThumbBody", techieSwitch));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private sealed class PreviewSwitchSettings
    {
        public bool PauseOnFullscreen { get; set; } = true;
        public bool MuteWallpaperAudio { get; set; }
    }

    private sealed class PreviewBackdropState
    {
        public string SelectedGlassBackdrop { get; set; } = "None";
        public double PreviewTintOpacity { get; init; } = 0.63;
        public string SelectedLayout { get; set; } = "Minimal";
    }

    [Fact]
    public void MinimalSettings_CheckAnimatesAndUpdateActionsKeepTheirCommands()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var settingsTemplate = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))]);
            var settings = Assert.IsType<SettingsView>(settingsTemplate.LoadContent());
            var checkCount = 0;
            var checkCommand = new RelayCommand(() => checkCount++);
            settings.DataContext = new { Updater = new { IsInstallButtonVisible = true, IsCheckButtonEnabled = true, CheckForUpdatesCommand = checkCommand } };
            var installCount = 0;
            var installCommand = new RelayCommand(() => installCount++);
            var window = new Window
            {
                DataContext = new { RequestInstallUpdateCommand = installCommand, Presentation = new PreviewPresentation() },
                Content = settings,
                Width = 1100,
                Height = 840,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            window.Show();

            try
            {
                var install = FindButton(settings, "Install update");
                install.ApplyTemplate();
                Assert.Equal(Visibility.Visible, install.Visibility);
                Assert.Same(installCommand, install.Command);
                var face = Assert.IsType<Border>(install.Template.FindName("UpdateActionFace", install));
                Assert.Equal(Color.FromRgb(226, 226, 226), Assert.IsType<SolidColorBrush>(face.Background).Color);

                var check = FindButton(settings, "Check for updates");
                check.ApplyTemplate();
                Assert.Same(checkCommand, check.Command);
                Assert.Equal(Color.FromRgb(252, 252, 252), Assert.IsType<SolidColorBrush>(check.Background).Color);
                Assert.Equal(Color.FromRgb(17, 17, 17), Assert.IsType<SolidColorBrush>(check.Foreground).Color);
                var fill = Assert.IsType<Border>(check.Template.FindName("CheckUpdateGradientFill", check));
                var arrow = Assert.IsType<Wpf.Ui.Controls.SymbolIcon>(check.Template.FindName("CheckUpdateArrow", check));
                Assert.Equal(Wpf.Ui.Controls.SymbolRegular.ArrowRight20, arrow.Symbol);
                var arrowOffset = Assert.IsType<TranslateTransform>(arrow.RenderTransform);
                Assert.IsType<bool>(fill.Tag);

                double RevealAmount() => ((ScaleTransform)fill.OpacityMask.RelativeTransform).ScaleX;
                Assert.Equal(0.001, RevealAmount());
                var animateIn = Assert.IsType<Storyboard>(check.Template.Resources["CheckUpdateGradientEnter"]);
                animateIn.Begin(check, check.Template, true);
                animateIn.SeekAlignedToLastTick(check, TimeSpan.FromMilliseconds(150), TimeSeekOrigin.BeginTime);
                Assert.InRange(RevealAmount(), 0.1, 0.99);
                Assert.InRange(arrowOffset.X, 1, 7);

                var animateOut = Assert.IsType<Storyboard>(check.Template.Resources["CheckUpdateGradientExit"]);
                animateOut.Begin(check, check.Template, true);
                animateOut.SeekAlignedToLastTick(check, TimeSpan.FromMilliseconds(200), TimeSeekOrigin.BeginTime);
                Assert.Equal(0.001, RevealAmount(), 3);
                Assert.Equal(0, arrowOffset.X);

                InvokeButton(check);
                InvokeButton(install);
                Assert.Equal(1, checkCount);
                Assert.Equal(1, installCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void InvokeButton(Wpf.Ui.Controls.Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        var invoke = Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke));
        invoke.Invoke();
        UiDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }

    [Fact]
    public void MinimalSettings_InlinesDownloadProgressAndShowsHandoffWithoutPercentage()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = Assert.IsType<DataTemplate>(layout.Resources["MinimalUpdateActivityTemplate"]);
            var presenter = new ContentControl { ContentTemplate = template };
            var window = new Window
            {
                Content = presenter, Width = 380, Height = 160, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false
            };
            window.Show();
            try
            {
                void Show(Core.Updates.Models.UpdateState state, string text, bool showProgress)
                {
                    presenter.Content = new
                    {
                        State = state, UpdateActivityText = text, IsUpdateActivityVisible = true,
                        ShowDownloadProgress = showProgress, ProgressPercent = 42.0
                    };
                    window.UpdateLayout();
                }

                T Find<T>(string name) where T : FrameworkElement =>
                    VisualDescendants(presenter).OfType<T>().Single(element => element.Name == name);

                Show(Core.Updates.Models.UpdateState.Downloading, "42%", true);
                var progress = Find<ProgressBar>("UpdateDownloadProgress");
                Assert.Equal(Visibility.Visible, progress.Visibility);
                Assert.Equal(42.0, progress.Value);
                Assert.Equal(Find<Border>("UpdateActivity").ActualHeight, progress.ActualHeight);
                var indicator = Assert.IsType<Border>(progress.Template.FindName("PART_Indicator", progress));
                Assert.InRange(indicator.ActualWidth, progress.ActualWidth * 0.41, progress.ActualWidth * 0.43);

                Show(Core.Updates.Models.UpdateState.Downloaded, "Downloaded", false);
                Assert.Equal(Visibility.Collapsed, Find<ProgressBar>("UpdateDownloadProgress").Visibility);
                Assert.Equal(Visibility.Visible, Find<FrameworkElement>("UpdateDownloadedIcon").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<FrameworkElement>("UpdateActivitySpinner").Visibility);

                Show(Core.Updates.Models.UpdateState.Installing, "Launching installer…", false);
                Assert.Equal(Visibility.Collapsed, Find<ProgressBar>("UpdateDownloadProgress").Visibility);
                Assert.Equal(Visibility.Visible, Find<FrameworkElement>("UpdateActivitySpinner").Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimalDashboard_RecentWallpaperKeepsCaptionWithoutTooltip()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var entry = new WallpaperEntry { Title = "blue-sea.3840x2160" };
            var view = new DashboardView
            {
                DataContext = new { HasWallpapers = true, IsLoading = false, RecentPreview = new[] { entry } }
            };
            view.Measure(new Size(1100, 760));
            view.Arrange(new Rect(0, 0, 1100, 760));
            view.UpdateLayout();

            var card = VisualDescendants(view).OfType<Button>().Single(button => button.CommandParameter == entry);
            Assert.Null(card.ToolTip);
            Assert.Equal("Blue Sea", AutomationProperties.GetName(card));
            Assert.Contains(VisualDescendants(card).OfType<TextBlock>(), label => label.Text == "Blue Sea");
        });
    }

    [Fact]
    public void HyperGlass_SettingsWashOnlyCoversContentColumn()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var template = (DataTemplate)layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))];
            var settings = (SettingsView)template.LoadContent();
            var window = new Window
            {
                DataContext = new { IsSettingsActive = true, Presentation = new { UseHyperGlass = true } },
                Content = settings, Width = 900, Height = 700, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            try
            {
                window.Show();
                var wash = Assert.IsType<Border>(settings.FindName("GlassContentWash"));
                Assert.Equal(1, Grid.GetColumn(wash));
                Assert.Equal(Visibility.Visible, wash.Visibility);
                Assert.Equal(0.22, wash.Opacity);
                window.DataContext = new { IsSettingsActive = true, Presentation = new { UseHyperGlass = false } };
                Assert.Equal(Visibility.Collapsed, wash.Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void MinimalGlass_KeepsDarkSurfaceAtZeroExtraTintOnlyDuringPlayback()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var presentation = new PreviewPresentation();
            var layout = new MinimalLayoutView();
            var window = new Window
            {
                DataContext = new { Presentation = presentation },
                Content = layout, Width = 760, Height = 520, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false
            };
            try
            {
                window.Show();
                var glass = Assert.IsType<Control>(layout.FindName("BlackGlass"));
                Assert.Equal(Visibility.Visible, glass.Visibility);
                var surface = Assert.IsType<Border>(glass.Template.FindName("WindowWash", glass));
                Assert.Equal(0.18, surface.Opacity);
                Assert.Equal(Color.FromRgb(32, 32, 32), Assert.IsType<SolidColorBrush>(surface.Background).Color);
                presentation.IsWallpaperVisible = false;
                Assert.Equal(Visibility.Collapsed, glass.Visibility);
                presentation.IsWallpaperVisible = true;
                presentation.BackdropMode = WindowBackdropMode.Tabbed;
                Assert.Equal(Visibility.Collapsed, glass.Visibility);
                presentation.BackdropMode = WindowBackdropMode.None;
                Assert.Equal(Visibility.Collapsed, glass.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimalMica_KeepsBackgroundCoveredUntilWallpaperGlowArrives()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var presentation = new PreviewPresentation();
            var layout = new MinimalLayoutView();
            var window = new Window
            {
                DataContext = new { Presentation = presentation },
                Content = layout, Width = 760, Height = 520, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false
            };
            window.Show();
            try
            {
                var cover = Assert.IsType<Border>(layout.FindName("MicaBackgroundCover"));
                var glow = Assert.IsType<Border>(layout.FindName("MicaGlowBorder"));
                Assert.Equal(Visibility.Collapsed, cover.Visibility);

                presentation.BackdropMode = WindowBackdropMode.Tabbed;
                Assert.Equal(Visibility.Visible, cover.Visibility);
                Assert.Equal(byte.MaxValue, Assert.IsType<SolidColorBrush>(cover.Background).Color.A);

                presentation.MicaGlow = new RadialGradientBrush(Colors.DarkRed, Colors.Black);
                Assert.IsType<RadialGradientBrush>(glow.Background);
                Assert.Equal(Visibility.Collapsed, cover.Visibility);

                presentation.MicaGlow = null;
                Assert.Equal(Visibility.Visible, cover.Visibility);
                presentation.BackdropMode = WindowBackdropMode.Transient;
                Assert.Equal(Visibility.Collapsed, cover.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private sealed class PreviewPresentation : INotifyPropertyChanged
    {
        private WindowBackdropMode _backdropMode = WindowBackdropMode.Transient;
        private bool _isWallpaperVisible = true;
        private Brush? _micaGlow;

        public double OverlayOpacity => 0;

        public Brush? MicaGlow
        {
            get => _micaGlow;
            set
            {
                _micaGlow = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MicaGlow)));
            }
        }


        public bool IsWallpaperVisible
        {
            get => _isWallpaperVisible;
            set
            {
                _isWallpaperVisible = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsWallpaperVisible)));
            }
        }

        public WindowBackdropMode BackdropMode
        {
            get => _backdropMode;
            set
            {
                _backdropMode = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BackdropMode)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static Wpf.Ui.Controls.Button FindButton(DependencyObject root, string content) =>
        VisualDescendants(root).OfType<Wpf.Ui.Controls.Button>()
            .Single(button => Equals(button.Content, content));

    private static ComboBox FindComboBox(DependencyObject root, string option) =>
        VisualDescendants(root).OfType<ComboBox>()
            .Single(box => box.ActualWidth > 0 && box.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Content, option)));

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in VisualDescendants(child))
            {
                yield return descendant;
            }
        }
    }

    [Fact]
    public void GlassComboBox_Template_AppliesWithoutXamlParseException()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var glass = LoadDictionary("Theme/GlassStyles.xaml");
            var style = (Style)glass["GlassComboBox"];

            var comboBox = new ComboBox { Style = style };
            comboBox.Items.Add(new ComboBoxItem { Content = "Balanced" });
            comboBox.Items.Add(new ComboBoxItem { Content = "High Performance" });
            comboBox.Items.Add(new ComboBoxItem { Content = "Power Saver" });
            comboBox.SelectedIndex = 0;

            var window = new Window { Content = comboBox };

            comboBox.ApplyTemplate();
            comboBox.Measure(new Size(200, 40));
            comboBox.UpdateLayout();
        });
    }

    [Fact]
    public void SolidBackdrop_KeepsWindowAndCardsOpaqueAndDisablesOpacityRow()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var presentation = new PreviewPresentation
            {
                IsWallpaperVisible = true,
                BackdropMode = WindowBackdropMode.None
            };
            var layout = new MinimalLayoutView();
            var card = new Border { Style = (Style)layout.Resources["Card"] };
            var settingsTemplate = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))]);
            var settings = Assert.IsType<SettingsView>(settingsTemplate.LoadContent());
            settings.DataContext = new PreviewBackdropState();
            var root = new Grid();
            root.Children.Add(layout);
            root.Children.Add(card);
            root.Children.Add(settings);
            var window = new Window
            {
                DataContext = new { Presentation = presentation },
                Content = root,
                Width = 1100,
                Height = 840,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            window.Show();
            try
            {
                window.UpdateLayout();
                var cover = Assert.IsType<Border>(layout.FindName("MicaBackgroundCover"));
                Assert.Equal(Visibility.Visible, cover.Visibility);
                var cardBrush = Assert.IsType<SolidColorBrush>(card.Background);
                Assert.Equal(byte.MaxValue, cardBrush.Color.A);

                var opacityRow = Assert.IsType<HeaderedContentControl>(settings.FindName("OpacityRow"));
                Assert.False(opacityRow.IsEnabled);

                var backdropChoices = Assert.IsType<ListBox>(settings.FindName("BackdropChoices"));
                var solidItem = backdropChoices.Items.Cast<ListBoxItem>().Single(item => Equals(item.Tag, "None"));
                solidItem.ApplyTemplate();
                var finish = VisualDescendants(solidItem).OfType<Border>().Single(b => b.Name == "Finish");
                var solidPreviewBrush = Assert.IsType<SolidColorBrush>(finish.Background);
                Assert.Equal(byte.MaxValue, solidPreviewBrush.Color.A);
                foreach (var name in new[] { "GlassPreviewTint", "MicaPreviewTint" })
                {
                    var tints = VisualDescendants(backdropChoices).OfType<Border>()
                        .Where(b => b.Name == name && b.IsVisible).ToList();
                    Assert.Equal(name == "GlassPreviewTint" ? 2 : 1, tints.Count);
                    Assert.All(tints, tint => Assert.Equal(0.63, tint.Opacity));
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimalAppearance_UsesUnifiedBadgesAndLiveLayoutSamples()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new MinimalLayoutView();
            var settingsTemplate = Assert.IsType<DataTemplate>(layout.Resources[new DataTemplateKey(typeof(SettingsViewModel))]);
            var settings = Assert.IsType<SettingsView>(settingsTemplate.LoadContent());
            var entry = new WallpaperEntry { Title = "into-blue.3840x2160", Resolution = "3840 x 2160" };
            var window = new Window
            {
                DataContext = new
                {
                    Presentation = new PreviewPresentation { BackdropMode = WindowBackdropMode.Transient },
                    Dashboard = new { CurrentWallpaper = entry, RecentPreview = new[] { entry }, GreetingHeader = "Good Morning", MuteAudio = false },
                    SelectedMonitor = new { Number = 2, Type = "Secondary" },
                    EngineStatusText = "ENGINE STOPPED", IsEngineReady = false, IsPlaying = false,
                    IsEngineRunning = false, GpuText = "17%", UptimeText = "00:23:45"
                },
                Content = settings,
                Width = 1100,
                Height = 840,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Resources.MergedDictionaries.Add(layout.Resources);
            window.Show();
            try
            {
                var layoutChoices = Assert.IsType<ListBox>(settings.FindName("LayoutChoices"));
                var minimalItem = layoutChoices.Items.Cast<ListBoxItem>().Single(item => Equals(item.Tag, "Minimal"));
                var techieItem = layoutChoices.Items.Cast<ListBoxItem>().Single(item => Equals(item.Tag, "Techie"));
                Assert.NotNull(minimalItem.Template.FindName("Check", minimalItem));
                Assert.IsType<Border>(minimalItem.Template.FindName("Check", minimalItem));
                Assert.Empty(VisualDescendants(layoutChoices).OfType<Image>().Where(img =>
                    img.Source?.ToString().Contains("LayoutPreviews", StringComparison.OrdinalIgnoreCase) == true));
                Assert.Contains(VisualDescendants(minimalItem).OfType<TextBlock>(), t => t.Text == "Into Blue");
                var techieHeaderNav = VisualDescendants(techieItem).OfType<FrameworkElement>().Single(e => e.Name == "MinimalHeaderNav");
                Assert.Equal(Visibility.Collapsed, techieHeaderNav.Visibility);
                var backdrop = Assert.IsType<ListBox>(settings.FindName("BackdropChoices"));
                foreach (var item in layoutChoices.Items.Cast<ListBoxItem>().Concat(backdrop.Items.Cast<ListBoxItem>()))
                {
                    var check = Assert.IsType<Border>(item.Template.FindName("Check", item));
                    var caption = Assert.IsType<StackPanel>(check.Parent);
                    Assert.Equal(Orientation.Horizontal, caption.Orientation);
                    Assert.IsType<TextBlock>(caption.Children[0]);
                    var outline = Assert.IsType<Border>(item.Template.FindName("Outline", item));
                    var clip = Assert.IsType<RectangleGeometry>(outline.Child.Clip);
                    Assert.True(clip.RadiusX > 0);
                    Assert.Equal(outline.Child.RenderSize, clip.Rect.Size);
                }
                var texts = VisualDescendants(layoutChoices).OfType<TextBlock>().Select(t => t.Text).ToArray();
                Assert.Contains("Good Morning", texts);
                Assert.Contains("Display 2 · Secondary", texts);
                Assert.Contains("ENGINE STOPPED", texts);
                Assert.Contains("17%", texts);
                Assert.Contains("00:23:45", texts);
                Assert.DoesNotContain("OPTIMIZED", texts);
                Assert.IsType<RadioButton>(settings.FindName("PerformanceTab")).IsChecked = true;
                window.UpdateLayout();
                var adapterPanel = Assert.IsType<Border>(settings.FindName("AdapterPanel"));
                Assert.Equal(0, adapterPanel.Padding.Left);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimalDashboard_ExpandedPreviewUsesFullOpaqueOverlayAndImportHasName()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var view = new DashboardView
            {
                DataContext = new { HasWallpapers = true, IsLoading = false }
            };
            view.Measure(new Size(1100, 760));
            view.Arrange(new Rect(0, 0, 1100, 760));
            view.UpdateLayout();

            var preview = Assert.IsType<Button>(view.FindName("ExpandedPreview"));
            preview.Visibility = Visibility.Visible;
            preview.ApplyTemplate();
            preview.Measure(new Size(1100, 760));
            preview.Arrange(new Rect(0, 0, 1100, 760));
            preview.UpdateLayout();
            var surface = Assert.IsType<Border>(preview.Template.FindName("PreviewOverlaySurface", preview));
            Assert.True(Assert.IsType<SolidColorBrush>(surface.Background).Color.A >= 240);

            var importButton = VisualDescendants(view).OfType<Button>()
                .Single(b => VisualDescendants(b).OfType<TextBlock>().Any(t => t.Text == "Import wallpaper"));
            Assert.Equal("Import wallpaper", AutomationProperties.GetName(importButton));
        });
    }

    [Fact]
    public void TechieViews_FixNavigationControlsAndTelemetryBindings()
    {
        RunOnUiThread(() =>
        {
            GetApp();
            var layout = new TechieLayoutView();
            layout.Measure(new Size(1240, 780));
            layout.Arrange(new Rect(0, 0, 1240, 780));
            layout.UpdateLayout();
            var navPanel = VisualDescendants(layout).OfType<StackPanel>()
                .First(panel => VisualDescendants(panel).OfType<Button>().Any(b => Equals(b.Content, "Dashboard")));
            Assert.Empty(VisualDescendants(navPanel).OfType<RadioButton>());
            Assert.Contains(VisualDescendants(navPanel).OfType<Button>(), b => Equals(b.Content, "Dashboard"));
            Assert.DoesNotContain(VisualDescendants(layout).OfType<TextBlock>(), t => t.Text == "01:24" || t.Text == "03:47");
            var footerRes = VisualDescendants(layout).OfType<TextBlock>()
                .FirstOrDefault(t => t.Text == "3840 x 2160");
            Assert.Null(footerRes);

            var dash = new TechieDashboardView();
            var window = new Window
            {
                DataContext = new { HasWallpapers = true, IsLoading = false, UptimeText = "01:02:03", ActiveRendererText = "None" },
                Content = dash,
                Width = 1100,
                Height = 760,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            window.Show();
            window.UpdateLayout();
            try
            {
                var settingsButton = VisualDescendants(dash).OfType<Button>()
                    .Single(b => VisualDescendants(b).OfType<TextBlock>().Any(t => t.Text == "Settings"));
                Assert.Single(VisualDescendants(settingsButton).OfType<Wpf.Ui.Controls.SymbolIcon>());
                Assert.All(VisualDescendants(dash).OfType<Wpf.Ui.Controls.ProgressRing>(),
                    ring => Assert.Equal(Visibility.Visible, ring.CoverRingVisibility));
                Assert.Contains(VisualDescendants(dash).OfType<TextBlock>(), t => t.Text == "01:02:03");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
