using Moz_Avalonia.Theming;
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Moz_Avalonia.Services;

/// <summary>What Moz's dialogs show, whether in a window (desktop) or inside the main view (Android).</summary>
internal static class DialogContent
{
    public static Control Message(string title, string message, string acceptText, string? cancelText, Action<bool> close)
    {
        var content = new StackPanel { Spacing = 14 };
        content.Children.Add(Text(title, 16, "MozTextBrush", FontWeight.Bold));
        content.Children.Add(Text(message, 13, "MozStatusTextBrush"));

        var buttons = ButtonRow();
        if (cancelText is not null)
        {
            var cancel = new Button { Content = cancelText, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancel.Click += (_, _) => close(false);
            buttons.Children.Add(cancel);
        }
        buttons.Children.Add(AcceptButton(acceptText, () => close(true)));
        content.Children.Add(buttons);
        return content;
    }

    public static Control Error(string title, string whatHappened, string? hint, string? technicalDetail, Action close)
    {
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(Text("⚠ " + title, 16, "MozDangerBrush", FontWeight.Bold));
        content.Children.Add(Text(whatHappened, 13, "MozTextBrush"));
        if (!string.IsNullOrWhiteSpace(hint))
        {
            // Selectable: a hint can contain a command to copy.
            content.Children.Add(ThemeRes.Res(new SelectableTextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                TextBlock.ForegroundProperty, "MozStatusTextBrush"));
        }
        if (technicalDetail is not null)
        {
            content.Children.Add(Text("Details", 11, "MozMutedBrush"));
            content.Children.Add(ThemeRes.Res(new Border
            {
                CornerRadius = new CornerRadius(4), Padding = new Thickness(8), MaxHeight = 160,
                Child = new ScrollViewer
                {
                    Content = ThemeRes.Res(new SelectableTextBlock
                    {
                        Text = technicalDetail, TextWrapping = TextWrapping.Wrap, FontSize = 11, FontFamily = new FontFamily("Consolas, Menlo, monospace")
                    }, TextBlock.ForegroundProperty, "MozStatusTextBrush")
                }
            }, Border.BackgroundProperty, "MozInsetBrush"));
        }

        var buttons = ButtonRow();
        buttons.Children.Add(AcceptButton("OK", close));
        content.Children.Add(buttons);
        return content;
    }

    private static TextBlock Text(string text, double size, string brushKey, FontWeight weight = FontWeight.Normal) =>
        ThemeRes.Res(new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap },
            TextBlock.ForegroundProperty, brushKey);

    private static StackPanel ButtonRow() => new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Margin = new Thickness(0, 6, 0, 0)
    };

    private static Button AcceptButton(string text, Action onClick)
    {
        var button = new Button { Content = text, Classes = { "accent" }, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
        button.Click += (_, _) => onClick();
        return button;
    }
}
