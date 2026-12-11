using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;

namespace Moz_Avalonia.Theming;

public enum MozTheme
{
    Classic,
    Paper,
}

public enum MozThemeMode
{
    Light,
    Dark,
}

/// <summary>
/// Switches Moz's look at runtime. A look is a theme (Classic, Paper) in a mode (light, dark): a resource dictionary
/// of brushes (Styles/Themes/{Theme}{Mode}.axaml, the same Moz* keys in each, used through DynamicResource), extra
/// styles for Paper (Styles/PaperStyles.axaml) and Fluent's matching variant. Code-drawn controls read
/// <see cref="Palette"/> and listen to <see cref="Changed"/>. Nothing is rebuilt: open views restyle in place.
/// <para>The dictionaries and styles are created through their generated classes, never loaded by URI: the trimmed
/// and NativeAOT Android builds drop XAML that nothing references statically ("No precompiled XAML found").</para>
/// </summary>
public static class ThemeManager
{
    private static IResourceDictionary? _dictionary;
    private static PaperStyles? _paperStyles;

    public static MozTheme Current { get; private set; } = MozTheme.Classic;

    public static MozThemeMode Mode { get; private set; } = MozThemeMode.Dark;

    public static bool IsPaper => Current == MozTheme.Paper;

    public static bool IsDark => Mode == MozThemeMode.Dark;

    public static ThemePalette Palette { get; private set; } = ThemePalette.ClassicDark;

    /// <summary>Raised on the UI thread after a different look has been applied.</summary>
    public static event Action? Changed;

    /// <summary>The mode a theme opens in when none was chosen: Classic was designed dark, Paper light.</summary>
    /// <summary>
    /// The mode used until the user picks one: the system's light/dark setting, or Light when the platform
    /// does not report one.
    /// </summary>
    public static MozThemeMode DefaultMode(MozTheme theme)
    {
        try
        {
            return Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark
                ? MozThemeMode.Dark
                : MozThemeMode.Light;
        }
        catch
        {
            return MozThemeMode.Light;
        }
    }

    /// <summary>Whether the theme has both a light and a dark mode (shows the sun/moon toggle).</summary>
    public static bool SupportsModeSwitch(MozTheme theme) => true;

    public static MozTheme ParseTheme(string? name) =>
        Enum.TryParse<MozTheme>(name, ignoreCase: true, out var theme) ? theme : MozTheme.Classic;

    public static MozThemeMode ParseMode(string? mode, MozTheme theme) =>
        Enum.TryParse<MozThemeMode>(mode, ignoreCase: true, out var parsed) ? parsed : DefaultMode(theme);

    public static void Apply(string? theme, string? mode)
    {
        var parsed = ParseTheme(theme);
        Apply(parsed, ParseMode(mode, parsed));
    }

    public static void Apply(MozTheme theme, MozThemeMode mode)
    {
        var app = Application.Current;
        if (app is null || (_dictionary is not null && theme == Current && mode == Mode)) return;

        IResourceDictionary next = (theme, mode) switch
        {
            (MozTheme.Paper, MozThemeMode.Dark) => new PaperDarkTheme(),
            (MozTheme.Paper, _) => new PaperLightTheme(),
            (_, MozThemeMode.Light) => new ClassicLightTheme(),
            _ => new ClassicDarkTheme(),
        };
        var merged = app.Resources.MergedDictionaries;
        int index = _dictionary is null ? -1 : merged.IndexOf(_dictionary);
        if (index < 0) merged.Add(next);
        else merged[index] = next;
        _dictionary = next;

        if (theme == MozTheme.Paper)
        {
            _paperStyles ??= new PaperStyles();
            if (!app.Styles.Contains(_paperStyles)) app.Styles.Add(_paperStyles);
        }
        else if (_paperStyles is not null)
        {
            app.Styles.Remove(_paperStyles);
        }

        app.RequestedThemeVariant = mode == MozThemeMode.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Current = theme;
        Mode = mode;
        Palette = (theme, mode) switch
        {
            (MozTheme.Paper, MozThemeMode.Dark) => ThemePalette.PaperDark,
            (MozTheme.Paper, _) => ThemePalette.PaperLight,
            (_, MozThemeMode.Light) => ThemePalette.ClassicLight,
            _ => ThemePalette.ClassicDark,
        };
        Changed?.Invoke();
    }
}
