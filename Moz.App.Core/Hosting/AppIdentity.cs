using System;
using System.Reflection;

namespace Moz.App.Core.Hosting;

/// <summary>
/// The brand a frontend runs under. Moz_Avalonia keeps the defaults; another skin (for example a differently
/// branded app) sets these once at startup, before any settings are loaded or view models are created.
/// Changing <see cref="DataFolderName"/> moves settings, browser sessions and extracted binaries to a new folder.
/// </summary>
public static class AppIdentity
{
    /// <summary>Folder under LocalApplicationData / the XDG dirs: settings, browser-profiles, bin, run.</summary>
    public static string DataFolderName { get; set; } = "MozVpn";

    /// <summary>Product name shown to the user in messages and notifications.</summary>
    public static string DisplayName { get; set; } = "MozVPN";

    /// <summary>GitHub owner/repository that the update check reads releases from; null disables it.</summary>
    public static string? UpdateRepository { get; set; } = "DarkDuck007/MozVpn";

    /// <summary>User-Agent product token for the app's own HTTP requests (update check).</summary>
    public static string UserAgent { get; set; } = "MozVpnApp";

    /// <summary>
    /// The app version (update checks compare against it). Set it from the frontend assembly: the core library
    /// has its own assembly version, which is not the product's.
    /// </summary>
    public static Version Version { get; set; } =
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);

    /// <summary>
    /// An assembly searched first for brand resources (EasyServers.json, ServerList.txt, StunList.txt). Resources
    /// not found there fall back to Moz.App.Core's own copies.
    /// </summary>
    public static Assembly? BrandResources { get; set; }
}
