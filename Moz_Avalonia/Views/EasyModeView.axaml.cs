using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Moz.App.Core.Models;
using Moz.App.Core.ViewModels;

namespace Moz_Avalonia.Views;

public partial class EasyModeView : UserControl
{
    public EasyModeView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => UpdateResponsiveLayout(Bounds.Width);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        // Column (360) + card (420) + gap (24) + outer margins (32).
        EasyLayoutPanel.Classes.Set("wide", width >= 840);
    }

    /// <summary>Tap/click the graph to show the per-link table, and the table to go back (scroll bar clicks excluded).</summary>
    private void OnLinkAreaTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;
        if (DataContext is MainViewModel viewModel) viewModel.Easy.ToggleLinkStatsCommand.Execute(null);
    }

    /// <summary>Touch has no hover: a long press on a row opens the same details, until the next tap.</summary>
    private void OnLinkAreaHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || sender is not Control area ||
            e.Source is not StyledElement { DataContext: LinkStatRow { IsSeparator: false } row }) return;
        e.Handled = true;
        // Anchored to the table, because the row itself can disappear while the details are open.
        new Flyout { Content = new LinkDetailsView { DataContext = row }, Placement = PlacementMode.Top }.ShowAt(area);
    }

    private void OnOpenBrowserClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control anchor && DataContext is MainViewModel viewModel)
            BrowserSessionsWindow.ShowFor(anchor, viewModel, viewModel.Easy.ActiveConnection);
    }
}
