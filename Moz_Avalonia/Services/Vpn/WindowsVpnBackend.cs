using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Moz_Avalonia.Models;

namespace Moz_Avalonia.Services.Vpn;

[SupportedOSPlatform("windows")]
public class WindowsVpnBackend : IVpnBackend
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _helperProcess;
    private string? _configPath;
    private volatile bool _isRunning;

    public bool IsRunning => _isRunning && _helperProcess != null && !_helperProcess.HasExited;

    public static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRelaunchAsAdministrator(out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Elevation is only supported on Windows.";
            return false;
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "Could not determine the MozVPN executable path.";
            return false;
        }

        try
        {
            var args = Environment.GetCommandLineArgs();
            string arguments = args.Length > 1
                ? string.Join(" ", System.Linq.Enumerable.Select(args[1..], QuoteArg))
                : string.Empty;

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };

            Process.Start(startInfo);
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: user declined the UAC prompt.
            error = "Administrator elevation was cancelled.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        static string QuoteArg(string arg) =>
            arg.Contains(' ') || arg.Contains('"')
                ? "\"" + arg.Replace("\"", "\\\"") + "\""
                : arg;
    }

    public async Task StartAsync(
        string serverAddress,
        int socksPort,
        SplitTunnelSettings? splitTunnel = null,
        string? remotePeerIp = null,
        VlessOutboundConfig? vlessOutbound = null,
        CancellationToken cancellationToken = default)
    {
        // Desktop shutdown may wait synchronously for StopAsync on the UI thread.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (!IsAdministrator())
                throw new InvalidOperationException("Windows TUN requires administrator permissions. Restart MozVpn using Run as administrator.");

            if (_helperProcess != null)
                await StopInternalAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var startupToken = startup.Token;

            try
            {
                var (singBoxPath, _) = BinaryExtractorService.EnsureWindowsSingBoxExtracted();
                var bypassIps = await ResolveBypassIpsAsync(serverAddress, remotePeerIp, startupToken);

                string? selfPath = Environment.ProcessPath;
                string? selfName = string.IsNullOrWhiteSpace(selfPath) ? null : Path.GetFileName(selfPath);

                MozUtil.Logger.Log($"[WinTun] Bypass IPs for Moz tunnel: {(bypassIps.Count > 0 ? string.Join(", ", bypassIps) : "(none)")}");

                string configJson = SingBoxConfigBuilder.Build(new SingBoxBuildOptions(
                    Platform: SingBoxPlatform.Windows,
                    SocksPort: socksPort,
                    ServerIp: bypassIps.Count > 0 ? bypassIps[0] : null,
                    SplitTunnel: splitTunnel,
                    SelfProcessPath: selfPath,
                    SelfProcessName: selfName,
                    BypassIps: bypassIps,
                    VlessOutbound: vlessOutbound));

                string configPath = Path.Combine(BinaryExtractorService.GetRunDirectory(), $"singbox-{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(configPath, configJson, startupToken);
                _configPath = configPath;

                startupToken.ThrowIfCancellationRequested();
                var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var recentOutput = new Queue<string>();

                void CaptureOutput(string? line, string prefix)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        return;

                    lock (recentOutput)
                    {
                        if (recentOutput.Count == 20)
                            recentOutput.Dequeue();
                        recentOutput.Enqueue(line);
                    }

                    MozUtil.Logger.Log($"[{prefix}] {line}");
                    if (line.Contains("sing-box started", StringComparison.OrdinalIgnoreCase))
                        readyTcs.TrySetResult();
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = singBoxPath,
                    WorkingDirectory = Path.GetDirectoryName(singBoxPath),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("run");
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(configPath);

                var helper = new Process { StartInfo = startInfo };
                helper.OutputDataReceived += (_, e) => CaptureOutput(e.Data, "WinTun");
                helper.ErrorDataReceived += (_, e) => CaptureOutput(e.Data, "WinTun");
                try
                {
                    if (!helper.Start())
                        throw new InvalidOperationException("Failed to start sing-box.exe.");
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

                await Task.WhenAny(readyTcs.Task, helperExit).WaitAsync(startupToken);
                if (helper.HasExited)
                {
                    await helperExit;
                    string output;
                    lock (recentOutput)
                        output = string.Join(Environment.NewLine, recentOutput);
                    throw new InvalidOperationException(
                        $"Windows TUN helper exited with code {helper.ExitCode}.{Environment.NewLine}{output}".TrimEnd());
                }

                if (!readyTcs.Task.IsCompletedSuccessfully)
                    throw new TimeoutException("Timed out waiting for sing-box Wintun adapter and network setup.");

                _isRunning = true;
                MozUtil.Logger.Log("[WinTun] sing-box Wintun interface and routes ready.");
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
                    MozUtil.Logger.Log($"[WinTun] sing-box exited with code {helper.ExitCode} while TUN was active.");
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

        if (_helperProcess != null)
        {
            var helper = _helperProcess;
            _helperProcess = null;
            try
            {
                if (!helper.HasExited)
                {
                    // Attempt graceful console CTRL_C first so sing-box cleanly restores Wintun routes and DNS.
                    TrySendCtrlC(helper.Id);
                    using var gracefulTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try
                    {
                        await helper.WaitForExitAsync(gracefulTimeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!helper.HasExited)
                        {
                            helper.Kill(entireProcessTree: true);
                            using var killTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            try { await helper.WaitForExitAsync(killTimeout.Token); } catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[WinTun] Error stopping sing-box process: {ex.Message}");
            }
            finally
            {
                helper.Dispose();
            }
        }

        if (!string.IsNullOrEmpty(_configPath))
        {
            try { File.Delete(_configPath); } catch { }
            _configPath = null;
        }
    }

    private static void TrySendCtrlC(int pid)
    {
        try
        {
            if (AttachConsole((uint)pid))
            {
                SetConsoleCtrlHandler(nint.Zero, true);
                GenerateConsoleCtrlEvent(0, 0);
                FreeConsole();
                SetConsoleCtrlHandler(nint.Zero, false);
            }
        }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(nint handlerRoutine, bool add);

    private static async Task<List<string>> ResolveBypassIpsAsync(string serverAddress, string? remotePeerIp, CancellationToken cancellationToken)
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
                if (IPAddress.TryParse(host, out var ip))
                {
                    if (!IPAddress.IsLoopback(ip))
                        ips.Add(ip.ToString());
                }
                else
                {
                    var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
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
            MozUtil.Logger.Log($"[WinTun] Failed resolving server IPs for {serverAddress}: {ex.Message}");
        }

        return new List<string>(ips);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
