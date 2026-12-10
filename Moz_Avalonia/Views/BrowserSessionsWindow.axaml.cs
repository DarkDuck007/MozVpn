using Avalonia.Controls;
using Avalonia.Input;
using Moz.App.Core.ViewModels;

namespace Moz_Avalonia.Views;

/// <summary>Movable "Browser sessions" window; one instance, reused while it is open.</summary>
public partial class BrowserSessionsWindow : Window
{
    private static BrowserSessionsWindow? _current;
    private BrowserSessionsViewModel? _sessions;

    public BrowserSessionsWindow()
    {
        InitializeComponent();
    }

    /// <summary>Shows the window centred on the window that holds <paramref name="anchor"/>, for opening through <paramref name="connection"/>.</summary>
    public static void ShowFor(Control anchor, MainViewModel viewModel, ConnectionViewModel? connection)
    {
        var sessions = viewModel.BrowserSessions;
        sessions.Open(connection);

        if (_current is { } open)
        {
            open.Activate();
            return;
        }

        var window = new BrowserSessionsWindow { DataContext = sessions };
        window._sessions = sessions;
        sessions.CloseRequested += window.Close;
        _current = window;

        if (TopLevel.GetTopLevel(anchor) is Window { IsVisible: true } owner)
        {
            window.Show(owner);
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Show();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    protected override void OnClosed(System.EventArgs e)
    {
        base.OnClosed(e);
        if (_sessions is not null)
        {
            _sessions.CloseRequested -= Close;
            _sessions.OnClosed();
        }
        if (ReferenceEquals(_current, this)) _current = null;
    }
}
