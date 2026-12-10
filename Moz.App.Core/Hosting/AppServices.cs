using System;
using System.Threading.Tasks;
using Moz.App.Core.Services;

namespace Moz.App.Core.Hosting;

/// <summary>
/// Platform and frontend services the view models use. The frontend fills these in at startup
/// (Moz_Avalonia: App.Initialize and App.OnFrameworkInitializationCompleted; Android: MainActivity).
/// </summary>
public static class AppServices
{
    /// <summary>System-wide tunnel (desktop sing-box, or the Android VpnService).</summary>
    public static IVpnServiceManager? VpnManager { get; set; }

    /// <summary>Installed/running app discovery for split-tunnel rules.</summary>
    public static IAppDiscoveryService? AppDiscovery { get; set; }

    public static IDialogService Dialogs { get; set; } = new NullDialogService();

    /// <summary>Puts text on the clipboard; returns false when there is no clipboard to use.</summary>
    public static Func<string, Task<bool>> SetClipboardTextAsync { get; set; } = _ => Task.FromResult(false);

    /// <summary>
    /// Opens a URL in the user's browser (update downloads). Desktop default: the shell. Android hosts set an
    /// ACTION_VIEW intent. Throws when the URL cannot be opened.
    /// </summary>
    public static Action<string> OpenUrl { get; set; } = url =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });

    /// <summary>Startup progress markers (Android splash/diagnostics). Ignored unless a frontend listens.</summary>
    public static event Action<string>? StartupProgress;

    internal static void ReportStartup(string stage) => StartupProgress?.Invoke(stage);
}
