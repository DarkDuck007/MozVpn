using Avalonia.Controls;
using Avalonia.Interactivity;
using Moz_Avalonia.ViewModels;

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
        EasyLayoutPanel.Classes.Set("wide", width >= 780);
    }

    private void OnOpenBrowserClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control anchor && DataContext is MainViewModel viewModel)
            BrowserSessionsWindow.ShowFor(anchor, viewModel, viewModel.Easy.ActiveConnection);
    }
}
