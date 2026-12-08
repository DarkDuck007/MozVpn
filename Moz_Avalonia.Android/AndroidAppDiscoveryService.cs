using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Content.PM;
using Moz_Avalonia.Services;

namespace Moz_Avalonia.Android;

public sealed class AndroidAppDiscoveryService(Context context) : IAppDiscoveryService
{
    public Task<IReadOnlyList<DiscoveredApp>> GetInstalledAppsAsync(bool includeSystem = false, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredApp>>(() =>
        {
            var pm = context.PackageManager;
            if (pm is null) return [];

            string selfPkg = context.PackageName ?? "com.duckyvpn.mozvpn";
            var results = new Dictionary<string, DiscoveredApp>(StringComparer.OrdinalIgnoreCase);

            var launcherIntent = new Intent(Intent.ActionMain);
            launcherIntent.AddCategory(Intent.CategoryLauncher);

            var activities = pm.QueryIntentActivities(launcherIntent, PackageInfoFlags.MatchAll);
            foreach (var info in activities)
            {
                ct.ThrowIfCancellationRequested();
                var appInfo = info.ActivityInfo?.ApplicationInfo;
                string? pkg = appInfo?.PackageName ?? info.ActivityInfo?.PackageName;
                if (string.IsNullOrWhiteSpace(pkg) || string.Equals(pkg, selfPkg, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isSystem = appInfo != null && (appInfo.Flags & ApplicationInfoFlags.System) != 0;
                if (isSystem && !includeSystem)
                    continue;

                if (results.ContainsKey(pkg)) continue;

                string label = info.LoadLabel(pm)?.Trim() ?? pkg;
                if (string.IsNullOrWhiteSpace(label)) label = pkg;

                results[pkg] = new DiscoveredApp(label, pkg, null, IsRunning: false, IsSystemApp: isSystem);
            }

            return results.Values
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public Task<IReadOnlyList<DiscoveredApp>> GetRunningAppsAsync(CancellationToken ct = default)
        => GetInstalledAppsAsync(includeSystem: false, ct);
}
