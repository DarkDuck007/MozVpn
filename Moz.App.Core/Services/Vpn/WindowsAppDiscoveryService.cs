using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Moz.App.Core.Services.Vpn;

public sealed class WindowsAppDiscoveryService : IAppDiscoveryService
{
    public Task<IReadOnlyList<DiscoveredApp>> GetInstalledAppsAsync(bool includeSystem = false, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredApp>>(() =>
        {
            string? selfPath = Environment.ProcessPath;
            string? selfName = string.IsNullOrWhiteSpace(selfPath) ? null : Path.GetFileName(selfPath);

            var byKey = new Dictionary<string, DiscoveredApp>(StringComparer.OrdinalIgnoreCase);

            // 1. Scan Start Menu shortcuts (.lnk) using a pure-managed Shell Link parser (AOT/trim-safe)
            var shortcutDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };

            foreach (string dir in shortcutDirs)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

                IEnumerable<string> links;
                try { links = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories); }
                catch { continue; }

                foreach (string lnk in links)
                {
                    ct.ThrowIfCancellationRequested();
                    string? target = TryReadLnkTarget(lnk);
                    if (string.IsNullOrWhiteSpace(target) ||
                        !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        !File.Exists(target))
                        continue;

                    string exeName = Path.GetFileName(target);
                    if (IsIgnoredInstallerOrHelper(exeName) ||
                        string.Equals(exeName, selfName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(target, selfPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string display = Path.GetFileNameWithoutExtension(lnk);
                    byKey.TryAdd(target, new DiscoveredApp(display, exeName, target));
                }
            }

            // 2. Include currently running user applications so active apps are always discoverable
            foreach (var running in EnumerateRunningApps(selfName, selfPath, ct))
            {
                string key = running.ExecutablePath ?? running.Identifier;
                byKey.TryAdd(key, running);
            }

            return byKey.Values
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public Task<IReadOnlyList<DiscoveredApp>> GetRunningAppsAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredApp>>(() =>
        {
            string? selfPath = Environment.ProcessPath;
            string? selfName = string.IsNullOrWhiteSpace(selfPath) ? null : Path.GetFileName(selfPath);
            return EnumerateRunningApps(selfName, selfPath, ct)
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    private static IReadOnlyList<DiscoveredApp> EnumerateRunningApps(string? selfName, string? selfPath, CancellationToken ct)
    {
        var byKey = new Dictionary<string, DiscoveredApp>(StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;

        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return []; }

        foreach (var proc in processes)
        {
            using (proc)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (proc.Id == selfPid || proc.Id <= 4) continue;
                    string procName = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(procName)) continue;

                    string exeName = procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? procName
                        : procName + ".exe";

                    string? fullPath = null;
                    try { fullPath = proc.MainModule?.FileName; } catch { }

                    if (string.Equals(exeName, selfName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fullPath, selfPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string key = fullPath ?? exeName;
                    byKey.TryAdd(key, new DiscoveredApp(procName, exeName, fullPath, IsRunning: true));
                }
                catch { }
            }
        }

        return byKey.Values.ToList();
    }

    private static bool IsIgnoredInstallerOrHelper(string exeName)
    {
        return exeName.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
               exeName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
               exeName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
               exeName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Minimal MS-SHLLINK (.lnk) parser to extract LocalBasePath without COM/WScript reflection.
    /// </summary>
    private static string? TryReadLnkTarget(string lnkPath)
    {
        try
        {
            byte[] data = File.ReadAllBytes(lnkPath);
            if (data.Length < 76) return null;
            // HeaderSize == 0x4C
            if (BitConverter.ToUInt32(data, 0) != 0x4C) return null;

            uint linkFlags = BitConverter.ToUInt32(data, 20);
            int offset = 76;

            // HasLinkTargetIDList (bit 0)
            if ((linkFlags & 0x01) != 0)
            {
                if (offset + 2 > data.Length) return null;
                ushort idListSize = BitConverter.ToUInt16(data, offset);
                offset += 2 + idListSize;
            }

            // HasLinkInfo (bit 1)
            if ((linkFlags & 0x02) != 0 && offset + 28 <= data.Length)
            {
                uint linkInfoSize = BitConverter.ToUInt32(data, offset);
                uint linkInfoHeaderSize = BitConverter.ToUInt32(data, offset + 4);
                uint linkInfoFlags = BitConverter.ToUInt32(data, offset + 8);
                uint localBasePathOffset = BitConverter.ToUInt32(data, offset + 16);

                if ((linkInfoFlags & 0x01) != 0 && localBasePathOffset > 0)
                {
                    int strStart = offset + (int)localBasePathOffset;
                    if (strStart < data.Length && strStart < offset + (int)linkInfoSize)
                    {
                        int end = Array.IndexOf(data, (byte)0, strStart);
                        if (end > strStart)
                        {
                            string path = System.Text.Encoding.Default.GetString(data, strStart, end - strStart);
                            if (!string.IsNullOrWhiteSpace(path))
                                return path;
                        }
                    }
                }

                // Check Unicode LocalBasePathOffsetUnicode if header >= 0x24
                if (linkInfoHeaderSize >= 0x24 && offset + 32 <= data.Length && (linkInfoFlags & 0x01) != 0)
                {
                    uint unicodeOffset = BitConverter.ToUInt32(data, offset + 28);
                    int uStart = offset + (int)unicodeOffset;
                    if (unicodeOffset > 0 && uStart + 2 <= data.Length)
                    {
                        int uEnd = uStart;
                        while (uEnd + 1 < data.Length && !(data[uEnd] == 0 && data[uEnd + 1] == 0))
                            uEnd += 2;
                        if (uEnd > uStart)
                            return System.Text.Encoding.Unicode.GetString(data, uStart, uEnd - uStart);
                    }
                }
            }
        }
        catch { }

        return null;
    }
}
