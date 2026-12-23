using System;
using System.IO;
using System.Linq;
using Moz.App.Core.Hosting;

namespace Moz.App.Core.Services.Vpn;

/// <summary>
/// Finds pkexec, which starts the tunnel helper as root, and turns its failures into something a user can act on.
/// Minimal desktop installs may lack it: Debian 13 and Ubuntu 24.04 ship it as a package of its own.
/// </summary>
internal static class LinuxPrivilegeHelper
{
    private const string StillConnected = "Your Moz connection is still up, and its proxy keeps working.";

    // A desktop session's PATH can be short, so the usual places are tried after it.
    private static readonly string[] UsualDirectories = ["/usr/bin", "/bin", "/usr/local/bin", "/run/wrappers/bin"];

    /// <summary>Full path of pkexec, or null when it is not installed.</summary>
    public static string? FindPkexec() =>
        FindExecutable("pkexec", (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries).Concat(UsualDirectories));

    internal static string? FindExecutable(string name, System.Collections.Generic.IEnumerable<string> directories) =>
        directories.Where(Path.IsPathRooted).Select(dir => Path.Combine(dir, name)).FirstOrDefault(IsExecutable);

    private static bool IsExecutable(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            const UnixFileMode anyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & anyExecute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static TunnelStartException PkexecMissing() => new(
        $"The system-wide tunnel needs administrator rights, and \"pkexec\", the program {AppIdentity.DisplayName} uses to ask for them, is not installed.",
        "Install it, then turn the tunnel on again:\n" +
        "• Debian 13, Ubuntu 24.04 and newer: sudo apt install pkexec\n" +
        "• Older Debian and Ubuntu: sudo apt install policykit-1\n" +
        "• Fedora: sudo dnf install polkit\n" +
        "• Arch: sudo pacman -S polkit\n" +
        StillConnected,
        "pkexec was not found in PATH or the usual system directories.");

    /// <summary>
    /// Explains why pkexec refused to run the helper, or returns null when the failure is not pkexec's own
    /// (the helper ran and failed). Its exit codes 126 and 127 are also ordinary shell codes, so its message decides.
    /// </summary>
    public static TunnelStartException? ExplainPkexecFailure(int exitCode, string output)
    {
        if (exitCode is not (126 or 127)) return null;
        string detail = $"{output.Trim()} (pkexec exit code {exitCode})";

        if (output.Contains("Request dismissed", StringComparison.OrdinalIgnoreCase))
            return new TunnelStartException(
                "The administrator password prompt was cancelled, so the system-wide tunnel is off.",
                "Turn the tunnel on again and enter your password to use it. " + StillConnected, detail);

        if (output.Contains("authentication agent", StringComparison.OrdinalIgnoreCase))
            return new TunnelStartException(
                "The system could not ask for the administrator password: no polkit authentication agent is running.",
                "Install and start your desktop's agent (for example polkit-kde-agent-1 on KDE, or lxpolkit), or log out and in again. " + StillConnected, detail);

        if (output.Contains("Not authorized", StringComparison.OrdinalIgnoreCase))
            return new TunnelStartException(
                "The system did not grant administrator rights for the tunnel.",
                "The password may have been wrong, or this account may not be allowed to act as administrator. Try again. " + StillConnected, detail);

        if (output.Contains("Error getting authority", StringComparison.OrdinalIgnoreCase))
            return new TunnelStartException(
                "The system could not ask for administrator rights: the polkit service is not answering.",
                "Check that the polkit service is installed and running (systemctl status polkit), then try again. " + StillConnected, detail);

        return null;
    }

    public static TunnelStartException StartTimedOut(int seconds) => new(
        $"The system-wide tunnel did not come up within {seconds} seconds.",
        "If you were asked for a password, turn the tunnel on again and answer the prompt. If no prompt appeared, check that your desktop's polkit authentication agent is running. " + StillConnected,
        "Timed out waiting for authorization and for sing-box to start.");
}
