using System.Windows;

namespace WallpaperTurbo.UI.Controls;

public sealed class ReducedMotionVisualStateManager : VisualStateManager
{
    protected override bool GoToStateCore(FrameworkElement control, FrameworkElement stateGroupsRoot,
        string stateName, VisualStateGroup? group, VisualState? state, bool useTransitions)
    {
        // Settle initial bindings immediately, including those on hidden settings tabs.
        // The template root's Tag tracks the Windows client-area animation setting.
        return group is not null && state is not null &&
            base.GoToStateCore(control, stateGroupsRoot, stateName, group, state,
                useTransitions && control.IsLoaded && control.IsVisible && stateGroupsRoot.Tag is true);
    }
}
