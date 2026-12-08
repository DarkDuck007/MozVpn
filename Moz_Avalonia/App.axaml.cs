using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Moz_Avalonia.Services;
using Moz_Avalonia.ViewModels;
using Moz_Avalonia.Views;

namespace Moz_Avalonia;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;
    public static IVpnServiceManager? VpnManager { get; set; }
    public static IAppDiscoveryService? AppDiscovery { get; set; }
#if ANDROID
    public static event Action<string>? AndroidStartupProgress;

    internal static void ReportAndroidStartup(string stage) => AndroidStartupProgress?.Invoke(stage);
#endif

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _mainViewModel = new MainViewModel();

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
                AppDiscovery = new Services.Vpn.LinuxAppDiscoveryService();
            else if (OperatingSystem.IsWindows())
                AppDiscovery = new Services.Vpn.WindowsAppDiscoveryService();
            if (OperatingSystem.IsLinux())
                AppDiscovery = new Services.Vpn.LinuxAppDiscoveryService();
            else if (OperatingSystem.IsWindows())
                AppDiscovery = new Services.Vpn.WindowsAppDiscoveryService();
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
