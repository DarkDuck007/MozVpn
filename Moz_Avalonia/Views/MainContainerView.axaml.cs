#if ANDROID
using System;
using System.Threading.Tasks;
using DialogHostAvalonia;
using Moz.App.Core.ViewModels;
#endif
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Moz_Avalonia.Views;

public partial class MainContainerView : UserControl
{
    private UserControl? _currentView;
#if ANDROID
    private readonly DialogHost _dialogHost;
#endif

    public MainContainerView()
    {
        InitializeComponent();
#if ANDROID
        _dialogHost = new DialogHost
        {
            Identifier = "MobileDialogHost",
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };
        Content = _dialogHost;
        Loaded += OnAndroidLoaded;
#endif
        DataContextChanged += (_, _) =>
        {
            if (_currentView != null)
            {
                _currentView.DataContext = DataContext;
            }
        };
    }

#if ANDROID
    private async void OnAndroidLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        Loaded -= OnAndroidLoaded;
        viewModel.StatusMessage = "Loading profiles…";
        IsEnabled = false;
        try
        {
            await AfterFrameAsync(topLevel);
            App.ReportAndroidStartup("shell-frame");
            await viewModel.InitializeAsync();
            IsEnabled = true;
            await AfterFrameAsync(topLevel);
            App.ReportAndroidStartup("profiles-fully-drawn");
            await viewModel.RunAndroidStartupDialogsAsync();
        }
        catch (Exception ex)
        {
            if (!IsEnabled) viewModel.StatusMessage = "Could not restore connection profiles. Restart MozVPN to retry.";
            MozUtil.Logger.Log($"[App] Android startup failed: {ex}");
        }
    }

    private static Task AfterFrameAsync(TopLevel topLevel)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        topLevel.RequestAnimationFrame(_ => topLevel.RequestAnimationFrame(_ => completion.SetResult()));
        return completion.Task;
    }
#endif

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateLayoutForSize(e.NewSize.Width);
    }

    private void UpdateLayoutForSize(double width)
    {
        bool isMobile = width < 750;

        if (width <= 0) return;
        if (isMobile ? _currentView is MobileMainView : _currentView is DesktopMainView) return;

        _currentView = isMobile ? new MobileMainView() : new DesktopMainView();
        _currentView.DataContext = DataContext;
#if ANDROID
        _dialogHost.Content = _currentView;
#else
        Content = _currentView;
#endif
    }
}
