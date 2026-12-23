using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Moz.App.Core.Hosting;
using Moz.App.Core.Services;
using Moz_Avalonia.Services;
using Moz.App.Core.ViewModels;
using Moz_Avalonia.Theming;
using Moz_Avalonia.Views;

namespace Moz_Avalonia;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;
    // Kept for the Android host and older call sites; the view models use Moz.App.Core.Hosting.AppServices.
    public static IVpnServiceManager? VpnManager
    {
        get => AppServices.VpnManager;
        set => AppServices.VpnManager = value;
    }

    public static IAppDiscoveryService? AppDiscovery
    {
        get => AppServices.AppDiscovery;
        set => AppServices.AppDiscovery = value;
    }
#if ANDROID
    public static event Action<string>? AndroidStartupProgress
    {
        add => AppServices.StartupProgress += value;
        remove => AppServices.StartupProgress -= value;
    }

    internal static void ReportAndroidStartup(string stage) => AppServices.ReportStartup(stage);
#endif

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Moz.App.Core runs UI-free; give it Avalonia's UI thread, Moz's dialogs and the clipboard.
        AppIdentity.Version = typeof(App).Assembly.GetName().Version ?? AppIdentity.Version;
        UiDispatcher.Current = new AvaloniaUiDispatcher();
#if ANDROID
        AppServices.Dialogs = new DialogHostDialogService();
#else
        AppServices.Dialogs = new WindowDialogService();
#endif
        AppServices.SetClipboardTextAsync = SetClipboardTextAsync;
#if ANDROID
        ConfigureAndroidHost();
#endif
    }

#if ANDROID
    /// <summary>Android-only host services: the package version (update checks) and opening links via an intent.</summary>
    private static void ConfigureAndroidHost()
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var packageInfo = context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
            if (!string.IsNullOrWhiteSpace(packageInfo?.VersionName) &&
                Version.TryParse(packageInfo.VersionName.TrimStart('v', 'V').Split('-')[0], out var androidVersion))
            {
                AppIdentity.Version = androidVersion;
            }
        }
        catch { }

        AppServices.OpenUrl = url =>
        {
            var intent = new global::Android.Content.Intent(global::Android.Content.Intent.ActionView, global::Android.Net.Uri.Parse(url));
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            global::Android.App.Application.Context.StartActivity(intent);
        };
    }
#endif

    private async System.Threading.Tasks.Task<bool> SetClipboardTextAsync(string text)
    {
        var clipboard = ApplicationLifetime switch
        {
            IClassicDesktopStyleApplicationLifetime { MainWindow: { } window } => window.Clipboard,
            ISingleViewApplicationLifetime { MainView: { } view } => TopLevel.GetTopLevel(view)?.Clipboard,
            _ => null
        };
        if (clipboard is null) return false;
        await clipboard.SetTextAsync(text);
        return true;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Apply the saved theme before the first frame (the full settings load finishes after the window shows),
        // then follow the view model's choice.
        var (savedTheme, savedMode) = new SettingsStore().PeekTheme();
        ApplyTheme(savedTheme, savedMode);
        _mainViewModel = new MainViewModel();
        Moz_Avalonia.Controls.UiActivity.Follow(_mainViewModel);
        _mainViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.ThemeName) or nameof(MainViewModel.ThemeMode))
                QueueThemeApply();
        };

#if ANDROID
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = new MainContainerView
            {
                DataContext = _mainViewModel
            };
        }
#else
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var desktopVpn = new DesktopVpnServiceManager();
            desktopVpn.TunnelStoppedUnexpectedly += (profile, reason) =>
                _mainViewModel.OnTunnelStoppedUnexpectedly(profile, reason);
            VpnManager = desktopVpn;
            if (OperatingSystem.IsLinux())
                AppDiscovery = new Moz.App.Core.Services.Vpn.LinuxAppDiscoveryService();
            else if (OperatingSystem.IsWindows())
                AppDiscovery = new Moz.App.Core.Services.Vpn.WindowsAppDiscoveryService();
            ConfigureTray();
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += (_, _) =>
            {
                DesktopIntegrationService.ClearWindowsSystemProxyOnExit();
                if (VpnManager != null && VpnManager.IsVpnRunning)
                {
                    try { VpnManager.StopVpn(); } catch {}
                }
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                if (VpnManager != null && VpnManager.IsVpnRunning)
                {
                    try { VpnManager.StopVpn(); } catch {}
                }
            };
            desktop.MainWindow = new MainWindow
            {
                DataContext = _mainViewModel,
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = new MainContainerView
            {
                DataContext = _mainViewModel
            };
        }

        _ = _mainViewModel.InitializeAsync();
#endif

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>For hosts without a window of ours (Android's activity). Called on the UI thread.</summary>
    public static void SetUiVisible(bool visible) => (Current as App)?._mainViewModel?.SetUiVisible(visible);

    private bool _themeApplyQueued;

    // One apply per choice (name and mode change together), after the input that chose it has been handled: the
    // menu that was tapped closes first.
    private void QueueThemeApply()
    {
        if (_themeApplyQueued) return;
        _themeApplyQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _themeApplyQueued = false;
            if (_mainViewModel is { } vm) ApplyTheme(vm.ThemeName, vm.ThemeMode);
        });
    }

    private static void ApplyTheme(string? theme, string? mode)
    {
        try
        {
            ThemeManager.Apply(theme, mode);
        }
        catch (Exception ex)
        {
            // A broken theme must never take the app (and its connections) down: keep or fall back to Classic.
            MozUtil.Logger.Log($"[Theme] Could not apply {theme}/{mode}: {ex}");
            try { ThemeManager.Apply(MozTheme.Classic, MozThemeMode.Dark); } catch { }
        }
    }

#if !ANDROID
    private void ConfigureTray()
    {
        var open = new NativeMenuItem { Header = "Show Window" };
        open.Click += (_, _) => ShowMainWindow();
        var exit = new NativeMenuItem { Header = "Exit" };
        exit.Click += ExitMenuClicked;
        using var image = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Moz_Avalonia/Assets/tray-icon.png"));
        var icon = new TrayIcon
        {
            Icon = new WindowIcon(image),
            ToolTipText = "Moz VPN",
            Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), exit } }
        };
        icon.Clicked += (_, _) => ShowMainWindow();
        TrayIcon.SetIcons(this, new TrayIcons { icon });
    }

    private void ShowMainWindow()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window })
        {
            try
            {
                window.ShowFromTray();
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[App] Error showing main window: {ex.Message}");
            }
        }
    }

    private async void ExitMenuClicked(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        if (desktop.MainWindow is MainWindow window)
        {
            await window.ExitAsync();
        }
        else
        {
            desktop.Shutdown();
        }
    }
#endif
}
