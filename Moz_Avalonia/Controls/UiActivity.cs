using System;
using Moz.App.Core.ViewModels;

namespace Moz_Avalonia.Controls;

/// <summary>
/// Whether anybody can see the app: not while its window is minimized or in the tray, or on Android another app is in
/// front or the screen is off. A control's own IsVisible says nothing about that, so everything that animates asks here.
/// </summary>
public static class UiActivity
{
    public static bool IsResting { get; private set; }

    /// <summary>Raised on the UI thread.</summary>
    public static event Action? Changed;

    internal static void Follow(MainViewModel viewModel)
    {
        Set(!viewModel.IsUiVisible);
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsUiVisible))
                Set(!viewModel.IsUiVisible);
        };
    }

    internal static void Set(bool resting)
    {
        if (IsResting == resting) return;
        IsResting = resting;
        Changed?.Invoke();
    }
}
