using System.Windows;
using System.Windows.Controls;

namespace WallpaperTurbo.UI.Views
{
    public partial class TechieLayoutView : UserControl
    {
        public static readonly DependencyProperty IsNavActiveProperty =
            DependencyProperty.RegisterAttached(
                "IsNavActive",
                typeof(bool),
                typeof(TechieLayoutView),
                new PropertyMetadata(false));

        public static bool GetIsNavActive(DependencyObject obj) => (bool)obj.GetValue(IsNavActiveProperty);

        public static void SetIsNavActive(DependencyObject obj, bool value) => obj.SetValue(IsNavActiveProperty, value);

        public TechieLayoutView()
        {
            InitializeComponent();
        }
    }
}
