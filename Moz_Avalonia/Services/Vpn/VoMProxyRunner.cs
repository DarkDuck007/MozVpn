using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moz_Avalonia.Models;

namespace Moz_Avalonia.Services.Vpn;

/// <summary>
/// Runs an unprivileged desktop sing-box instance in VoM (VLESS over Moz) mode to expose
/// local SOCKS5 and HTTP inbounds backed by a VLESS+WS outbound over Moz's local tunnel port.
/// </summary>
public sealed class VoMProxyRunner : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private string? _configPath;
    private volatile bool _isRunning;

    public bool IsRunning => _isRunning && _process != null && !_process.HasExited;

    public async Task StartAsync(
        int mozTunnelPort,
        int socksInboundPort,
        int httpInboundPort,
        VlessOutboundConfig vless,
        CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsAndroid())
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (_process != null)
                await StopInternalAsync();

            string singBoxPath;
            if (OperatingSystem.IsLinux())
                singBoxPath = BinaryExtractorService.EnsureLinuxSingBoxExtracted();
            else if (OperatingSystem.IsWindows())
                (singBoxPath, _) = BinaryExtractorService.EnsureWindowsSingBoxExtracted();
            else
                throw new PlatformNotSupportedException("VoM desktop sing-box proxy is only supported on Linux and Windows.");

            string configJson = SingBoxConfigBuilder.BuildVoMProxyOnly(
                mozTunnelPort, socksInboundPort, httpInboundPort, vless);

            string configDir = OperatingSystem.IsLinux() && Directory.Exists("/dev/shm")
                ? "/dev/shm"
                : BinaryExtractorService.GetRunDirectory();
            string configPath = Path.Combine(configDir, $"moz-vom-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(configPath, configJson, cancellationToken);
            if (OperatingSystem.IsLinux())
            {
                try { File.SetUnixFileMode(configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            _configPath = configPath;

            var psi = new ProcessStartInfo
            {
                FileName = singBoxPath,
                WorkingDirectory = Path.GetDirectoryName(singBoxPath),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(configPath);
            if (OperatingSystem.IsWindows())
                WindowsChildProcess.Prepare(psi);

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recentOutput = new Queue<string>();

            void CaptureLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (recentOutput)
                {
                    if (recentOutput.Count == 20) recentOutput.Dequeue();
                    recentOutput.Enqueue(line);
                }
                MozUtil.Logger.Log($"[VoM] {line}");
                if (line.Contains("sing-box started", StringComparison.OrdinalIgnoreCase))
                    readyTcs.TrySetResult();
            }

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => CaptureLine(e.Data);
            proc.ErrorDataReceived += (_, e) => CaptureLine(e.Data);

            if (!proc.Start())
            {
                proc.Dispose();
                throw new InvalidOperationException("Failed to start sing-box VoM proxy process.");
            }

            if (OperatingSystem.IsWindows())
                WindowsChildProcess.TieLifetimeToCurrentProcess(proc);
            _process = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            var exitTask = proc.WaitForExitAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                await Task.WhenAny(readyTcs.Task, exitTask).WaitAsync(linkedCts.Token);
                if (proc.HasExited)
                {
                    await exitTask;
                    string details;
                    lock (recentOutput) details = string.Join(Environment.NewLine, recentOutput);
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(details)
                            ? $"VoM sing-box proxy exited with code {proc.ExitCode}."
                            : $"VoM sing-box proxy failed: {details}");
                }

                if (!readyTcs.Task.IsCompletedSuccessfully)
                    throw new TimeoutException("Timed out waiting for VoM sing-box proxy startup.");

                _isRunning = true;
                MozUtil.Logger.Log($"[VoM] sing-box proxy ready (SOCKS5 :{socksInboundPort}, HTTP :{httpInboundPort} -> VLESS :{mozTunnelPort}).");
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

        if (_process != null)
        {
            var proc = _process;
            _process = null;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    await WindowsChildProcess.StopAsync(proc, TimeSpan.FromSeconds(2));
                }
                else if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await proc.WaitForExitAsync(cts.Token); } catch { }
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[VoM] Error stopping sing-box proxy: {ex.Message}");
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

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
