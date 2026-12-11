using Moz_Avalonia.Theming;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Moz.App.Core.Hosting;

namespace Moz_Avalonia.Services;

/// <summary>Moz's in-window dialogs, drawn into the "MobileDialogHost" DialogHost of the main views.</summary>
internal sealed class DialogHostDialogService : IDialogService
{
    private const string HostId = "MobileDialogHost";

    public bool IsDialogOpen => DialogHostAvalonia.DialogHost.IsDialogOpen(HostId);

    public async Task<bool> ShowAsync(string title, string message, string acceptText, string? cancelText)
    {
        var content = new StackPanel { Spacing = 14, Width = 280 };
        content.Children.Add(ThemeRes.Res(new TextBlock { Text = title, FontWeight = FontWeight.Bold, FontSize = 16 }, TextBlock.ForegroundProperty, "MozTextBrush"));
        content.Children.Add(ThemeRes.Res(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 }, TextBlock.ForegroundProperty, "MozStatusTextBrush"));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        if (cancelText is not null)
        {
            var cancelButton = new Button { Content = cancelText, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancelButton.Click += (_, _) => DialogHostAvalonia.DialogHost.Close(HostId, false);
            buttons.Children.Add(cancelButton);
        }

        var acceptButton = new Button { Content = acceptText, Classes = { "accent" }, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        acceptButton.Click += (_, _) => DialogHostAvalonia.DialogHost.Close(HostId, true);
        buttons.Children.Add(acceptButton);
        content.Children.Add(buttons);

        var result = await DialogHostAvalonia.DialogHost.Show(content, HostId);
        return result is true;
    }

    public async Task ShowErrorAsync(string title, string whatHappened, string? hint, string? technicalDetail)
    {
        var content = new StackPanel { Spacing = 12, Width = 360 };
        content.Children.Add(ThemeRes.Res(new TextBlock
        {
            Text = "⚠ " + title, FontWeight = FontWeight.Bold, FontSize = 16, TextWrapping = TextWrapping.Wrap
        }, TextBlock.ForegroundProperty, "MozDangerBrush"));
        content.Children.Add(ThemeRes.Res(new TextBlock
        {
            Text = whatHappened, TextWrapping = TextWrapping.Wrap, FontSize = 13
        }, TextBlock.ForegroundProperty, "MozTextBrush"));
        if (!string.IsNullOrWhiteSpace(hint))
        {
            content.Children.Add(ThemeRes.Res(new TextBlock
            {
                Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 13
            }, TextBlock.ForegroundProperty, "MozStatusTextBrush"));
        }
        if (technicalDetail is not null)
        {
            content.Children.Add(ThemeRes.Res(new TextBlock { Text = "Details", FontSize = 11 }, TextBlock.ForegroundProperty, "MozMutedBrush"));
            content.Children.Add(ThemeRes.Res(new Border
            { CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
                MaxHeight = 160,
                Child = new ScrollViewer
                {
                    Content = ThemeRes.Res(new SelectableTextBlock
                    {
                        Text = technicalDetail, TextWrapping = TextWrapping.Wrap, FontSize = 11, FontFamily = new FontFamily("Consolas, Menlo, monospace")
                    }, TextBlock.ForegroundProperty, "MozStatusTextBrush")
                }
            }, Border.BackgroundProperty, "MozInsetBrush"));
        }

        var ok = new Button { Content = "OK", Classes = { "accent" }, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => DialogHostAvalonia.DialogHost.Close(HostId, true);
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0), Children = { ok }
        });

        await DialogHostAvalonia.DialogHost.Show(content, HostId);
    }
}
