using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Moz_Avalonia.Services.Vpn;

[SupportedOSPlatform("windows")]
public class WindowsVpnBackend : IVpnBackend
{
    private const string AdapterName = "MozTun";
    private const string Device = "tun://" + AdapterName;
    private const string AdapterAddress = "10.254.254.1";
    private const string TunnelNextHop = "10.254.254.2";
    private const string HostMask = "255.255.255.255";
    private const string SplitDefaultMask = "128.0.0.0";

    private readonly DohForwarderService _dohService = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Stack<WindowsRoute> _addedRoutes = new();
    private Process? _helperProcess;
    private volatile bool _isRunning;

    public bool IsRunning => _isRunning;

    public async Task StartAsync(string serverAddress, int socksPort, CancellationToken cancellationToken = default)
    {
        // Desktop shutdown may wait synchronously for StopAsync on the UI thread.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Windows TUN requires administrator permissions. Restart MozVpn using Run as administrator.");

            if (_helperProcess != null)
                await StopInternalAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var startupToken = startup.Token;
            try
            {
                var (helperPath, _) = BinaryExtractorService.EnsureWindowsHelperExtracted();
                string gateway = await GetDefaultGatewayAsync();
                var serverIp = await ResolveServerIpAsync(serverAddress, startupToken);

                await _dohService.StartAsync(socksPort, preferredPort: 53, startupToken);
                if (_dohService.ListenPort != 53)
                    throw new InvalidOperationException("Windows TUN DNS requires UDP port 53. Another service is using it or Windows denied the bind.");

                startupToken.ThrowIfCancellationRequested();
                var stackReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var recentOutput = new Queue<string>();

                void CaptureOutput(string? line, string prefix)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        return;

                    lock (recentOutput)
                    {
                        if (recentOutput.Count == 16)
                            recentOutput.Dequeue();
                        recentOutput.Enqueue(line);
                    }

                    MozUtil.Logger.Log($"[{prefix}] {line}");
                    if (line.Contains($"[STACK] {Device} <->", StringComparison.Ordinal))
                        stackReady.TrySetResult();
                }

                var startInfo = CreateStartInfo(helperPath,
                    "--device", Device, "--proxy", $"socks5://127.0.0.1:{socksPort}", "--loglevel", "info");
                startInfo.WorkingDirectory = Path.GetDirectoryName(helperPath);
                var helper = new Process { StartInfo = startInfo };
                helper.OutputDataReceived += (_, e) => CaptureOutput(e.Data, "WinTun");
                helper.ErrorDataReceived += (_, e) => CaptureOutput(e.Data, "WinTun Error");
                try
                {
                    if (!helper.Start())
                        throw new InvalidOperationException("Failed to start moz-tun-helper.exe.");
                }
                catch
                {
                    helper.Dispose();
                    throw;
                }

                _helperProcess = helper;
                helper.BeginOutputReadLine();
                helper.BeginErrorReadLine();
                var helperExit = helper.WaitForExitAsync();

                // WaitForExitAsync also waits for the redirected output readers to reach EOF.
                async Task CheckHelperAsync()
                {
                    if (!helper.HasExited)
                        return;

                    await helperExit;
                    string output;
                    lock (recentOutput)
                        output = GetHelperError(recentOutput);
                    throw new InvalidOperationException(
                        $"Windows TUN helper exited with code {helper.ExitCode}.{Environment.NewLine}{output}".TrimEnd());
                }

                await Task.WhenAny(stackReady.Task, helperExit).WaitAsync(startupToken);
                await CheckHelperAsync();

                int adapterIndex;
                while (true)
                {
                    startupToken.ThrowIfCancellationRequested();
                    await CheckHelperAsync();
                    var adapter = Array.Find(NetworkInterface.GetAllNetworkInterfaces(), nic =>
                        string.Equals(nic.Name, AdapterName, StringComparison.OrdinalIgnoreCase));
                    var ipv4 = adapter?.GetIPProperties().GetIPv4Properties();
                    if (ipv4 != null)
                    {
                        adapterIndex = ipv4.Index;
                        break;
                    }
                    await Task.Delay(100, startupToken);
                }

                string adapterId = adapterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await RunCommandAsync("Assign tunnel address", "netsh.exe", "interface", "ipv4", "set", "address",
                    $"name={adapterId}", "source=static", $"address={AdapterAddress}", "mask=255.255.255.252",
                    "gateway=none", "store=active");

                await CheckHelperAsync();
                startupToken.ThrowIfCancellationRequested();
                if (serverIp != null && !IPAddress.IsLoopback(serverIp))
                    await AddRouteAsync(new WindowsRoute(serverIp.ToString(), HostMask, gateway, null));

                startupToken.ThrowIfCancellationRequested();
                await AddRouteAsync(new WindowsRoute("0.0.0.0", SplitDefaultMask, TunnelNextHop, adapterId));
                startupToken.ThrowIfCancellationRequested();
                await AddRouteAsync(new WindowsRoute("128.0.0.0", SplitDefaultMask, TunnelNextHop, adapterId));

                await CheckHelperAsync();
                startupToken.ThrowIfCancellationRequested();
                await RunCommandAsync("Configure tunnel DNS", "netsh.exe", "interface", "ipv4", "set", "dnsservers",
                    $"name={adapterId}", "source=static", $"address={AdapterAddress}", "register=none", "validate=no");

                await CheckHelperAsync();
                startupToken.ThrowIfCancellationRequested();
                _isRunning = true;
                MozUtil.Logger.Log("[WinTun] Wintun interface and routes ready.");
                _ = CleanupAfterExitAsync(helper, helperExit);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await StopInternalAsync();
                throw new TimeoutException("Timed out waiting for the Windows TUN adapter and network setup. Check the WinTun log for details.");
            }
            catch
            {
                await StopInternalAsync();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CleanupAfterExitAsync(Process helper, Task exit)
    {
        try
        {
            await exit;
            await _gate.WaitAsync();
            try
            {
                if (ReferenceEquals(helper, _helperProcess))
                {
                    MozUtil.Logger.Log($"[WinTun] Helper exited with code {helper.ExitCode} while TUN was active.");
                    await StopInternalAsync();
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[WinTun] Failed to clean up after helper exit: {ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        _isRunning = false;
        while (_addedRoutes.TryPop(out var route))
        {
            try
            {
                await RunCommandAsync($"Remove TUN route {route.Destination}", "route.exe", route.Arguments("delete"));
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[WinTun] {ex.Message}");
            }
        }

        if (_helperProcess != null)
        {
            var helper = _helperProcess;
            _helperProcess = null;
            try
            {
                if (!helper.HasExited)
                {
                    helper.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await helper.WaitForExitAsync(timeout.Token);
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[WinTun] Error stopping process: {ex.Message}");
            }
            finally
            {
                helper.Dispose();
            }
        }

        await _dohService.StopAsync();
    }

    private async Task AddRouteAsync(WindowsRoute route)
    {
        await RunCommandAsync($"Add TUN route {route.Destination}", "route.exe", route.Arguments("add"));
        _addedRoutes.Push(route);
    }

    private static string GetHelperError(Queue<string> output)
    {
        string fallback = string.Empty;
        foreach (string line in output)
        {
            fallback = line;
            if (!line.StartsWith('{'))
                continue;
            try
            {
                using var log = JsonDocument.Parse(line);
                if (log.RootElement.TryGetProperty("level", out var level) &&
                    level.ValueKind == JsonValueKind.String && level.ValueEquals("fatal") &&
                    log.RootElement.TryGetProperty("msg", out var message) && message.ValueKind == JsonValueKind.String)
                    return message.GetString() ?? line;
            }
            catch (JsonException)
            {
                // Keep the original text when the helper does not emit a complete JSON log entry.
            }
        }
        return fallback;
    }

    private sealed record WindowsRoute(string Destination, string Mask, string Gateway, string? InterfaceIndex)
    {
        public string[] Arguments(string operation)
        {
            var arguments = new List<string> { operation, Destination, "mask", Mask, Gateway };
            if (operation == "add")
                arguments.AddRange(["metric", "1"]);
            if (InterfaceIndex != null)
                arguments.AddRange(["if", InterfaceIndex]);
            return arguments.ToArray();
        }
    }

    private static async Task<string> GetDefaultGatewayAsync()
    {
        string output = await RunCommandAsync("Read default IPv4 routes", "route.exe", "print", "0.0.0.0");
        string? gateway = null;
        int bestMetric = int.MaxValue;
        foreach (Match match in Regex.Matches(output,
                     @"(?m)^[ \t]*0\.0\.0\.0[ \t]+0\.0\.0\.0[ \t]+([0-9.]+)[ \t]+[0-9.]+[ \t]+(\d+)[ \t]*\r?$"))
        {
            if (int.TryParse(match.Groups[2].Value, out int metric) && metric < bestMetric)
            {
                gateway = match.Groups[1].Value;
                bestMetric = metric;
            }
        }
        return gateway ?? throw new InvalidOperationException("Could not detect the Windows default IPv4 gateway.");
    }

    private static async Task<IPAddress?> ResolveServerIpAsync(string serverAddress, CancellationToken cancellationToken)
    {
        string host = MozUtil.NatUtils.MZRoamProtocol.ExtractHost(serverAddress);
        if (string.IsNullOrWhiteSpace(host))
            return null;
        if (IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        return Array.Find(addresses, address => address.AddressFamily == AddressFamily.InterNetwork);
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.IsPathRooted(fileName) ? fileName : Path.Combine(Environment.SystemDirectory, fileName),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static async Task<string> RunCommandAsync(string stage, string fileName, params string[] arguments)
    {
        try
        {
            MozUtil.Logger.Log($"[WinTun] {stage}");
            using var process = Process.Start(CreateStartInfo(fileName, arguments))
                ?? throw new InvalidOperationException($"Could not launch {fileName}.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string output = (await stdout).Trim();
            string error = (await stderr).Trim();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{fileName} exited with code {process.ExitCode}.{Environment.NewLine}{output}{Environment.NewLine}{error}".TrimEnd());
            return output;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{stage} failed. {ex.Message}", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _dohService.DisposeAsync();
    }
}
