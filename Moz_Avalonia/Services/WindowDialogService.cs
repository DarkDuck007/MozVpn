using Moz_Avalonia.Theming;
using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Moz.App.Core.Hosting;

namespace Moz_Avalonia.Services;

/// <summary>
/// Moz's desktop dialogs: windows owned by the main window, or standing alone while it is minimized or in the tray,
/// so a failure is seen even then. (Android has no windows and uses <see cref="DialogHostDialogService"/>.)
/// </summary>
internal sealed class WindowDialogService : IDialogService
{
    private int _open;

    public bool IsDialogOpen => _open > 0;

    public async Task<bool> ShowAsync(string title, string message, string acceptText, string? cancelText)
    {
        bool accepted = false;
        await ShowWindowAsync(title, 420, close => DialogContent.Message(title, message, acceptText, cancelText, result =>
        {
            accepted = result;
            close();
        }));
        return accepted;
    }

    public Task ShowErrorAsync(string title, string whatHappened, string? hint, string? technicalDetail) =>
        ShowWindowAsync(title, 480, close => DialogContent.Error(title, whatHappened, hint, technicalDetail, close));

    private async Task ShowWindowAsync(string title, double width, Func<Action, Control> createContent)
    {
        var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var owner = main is { IsVisible: true } && main.WindowState != WindowState.Minimized ? main : null;

        var dialog = ThemeRes.Res(new Window
        {
            Title = title,
            Icon = main?.Icon,
            Width = width,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        }, TemplatedControl.BackgroundProperty, "MozDialogBrush");
        var content = createContent(dialog.Close);
        content.Margin = new Thickness(20);
        dialog.Content = content;
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) dialog.Close();
        };

        _open++;
        try
        {
            if (owner is not null)
            {
                await dialog.ShowDialog(owner);
                return;
            }

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Closed += (_, _) => closed.TrySetResult();
            dialog.Show();
            dialog.Activate();
            await closed.Task;
        }
        finally
        {
            _open--;
        }
    }
}
