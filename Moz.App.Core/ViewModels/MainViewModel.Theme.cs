using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Moz.App.Core.ViewModels;

public partial class MainViewModel
{
    /// <summary>
    /// The frontend's visual theme by name ("Classic", "Paper" in Moz_Avalonia). The core persists the choice and
    /// nothing else: the frontend watches this property and <see cref="ThemeMode"/> and restyles itself.
    /// </summary>
    [ObservableProperty] private string _themeName = "Classic";

    /// <summary>"Light", "Dark", or empty for the theme's default mode.</summary>
    [ObservableProperty] private string _themeMode = string.Empty;

    /// <summary>Selects a look: "Paper" (the theme's default mode) or "Paper:Dark".</summary>
    [RelayCommand]
    private async Task SelectThemeAsync(string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return;
        int colon = choice.IndexOf(':');
        string name = (colon < 0 ? choice : choice[..colon]).Trim();
        string mode = colon < 0 ? string.Empty : choice[(colon + 1)..].Trim();
        if (name.Length == 0 || (name == ThemeName && mode == ThemeMode)) return;

        // Set the mode first: the frontend applies on ThemeName/ThemeMode changes and reads both.
        ThemeMode = mode;
        ThemeName = name;
        _settings.Theme = name;
        _settings.ThemeMode = mode;
        if (_initialized) await SaveSettingsAsync();
    }

    private void LoadThemeFromSettings()
    {
        ThemeMode = _settings.ThemeMode ?? string.Empty;
        ThemeName = string.IsNullOrWhiteSpace(_settings.Theme) ? "Classic" : _settings.Theme;
    }
}
