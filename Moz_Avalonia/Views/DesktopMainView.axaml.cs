using Avalonia.Controls;
using Avalonia.Interactivity;
using Moz.App.Core.ViewModels;

namespace Moz_Avalonia.Views;

public partial class DesktopMainView : UserControl
{
    public DesktopMainView()
    {
        InitializeComponent();
    }

    private void OnOpenBrowserClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ConnectionViewModel connection } anchor && DataContext is MainViewModel viewModel)
            BrowserSessionsWindow.ShowFor(anchor, viewModel, connection);
    }
}
