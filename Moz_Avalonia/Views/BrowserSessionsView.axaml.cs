using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moz_Avalonia.ViewModels;

namespace Moz_Avalonia.Views;

public partial class BrowserSessionsView : UserControl
{
    static BrowserSessionsView()
    {
        // When a row's editor expands (pencil or "+"), put the caret in its name box.
        IsVisibleProperty.Changed.AddClassHandler<StackPanel>((panel, _) =>
        {
            if (!panel.IsVisible || !panel.Classes.Contains("editPanel")) return;
            Dispatcher.UIThread.Post(() =>
            {
                var box = panel.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
                box?.Focus();
                box?.SelectAll();
            }, DispatcherPriority.Loaded);
        });
    }

    public BrowserSessionsView()
    {
        InitializeComponent();
    }

    private void OnNameDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not TextBlock { DataContext: BrowserSessionItemViewModel item } block) return;
        item.BeginRename();
        var box = (block.Parent as Panel)?.Children.OfType<TextBox>().FirstOrDefault();
        Dispatcher.UIThread.Post(() =>
        {
            box?.Focus();
            box?.SelectAll();
        }, DispatcherPriority.Loaded);
        e.Handled = true;
    }

    private void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: BrowserSessionItemViewModel item }) return;
        if (e.Key == Key.Enter) { item.CommitRename(); e.Handled = true; }
        else if (e.Key == Key.Escape) { item.CancelRename(); e.Handled = true; }
    }

    private void OnRenameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: BrowserSessionItemViewModel item }) item.CommitRename();
    }

    private void OnEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: BrowserSessionItemViewModel item }) return;
        if (e.Key == Key.Enter) { item.SaveEditCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Escape) { item.CancelEditCommand.Execute(null); e.Handled = true; }
    }
}
