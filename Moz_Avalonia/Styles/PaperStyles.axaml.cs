using Avalonia.Markup.Xaml;

namespace Moz_Avalonia.Theming;

/// <summary>Paper's extra styles, created in code by ThemeManager (trimming-safe, unlike a runtime URI load).</summary>
public partial class PaperStyles : Avalonia.Styling.Styles
{
    public PaperStyles() => AvaloniaXamlLoader.Load(this);
}
