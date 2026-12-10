using System.Runtime.CompilerServices;
using Moz.App.Core.Hosting;
using Moz.App.Core.Services;

// The tests change process-wide state (AppIdentity, XDG_DATA_HOME, static services): run them one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Moz.App.Core.Tests;

/// <summary>
/// Isolates the test run from the user's real data before any test code runs: XDG_DATA_HOME (which .NET uses for
/// LocalApplicationData on Linux) points at a fresh temporary directory and AppIdentity.DataFolderName at a unique
/// name. Fails the whole run if the settings path could still be the real one.
/// </summary>
internal static class TestEnvironment
{
    public static string Root { get; private set; } = string.Empty;
    public static string DataHome { get; private set; } = string.Empty;
    public static string RealSettingsPath { get; private set; } = string.Empty;

    // AppIdentity values as the library ships them, captured before the tests change anything.
    public static string DefaultDataFolderName { get; private set; } = string.Empty;
    public static string DefaultDisplayName { get; private set; } = string.Empty;
    public static string? DefaultUpdateRepository { get; private set; }
    public static string DefaultUserAgent { get; private set; } = string.Empty;
    public static System.Reflection.Assembly? DefaultBrandResources { get; private set; }

    [ModuleInitializer]
    internal static void Initialize()
    {
        DefaultDataFolderName = AppIdentity.DataFolderName;
        DefaultDisplayName = AppIdentity.DisplayName;
        DefaultUpdateRepository = AppIdentity.UpdateRepository;
        DefaultUserAgent = AppIdentity.UserAgent;
        DefaultBrandResources = AppIdentity.BrandResources;

        RealSettingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MozVpn", "avalonia-settings.json");

        Root = Path.Combine(Path.GetTempPath(), "moz-app-core-tests-" + Guid.NewGuid().ToString("N"));
        DataHome = Path.Combine(Root, "data");
        Directory.CreateDirectory(DataHome);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", DataHome);

        // No GitHub update check from MainViewModel.InitializeAsync.
        AppIdentity.UpdateRepository = null;
        UseFreshDataFolder();

        var path = new SettingsStore().Path;
        if (!path.StartsWith(DataHome + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(RealSettingsPath), StringComparison.Ordinal))
            throw new InvalidOperationException($"Test isolation failed: settings path {path} is not inside {DataHome}.");

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        };
    }

    /// <summary>Points AppIdentity at a new, empty data folder under the temporary XDG_DATA_HOME.</summary>
    public static string UseFreshDataFolder()
    {
        AppIdentity.DataFolderName = "MozVpnTests-" + Guid.NewGuid().ToString("N");
        AppIdentity.BrandResources = null;
        return Path.Combine(DataHome, AppIdentity.DataFolderName);
    }

    /// <summary>Asserts that a path is inside the test data home and never the user's real settings file.</summary>
    public static void AssertIsolated(string path)
    {
        Assert.StartsWith(DataHome + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
        Assert.NotEqual(Path.GetFullPath(RealSettingsPath), Path.GetFullPath(path));
    }
}
