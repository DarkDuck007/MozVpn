using Avalonia;
using Avalonia.Controls;

namespace Moz_Avalonia.Theming;

/// <summary>Theme resources for controls built in code (the equivalent of {DynamicResource} in XAML).</summary>
public static class ThemeRes
{
    /// <summary>Binds <paramref name="property"/> to the theme resource <paramref name="key"/>; follows theme changes.</summary>
    public static T Res<T>(T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }
}
