using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Moz.App.Core.Models;

namespace Moz.App.Core.Services.Vpn;

public class LinuxVpnBackend : IVpnBackend
{
    private const int StartTimeoutSeconds = 45;

    private Process? _helperProcess;
    private string? _configPath;
    private volatile bool _isRunning;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Raised (worker thread) when sing-box exits on its own while the tunnel is up; argument is its exit code.</summary>
    public event Action<int>? HelperExitedUnexpectedly;

    public bool IsRunning => _isRunning && _helperProcess != null && !_helperProcess.HasExited;

    public async Task StartAsync(
        string serverAddress,
        int socksPort,
        SplitTunnelSettings? splitTunnel = null,
        string? remotePeerIp = null,
        VlessOutboundConfig? vlessOutbound = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (_helperProcess != null)
                await StopInternalAsync();

            string? pkexecPath = IsRunningAsRoot() ? null : LinuxPrivilegeHelper.FindPkexec() ?? throw LinuxPrivilegeHelper.PkexecMissing();

            string singBoxPath = BinaryExtractorService.EnsureLinuxSingBoxExtracted();
            string supervisorPath = BinaryExtractorService.EnsureLinuxSupervisorScript();
            var bypassIps = await ResolveBypassIpsAsync(serverAddress, remotePeerIp, cancellationToken);
            var (dnsPort, dnsIpv6) = AllocateLocalDnsPort();

            string? selfPath = Environment.ProcessPath;
            string? selfName = string.IsNullOrWhiteSpace(selfPath) ? null : Path.GetFileName(selfPath);

            MozUtil.Logger.Log($"[LinuxTun] Bypass IPs for Moz tunnel: {(bypassIps.Count > 0 ? string.Join(", ", bypassIps) : "(none)")}; local DNS intercept port: {dnsPort} (v6={dnsIpv6})");

            string configJson = SingBoxConfigBuilder.Build(new SingBoxBuildOptions(
                Platform: SingBoxPlatform.Linux,
                SocksPort: socksPort,
                ServerIp: bypassIps.Count > 0 ? bypassIps[0] : null,
                SplitTunnel: LinuxExecutableResolver.ExpandForTunnel(splitTunnel),
                SelfProcessPath: selfPath,
                SelfProcessName: selfName,
                BypassIps: bypassIps,
                LinuxDnsListenPort: dnsPort,
                LinuxDnsListenIpv6: dnsIpv6,
                VlessOutbound: vlessOutbound,
                ServerHostnames: SingBoxConfigBuilder.GetServerHostnames(serverAddress),
                SingBoxProcessPath: singBoxPath));

            string configDir = Directory.Exists("/dev/shm") ? "/dev/shm" : BinaryExtractorService.GetRunDirectory();
            string configPath = Path.Combine(configDir, $"moz-singbox-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(configPath, configJson, cancellationToken);
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch { }
            _configPath = configPath;

            var psi = new ProcessStartInfo
            {
                FileName = pkexecPath ?? supervisorPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (pkexecPath is not null)
            {
                psi.ArgumentList.Add(supervisorPath);
            }

            psi.ArgumentList.Add(dnsPort.ToString());
            psi.ArgumentList.Add(dnsIpv6 ? "1" : "0");
            psi.ArgumentList.Add(singBoxPath);
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(configPath);

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recentOutput = new Queue<string>();

            void CaptureLine(string? line, string tag)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (recentOutput)
                {
                    if (recentOutput.Count == 20) recentOutput.Dequeue();
                    recentOutput.Enqueue(line);
                }
                MozUtil.Logger.Log($"[{tag}] {line}");
                if (line.Contains("sing-box started", StringComparison.OrdinalIgnoreCase))
                {
                    readyTcs.TrySetResult();
                }
            }

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => CaptureLine(e.Data, "LinuxTun");
            proc.ErrorDataReceived += (_, e) => CaptureLine(e.Data, "LinuxTun");

            if (!proc.Start())
            {
                proc.Dispose();
                throw new InvalidOperationException("Failed to start sing-box TUN helper process.");
            }

            _helperProcess = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            var exitTask = proc.WaitForExitAsync();

            // Covers the user answering the pkexec prompt and sing-box starting.
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(StartTimeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                await Task.WhenAny(readyTcs.Task, exitTask).WaitAsync(linkedCts.Token);
                if (proc.HasExited)
                {
                    await exitTask;
                    string details;
                    lock (recentOutput) details = string.Join(Environment.NewLine, recentOutput);
                    if (pkexecPath is not null && LinuxPrivilegeHelper.ExplainPkexecFailure(proc.ExitCode, details) is { } refused)
                        throw refused;
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(details)
                            ? $"TUN failed to start (exit code {proc.ExitCode})."
                            : $"TUN failed to start: {details}");
                }

                _isRunning = true;
                MozUtil.Logger.Log("[LinuxTun] sing-box TUN interface and routes ready.");
                _ = MonitorExitAsync(proc, exitTask);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await StopInternalAsync();
                throw LinuxPrivilegeHelper.StartTimedOut(StartTimeoutSeconds);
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

    private async Task MonitorExitAsync(Process proc, Task exitTask)
    {
        try
        {
            await exitTask;
            int? unexpectedCode = null;
            await _gate.WaitAsync();
            try
            {
                if (ReferenceEquals(proc, _helperProcess))
                {
                    unexpectedCode = proc.ExitCode;
                    MozUtil.Logger.Log($"[LinuxTun] sing-box exited with code {proc.ExitCode} while TUN was active.");
                    await StopInternalAsync();
                }
            }
            finally
            {
                _gate.Release();
            }

            if (unexpectedCode is int code)
            {
                try { HelperExitedUnexpectedly?.Invoke(code); }
                catch (Exception ex) { MozUtil.Logger.Log($"[LinuxTun] HelperExitedUnexpectedly handler failed: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[LinuxTun] Error during exit monitor: {ex.Message}");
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

        if (_helperProcess != null)
        {
            var proc = _helperProcess;
            _helperProcess = null;
            try
            {
                if (!proc.HasExited)
                {
                    // Closing stdin unblocks moz-tun-run.sh which sends SIGTERM to sing-box for clean route/TUN teardown.
                    try { proc.StandardInput.Close(); } catch { }

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await proc.WaitForExitAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        try { proc.Kill(entireProcessTree: false); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[LinuxTun] Error terminating sing-box helper: {ex.Message}");
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (!string.IsNullOrEmpty(_configPath))
        {
            try { File.Delete(_configPath); } catch { }
            _configPath = null;
        }
    }

    private static (int Port, bool SupportsIpv6) AllocateLocalDnsPort()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                int port = ((IPEndPoint)tcp.LocalEndpoint).Port;

                // Ensure UDP is also free on the exact same port.
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                bool ipv6Ok = false;
                if (Socket.OSSupportsIPv6)
                {
                    try
                    {
                        using var tcp6 = new TcpListener(IPAddress.IPv6Loopback, port);
                        tcp6.Start();
                        using var udp6 = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, port));
                        ipv6Ok = true;
                    }
                    catch
                    {
                        ipv6Ok = false;
                    }
                }
                return (port, ipv6Ok);
            }
            catch
            {
            }
        }
        return (53053, false);
    }

    private static bool IsRunningAsRoot()
    {
        return Environment.UserName == "root" || Environment.GetEnvironmentVariable("USER") == "root";
    }

    private static async Task<List<string>> ResolveBypassIpsAsync(string serverAddress, string? remotePeerIp, CancellationToken ct)
    {
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(remotePeerIp) && IPAddress.TryParse(remotePeerIp.Trim(), out var peerAddr) && !IPAddress.IsLoopback(peerAddr))
        {
            ips.Add(peerAddr.ToString());
        }

        try
        {
            string host = MozUtil.NatUtils.MZRoamProtocol.ExtractHost(serverAddress);
            if (!string.IsNullOrWhiteSpace(host))
            {
                if (IPAddress.TryParse(host, out var parsedIp))
                {
                    if (!IPAddress.IsLoopback(parsedIp))
                        ips.Add(parsedIp.ToString());
                }
                else
                {
                    var addresses = await Dns.GetHostAddressesAsync(host, ct);
                    foreach (var addr in addresses)
                    {
                        if (!IPAddress.IsLoopback(addr))
                            ips.Add(addr.ToString());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[LinuxTun] Failed resolving server IPs for {serverAddress}: {ex.Message}");
        }

        return new List<string>(ips);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
