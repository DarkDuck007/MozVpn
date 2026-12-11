using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Moz_Avalonia.Theming;

/// <summary>Theme dictionary, created in code by ThemeManager (a static type survives trimming; a runtime URI load does not).</summary>
public partial class ClassicDarkTheme : ResourceDictionary
{
    public ClassicDarkTheme() => AvaloniaXamlLoader.Load(this);
}
