using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MozUtil;

namespace Moz.App.Core.Services;

public sealed record BrowserInfo(string Name, string Executable)
{
    public override string ToString() => Name;
}

public sealed class DesktopIntegrationService
{
    public static void ClearWindowsSystemProxyOnExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        MozWin32.unsetProxy();
    }

    public IReadOnlyList<BrowserInfo> FindBrowsers()
    {
        var candidates = OperatingSystem.IsWindows()
            ? WindowsCandidates()
            : new[]
            {
                new BrowserInfo("Chromium", "chromium"), new BrowserInfo("Chromium", "chromium-browser"),
                new BrowserInfo("Google Chrome", "google-chrome"), new BrowserInfo("Google Chrome", "google-chrome-stable"),
                new BrowserInfo("Google Chrome Beta", "google-chrome-beta"),
                new BrowserInfo("Brave", "brave-browser"), new BrowserInfo("Brave", "brave-browser-stable"),
                new BrowserInfo("Brave Beta", "brave-browser-beta"),
                new BrowserInfo("Microsoft Edge", "microsoft-edge"), new BrowserInfo("Microsoft Edge", "microsoft-edge-stable"),
                new BrowserInfo("Microsoft Edge Beta", "microsoft-edge-beta"), new BrowserInfo("Microsoft Edge Dev", "microsoft-edge-dev"),
                new BrowserInfo("Vivaldi", "vivaldi"), new BrowserInfo("Vivaldi", "vivaldi-stable"),
                new BrowserInfo("Thorium", "thorium-browser")
            };

        // Several names usually point at one install (microsoft-edge and microsoft-edge-stable are both symlinks to
        // /opt/microsoft/msedge/microsoft-edge), so keep one entry per real program and per browser name.
        return candidates
            .Select(x => (Browser: x, Path: ResolveExecutable(x.Executable)))
            .Where(x => x.Path is not null)
            .DistinctBy(x => RealPath(x.Path!), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .DistinctBy(x => x.Browser.Name)
            .Select(x => x.Browser)
            .ToArray();
    }

    private static string RealPath(string path)
    {
        try { return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path; }
        catch { return path; }
    }

    public async Task<string> SetSystemProxyAsync(int httpPort, int socksPort)
    {
        if (OperatingSystem.IsWindows())
        {
            MozWin32.setProxy($"http=127.0.0.1:{httpPort};https=127.0.0.1:{httpPort};socks=127.0.0.1:{socksPort}", true);
            return "Windows system proxy enabled.";
        }

        if (OperatingSystem.IsLinux() && IsExecutableAvailable("gsettings"))
        {
            await RunAsync("gsettings", "set", "org.gnome.system.proxy", "mode", "manual");
            await RunAsync("gsettings", "set", "org.gnome.system.proxy.http", "host", "127.0.0.1");
            await RunAsync("gsettings", "set", "org.gnome.system.proxy.http", "port", httpPort.ToString());
            await RunAsync("gsettings", "set", "org.gnome.system.proxy.https", "host", "127.0.0.1");
            await RunAsync("gsettings", "set", "org.gnome.system.proxy.https", "port", httpPort.ToString());
            await RunAsync("gsettings", "set", "org.gnome.system.proxy.socks", "host", "127.0.0.1");
            await RunAsync("gsettings", "set", "org.gnome.system.proxy.socks", "port", socksPort.ToString());
            return "GNOME system proxy enabled.";
        }

        throw new PlatformNotSupportedException("Automatic system proxy configuration currently supports Windows and GNOME (gsettings). Use the displayed proxy addresses for this desktop.");
    }

    public async Task<string> ClearSystemProxyAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            MozWin32.unsetProxy();
            return "Windows system proxy disabled.";
        }

        if (OperatingSystem.IsLinux() && IsExecutableAvailable("gsettings"))
        {
            await RunAsync("gsettings", "set", "org.gnome.system.proxy", "mode", "none");
            return "GNOME system proxy disabled.";
        }

        return "No supported desktop-wide proxy backend was detected.";
    }

    // Browsers started by this process, by profile id (Windows closes them through their main window).
    private readonly Dictionary<string, Process> _launched = new(StringComparer.Ordinal);

    public static string BrowserProfileRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Moz.App.Core.Hosting.AppIdentity.DataFolderName, "browser-profiles");

    public static string GetBrowserProfilePath(string browserProfileId)
    {
        if (!Guid.TryParseExact(browserProfileId, "N", out _))
            throw new ArgumentException("The browser profile identifier is invalid.", nameof(browserProfileId));
        return Path.Combine(BrowserProfileRoot, browserProfileId);
    }

    /// <summary>Profile folders on disk (folder name is the id), including ones no session refers to.</summary>
    public static IReadOnlyList<(string Id, DateTime LastWriteUtc)> ListBrowserProfileFolders()
    {
        try
        {
            if (!Directory.Exists(BrowserProfileRoot)) return [];
            return Directory.EnumerateDirectories(BrowserProfileRoot)
                .Select(d => (Id: Path.GetFileName(d), LastWriteUtc: Directory.GetLastWriteTimeUtc(d)))
                .Where(x => Guid.TryParseExact(x.Id, "N", out _))
                .ToArray();
        }
        catch { return []; }
    }

    public static long GetBrowserProfileSize(string browserProfileId)
    {
        var path = GetBrowserProfilePath(browserProfileId);
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                try { total += file.Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    /// <summary>
    /// Whether a browser currently has the profile open. Chromium holds <c>SingletonLock</c> (Linux/macOS: a symlink to
    /// "host-pid") or an exclusively opened <c>lockfile</c> (Windows) for as long as it runs.
    /// </summary>
    public static bool IsBrowserProfileInUse(string browserProfileId, out int? pid)
    {
        pid = null;
        var path = GetBrowserProfilePath(browserProfileId);
        if (OperatingSystem.IsWindows())
        {
            var lockFile = Path.Combine(path, "lockfile");
            if (!File.Exists(lockFile)) return false;
            try
            {
                using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException) { return true; }
            catch { return false; }
        }

        string? target;
        try { target = new FileInfo(Path.Combine(path, "SingletonLock")).LinkTarget; }
        catch { return false; }
        if (string.IsNullOrEmpty(target)) return false;
        int dash = target.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(target[(dash + 1)..], out var lockPid)) return false;
        var host = target[..dash];
        if (!string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase) && !string.Equals(host, System.Net.Dns.GetHostName(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Directory.Exists($"/proc/{lockPid}") && !OperatingSystem.IsMacOS()) return false;
        pid = lockPid;
        return true;
    }

    /// <summary>Asks the browser using the profile to quit and waits for it to release the profile.</summary>
    public async Task<bool> CloseBrowserProfileAsync(string browserProfileId, TimeSpan timeout)
    {
        if (!IsBrowserProfileInUse(browserProfileId, out var pid)) return true;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (_launched.TryGetValue(browserProfileId, out var process) && !process.HasExited)
                    process.CloseMainWindow();
            }
            else if (pid is int p)
            {
                // SIGTERM makes Chromium shut down cleanly and save its session.
                using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-TERM", p.ToString() }, UseShellExecute = false });
                if (kill is not null) await kill.WaitForExitAsync();
            }
        }
        catch { }

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
            if (!IsBrowserProfileInUse(browserProfileId, out _)) return true;
        }
        return false;
    }

    public static void DeleteBrowserProfile(string browserProfileId)
    {
        var path = GetBrowserProfilePath(browserProfileId);
        if (IsBrowserProfileInUse(browserProfileId, out _))
            throw new IOException("The browser using this session is still open.");
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    public string LaunchBrowser(BrowserInfo browser, int httpPort, string browserProfileId, string? url = null)
    {
        var profilePath = GetBrowserProfilePath(browserProfileId);
        Directory.CreateDirectory(profilePath);
        bool alreadyRunning = IsBrowserProfileInUse(browserProfileId, out _);
        var startInfo = new ProcessStartInfo(browser.Executable) { UseShellExecute = false };
        startInfo.ArgumentList.Add($"--proxy-server=http://127.0.0.1:{httpPort}");
        startInfo.ArgumentList.Add($"--user-data-dir={profilePath}");
        startInfo.ArgumentList.Add("--no-first-run");
        startInfo.ArgumentList.Add("--no-default-browser-check");
        startInfo.ArgumentList.Add("--disable-background-networking");
        startInfo.ArgumentList.Add("--disable-sync");
        startInfo.ArgumentList.Add("--force-webrtc-ip-handling-policy=disable_non_proxied_udp");
        if (!string.IsNullOrWhiteSpace(url))
            startInfo.ArgumentList.Add(url);
        var process = Process.Start(startInfo);
        // A second launch only hands the URL to the running browser and exits, so keep tracking the first process.
        if (process is not null && !alreadyRunning)
        {
            if (_launched.Remove(browserProfileId, out var previous)) previous.Dispose();
            _launched[browserProfileId] = process;
        }
        return $"Launched {browser.Name} through port {httpPort}.";
    }

    private static bool IsExecutableAvailable(string executable) => ResolveExecutable(executable) is not null;

    private static string? ResolveExecutable(string executable)
    {
        if (Path.IsPathRooted(executable))
            return File.Exists(executable) ? executable : null;
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists);
    }

    private static BrowserInfo[] WindowsCandidates()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] roots = [programFiles, programFilesX86, local];
        var list = new List<BrowserInfo>();
        void Add(string name, params string[] relative)
        {
            foreach (var root in roots)
                if (!string.IsNullOrEmpty(root)) list.Add(new BrowserInfo(name, Path.Combine([root, .. relative])));
        }
        // Chrome, Brave and Vivaldi also install per user under %LOCALAPPDATA%; Edge lives in either Program Files.
        Add("Google Chrome", "Google", "Chrome", "Application", "chrome.exe");
        Add("Microsoft Edge", "Microsoft", "Edge", "Application", "msedge.exe");
        Add("Brave", "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        Add("Vivaldi", "Vivaldi", "Application", "vivaldi.exe");
        Add("Chromium", "Chromium", "Application", "chrome.exe");
        Add("Google Chrome Beta", "Google", "Chrome Beta", "Application", "chrome.exe");
        Add("Microsoft Edge Beta", "Microsoft", "Edge Beta", "Application", "msedge.exe");
        // App Paths is where installers register their executable, wherever they were installed.
        if (OperatingSystem.IsWindows())
        {
            foreach (var (name, exe) in new[] { ("Google Chrome", "chrome.exe"), ("Microsoft Edge", "msedge.exe"), ("Brave", "brave.exe"), ("Vivaldi", "vivaldi.exe") })
                if (ReadAppPath(exe) is { } registered) list.Add(new BrowserInfo(name, registered));
        }
        return [.. list];
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadAppPath(string exe)
    {
        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                if (key?.GetValue(null) is string value)
                {
                    value = value.Trim().Trim('"');
                    if (File.Exists(value)) return value;
                }
            }
            catch { }
        }
        return null;
    }

    private static async Task RunAsync(string fileName, params string[] arguments)
    {
        var info = new ProcessStartInfo(fileName) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? $"{fileName} exited with code {process.ExitCode}." : error.Trim());
    }
}
