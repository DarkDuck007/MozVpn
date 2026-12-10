using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Moz.App.Core.Services;

public sealed record DiscoveredApp(
    string DisplayName,
    string Identifier,
    string? ExecutablePath = null,
    bool IsRunning = false,
    bool IsSystemApp = false,
    string? FlatpakAppId = null);

public interface IAppDiscoveryService
{
    Task<IReadOnlyList<DiscoveredApp>> GetInstalledAppsAsync(bool includeSystem = false, CancellationToken ct = default);
    Task<IReadOnlyList<DiscoveredApp>> GetRunningAppsAsync(CancellationToken ct = default);
}
