using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Moz.App.Core.Models;
using Moz.App.Core.Services.Vpn;

namespace Moz_Avalonia.WinTests;

/// <summary>
/// sing-box process lifecycle without admin rights: uses proxy-only configs (no TUN) so nothing touches routing.
/// Child modes run with no console attached, like the real WinExe GUI.
/// </summary>
public static class LifecycleTests
{
    public static IEnumerable<TestCase> All()
    {
        yield return new("lifecycle: WindowsVpnBackend.StopAsync stops sing-box gracefully without killing the app (x25)", StopDoesNotKillApp);
        yield return new("lifecycle: sing-box dies with the app when the app crashes (no orphaned tunnel)", NoOrphanAfterCrash);
        yield return new("lifecycle: VoM proxy runner start/stop x10 releases its ports", VoMStartStop);
    }

    internal static async Task<(int Code, string Output)> RunChildAsync(TimeSpan timeout, params string[] args)
    {
        var (file, prefix) = SelfCommand();
        return await Exec.RunAsync(file, prefix.Concat(args), timeout);
    }

    /// <summary>How to start this harness again: via dotnet.exe + dll when launched that way (Smart App Control blocks unsigned apphosts).</summary>
    internal static (string File, string[] Prefix) SelfCommand()
    {
        string self = Environment.ProcessPath!;
        return Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (self, [typeof(LifecycleTests).Assembly.Location])
            : (self, []);
    }

    private static async Task StopDoesNotKillApp()
    {
        string result = Path.Combine(Paths.Scratch, $"lifecycle-{Guid.NewGuid():N}.txt");
        // Launched like Explorer launches the GUI: no STARTF_USESTDHANDLES, so Windows fills in the standard handles
        // on AttachConsole (and FreeConsole then leaves them dangling).
        var (file, prefix) = SelfCommand();
        var psi = new ProcessStartInfo(file) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var a in prefix.Concat(["lifecycle-child", "stop", result, "25"])) psi.ArgumentList.Add(a);
        using var child = Process.Start(psi)!;
        if (!child.WaitForExit(TimeSpan.FromMinutes(3))) { child.Kill(true); throw new AssertException("lifecycle child timed out"); }
        int code = child.ExitCode;
        string output = "";
        string text = File.Exists(result) ? await File.ReadAllTextAsync(result) : "(no result file)";
        Assert.True(!text.Contains("START FAILED"), "sing-box could not be started again after a stop (GUI process): " + text.Trim());
        Assert.True(code == 0 && text.Contains("DONE"),
            $"app process died while stopping sing-box (exit 0x{code:X8}{(code == unchecked((int)0xC000013A) ? " = STATUS_CONTROL_C_EXIT" : "")}).\n" +
            $"progress: {text.Trim()}\n{Tail(output)}");
        Assert.True(text.Contains("forced=0"), "sing-box needed a hard kill (routes/DNS not restored gracefully): " + text.Trim());
    }

    private static async Task NoOrphanAfterCrash()
    {
        string result = Path.Combine(Paths.Scratch, $"orphan-{Guid.NewGuid():N}.txt");
        await RunChildAsync(TimeSpan.FromSeconds(60), "lifecycle-child", "crash", result);
        string text = File.Exists(result) ? await File.ReadAllTextAsync(result) : "";
        Assert.True(int.TryParse(text.Trim(), out int pid), "child did not report sing-box pid: " + text);
        await Task.Delay(1500);
        Process? orphan = null;
        try { orphan = Process.GetProcessById(pid); } catch (ArgumentException) { }
        if (orphan is { HasExited: false } && orphan.ProcessName.Contains("sing-box", StringComparison.OrdinalIgnoreCase))
        {
            orphan.Kill();
            throw new AssertException($"sing-box (pid {pid}) kept running after MozVPN crashed. With TUN active this leaves every route " +
                                      "pointing at a dead SOCKS port: the user loses internet until they kill sing-box.exe by hand.");
        }
    }

    private static async Task VoMStartStop()
    {
        var vless = new VlessOutboundConfig(VlessDefaults.DefaultUuid, VlessDefaults.DefaultWsPath);
        for (int i = 0; i < 10; i++)
        {
            int socks = FreePort(), http = FreePort();
            await using var runner = new VoMProxyRunner();
            await runner.StartAsync(FreePort(), socks, http, vless);
            Assert.True(runner.IsRunning, "runner not running");
            Assert.True(CanConnect(socks), $"SOCKS inbound :{socks} not listening");
            await runner.StopAsync();
            Assert.True(!runner.IsRunning, "runner still running");
            Assert.True(!CanConnect(socks), $"SOCKS inbound :{socks} still listening after stop");
        }
    }

    // ---------------- child side ----------------

    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll")] private static extern bool SetStdHandle(int nStdHandle, nint hHandle);

    public static async Task<int> ChildMainAsync(string[] args)
    {
        // Behave exactly like the WinExe GUI: no console and no standard handles at all (a GUI process starts with
        // NULL stdin/stdout/stderr; that is what AttachConsole/FreeConsole then corrupts).
        FreeConsole();
        SetStdHandle(-10, 0);
        SetStdHandle(-11, 0);
        SetStdHandle(-12, 0);
        string what = args[0];
        string resultPath = args[1];
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(resultPath, "UNHANDLED: " + e.ExceptionObject + "\n");
        TaskScheduler.UnobservedTaskException += (_, e) =>
            File.AppendAllText(resultPath, "UNOBSERVED: " + e.Exception + "\n");

        if (what == "stop")
        {
            int n = int.Parse(args[2]);
            int forced = 0;
            for (int i = 0; i < n; i++)
            {
                (WindowsVpnBackend backend, int pid) started;
                try { started = await StartProxyOnlyThroughBackendAsync(); }
                catch (Exception ex)
                {
                    await File.AppendAllTextAsync(resultPath, $"START FAILED at iteration {i + 1}: {ex.GetType().Name}: {ex.Message}\n");
                    return 3;
                }
                var (backend, pid) = started;
                using var watch = Process.GetProcessById(pid);
                var sw = Stopwatch.StartNew();
                await backend.StopAsync();
                watch.WaitForExit(5000);
                bool graceful = sw.ElapsedMilliseconds < 2900;
                if (!graceful) forced++;
                await File.WriteAllTextAsync(resultPath, $"iteration {i + 1}/{n} forced={forced} last={sw.ElapsedMilliseconds}ms\n");
                // A CTRL_C broadcast is delivered asynchronously; give a stray one time to arrive and kill us.
                await Task.Delay(300);
            }
            await File.AppendAllTextAsync(resultPath, $"DONE forced={forced}\n");
            return 0;
        }

        if (what == "crash")
        {
            var (_, pid) = await StartProxyOnlyThroughBackendAsync();
            await File.WriteAllTextAsync(resultPath, pid.ToString());
            Environment.FailFast("simulated MozVPN crash");
        }

        return 2;
    }

    /// <summary>
    /// Starts sing-box through WindowsVpnBackend's real process-launch path, but with a proxy-only config so it
    /// needs no admin rights and creates no adapter.
    /// </summary>
    internal static async Task<(WindowsVpnBackend Backend, int Pid)> StartProxyOnlyThroughBackendAsync()
    {
        var backend = new WindowsVpnBackend();
        string config = SingBoxConfigBuilder.BuildVoMProxyOnly(FreePort(), FreePort(), FreePort(),
            new VlessOutboundConfig(VlessDefaults.DefaultUuid, "/"));
        var start = typeof(WindowsVpnBackend).GetMethod("StartHelperAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        if (start != null)
        {
            var task = (Task<int>)start.Invoke(backend, [config, CancellationToken.None])!;
            return (backend, await task);
        }

        // Original code has no separate launch method: replicate its ProcessStartInfo and inject the process.
        var (singBox, _) = BinaryExtractorService.EnsureWindowsSingBoxExtracted();
        string path = Path.Combine(BinaryExtractorService.GetRunDirectory(), $"test-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, config);
        var psi = new ProcessStartInfo
        {
            FileName = singBox, WorkingDirectory = Path.GetDirectoryName(singBox),
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        psi.ArgumentList.Add("run"); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(path);
        var ready = new TaskCompletionSource();
        var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data?.Contains("sing-box started") == true) ready.TrySetResult(); };
        p.ErrorDataReceived += (_, e) => { if (e.Data?.Contains("sing-box started") == true) ready.TrySetResult(); };
        p.Start();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        typeof(WindowsVpnBackend).GetField("_helperProcess", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(backend, p);
        typeof(WindowsVpnBackend).GetField("_configPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(backend, path);
        return (backend, p.Id);
    }

    internal static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    internal static bool CanConnect(int port)
    {
        try
        {
            using var c = new TcpClient();
            return c.ConnectAsync(IPAddress.Loopback, port).Wait(1000) && c.Connected;
        }
        catch { return false; }
    }

    private static string Tail(string s) => string.Join('\n', s.Split('\n').TakeLast(15));
}
